using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    /// <summary>
    /// Captures and caches frozen visual snapshots of chunks when they leave a window (or belong to another window),
    /// applying an Age of Empires 2 style desaturated grey overtone when rendered in the fog of war.
    /// </summary>
    [StaticConstructorOnStartup]
    public static class FrozenChunks
    {
        public const int CaptureRes = 512;
        const int MaxCachedTextures = 128;
        const int MaxPooledPixelBuffers = 16;
        const int JpgQuality = 75;

        public static bool ContentVersioningEnabled = true;
        public static bool PreGreyEnabled = true;
        public static bool PoolTexturesEnabled = true;
        public static bool AsyncEncodeEnabled = true;
        public static int SkippedCaptures { get; private set; }

        sealed class CacheEntry
        {
            public long Key;
            public int Version;
            public Texture2D Texture;
            public Material Material;
            public LinkedListNode<long> Node;
        }

        struct EncodeJob
        {
            public long Key;
            public int Cx, Cz;
            public long Stamp;
            public int FormatVersion;
            public long SlotVersion;
            public int Generation;
            public byte[] Rgba;
            public ChunkStore Store;
        }

        struct EncodeResult
        {
            public long Key;
            public int Cx, Cz;
            public long Stamp;
            public int FormatVersion;
            public long SlotVersion;
            public int Generation;
            public byte[] Jpg;
            public ChunkStore Store;
        }

        static readonly AccessTools.FieldRef<MapDrawer, Section[,]> drawerSections =
            AccessTools.FieldRefAccess<MapDrawer, Section[,]>("sections");
        static readonly AccessTools.FieldRef<CellRect> lastViewRect =
            AccessTools.StaticFieldRefAccess<CellRect>(AccessTools.Field(typeof(CameraDriver), "lastViewRect"));
        static readonly AccessTools.FieldRef<int> lastViewRectGetFrame =
            AccessTools.StaticFieldRefAccess<int>(AccessTools.Field(typeof(CameraDriver), "lastViewRectGetFrame"));
        static readonly FieldInfo immediateCaptureField =
            AccessTools.Field(typeof(Graphics), "ImmediateCapture");

        static GameObject camGo;
        static Camera captureCam;
        static RenderTexture captureRt;
        static Texture2D captureReadTex;
        static byte[] readPixels;
        [ThreadStatic] static bool readingCapture;
        static bool captureRequested;
        static Window captureWindow;
        static CellRect captureRect;

        static readonly Dictionary<long, CacheEntry> cache = new Dictionary<long, CacheEntry>();
        static readonly LinkedList<long> lru = new LinkedList<long>();
        static readonly Dictionary<long, int> versions = new Dictionary<long, int>();
        static readonly Stack<Texture2D> texPool = new Stack<Texture2D>();
        static readonly Stack<Material> matPool = new Stack<Material>();
        static readonly Dictionary<long, (long SlotVersion, int FormatVersion)> capturedVersions = new Dictionary<long, (long, int)>();
        static readonly Dictionary<long, long> latestStamps = new Dictionary<long, long>();
        static readonly HashSet<long> inFlightKeys = new HashSet<long>();
        static long nextStamp;
        static int lazyCapturesThisFrame;
        static int lazyCaptureFrame = -1;
        static int lastDrainFrame = -1;

        static readonly object queueLock = new object();
        static readonly Queue<EncodeJob> pendingQueue = new Queue<EncodeJob>();
        static readonly Queue<EncodeResult> completedQueue = new Queue<EncodeResult>();
        static readonly Stack<byte[]> pixelPool = new Stack<byte[]>();
        static readonly MemoryStream encodeStream = new MemoryStream(65536);
        static Thread encodeWorker;
        static bool workerBusy;
        static int workerGeneration;

        [DllImport("stb", ExactSpelling = true)]
        static extern unsafe int stbi_write_jpg_to_func(
            delegate* unmanaged[Cdecl]<void*, void*, int, void> func,
            void* context, int w, int h, int comp, void* data, int quality);

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        static unsafe void AppendToStream(void* context, void* data, int size)
        {
            ((MemoryStream)GCHandle.FromIntPtr((nint)context).Target).Write(new ReadOnlySpan<byte>(data, size));
        }

        static unsafe byte[] EncodeTopDownRgbaToJpg(byte[] rgba, int width, int height, int quality, MemoryStream stream)
        {
            stream.SetLength(0);
            GCHandle handle = GCHandle.Alloc(stream);
            try
            {
                fixed (byte* ptr = rgba)
                {
                    if (stbi_write_jpg_to_func(&AppendToStream, (void*)GCHandle.ToIntPtr(handle),
                        width, height, 4, ptr, Math.Clamp(quality, 1, 100)) == 0)
                        return Array.Empty<byte>();
                }
            }
            finally { handle.Free(); }
            return stream.ToArray();
        }

        static byte[] RentPixelBuffer(int len)
        {
            lock (queueLock)
            {
                if (pixelPool.Count > 0)
                {
                    var buf = pixelPool.Pop();
                    if (buf.Length == len) return buf;
                }
            }
            return new byte[len];
        }

        static void ReturnPixelBuffer(byte[] buf)
        {
            if (buf == null || buf.Length != CaptureRes * CaptureRes * 4) return;
            lock (queueLock)
            {
                if (pixelPool.Count < MaxPooledPixelBuffers) pixelPool.Push(buf);
            }
        }

        static void EnsureWorker()
        {
            if (encodeWorker != null) return;
            encodeWorker = new Thread(WorkerLoop)
            {
                Name = "OpenWorld_JpgWorker",
                IsBackground = true
            };
            encodeWorker.Start();
        }

        static void WorkerLoop()
        {
            while (true)
            {
                EncodeJob job;
                lock (queueLock)
                {
                    while (pendingQueue.Count == 0)
                        Monitor.Wait(queueLock);
                    job = pendingQueue.Dequeue();
                    workerBusy = true;
                }

                byte[] jpg = null;
                bool valid = true;
                try
                {
                    lock (queueLock) valid = job.Generation == workerGeneration;
                    if (valid)
                    {
                        if (job.FormatVersion >= FrozenTile.CurrentFormatVersion)
                            ApplyGreyOvertoneBytes(job.Rgba);
                        jpg = EncodeTopDownRgbaToJpg(job.Rgba, CaptureRes, CaptureRes, JpgQuality, encodeStream);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning($"[OpenWorld] FrozenChunks worker failed for ({job.Cx},{job.Cz}): {ex.Message}");
                }
                finally
                {
                    ReturnPixelBuffer(job.Rgba);
                }

                lock (queueLock)
                {
                    if (valid && job.Generation == workerGeneration && jpg != null && jpg.Length > 0)
                    {
                        completedQueue.Enqueue(new EncodeResult
                        {
                            Key = job.Key,
                            Cx = job.Cx,
                            Cz = job.Cz,
                            Stamp = job.Stamp,
                            FormatVersion = job.FormatVersion,
                            SlotVersion = job.SlotVersion,
                            Generation = job.Generation,
                            Jpg = jpg,
                            Store = job.Store
                        });
                    }
                    workerBusy = false;
                    Monitor.PulseAll(queueLock);
                }
            }
        }

        internal static bool TryGetCapturedSlotVersion(int cx, int cz, out long version)
        {
            if (capturedVersions.TryGetValue(Key(cx, cz), out var info))
            {
                version = info.SlotVersion;
                return true;
            }
            version = 0;
            return false;
        }

        public static void DrainCompleted()
        {
            var store = ChunkStore.Current;
            while (true)
            {
                EncodeResult res;
                lock (queueLock)
                {
                    if (completedQueue.Count == 0) break;
                    res = completedQueue.Dequeue();
                    if (res.Generation != workerGeneration) continue;
                }
                if (store != null && ReferenceEquals(res.Store, store) &&
                    latestStamps.TryGetValue(res.Key, out long curStamp) && curStamp == res.Stamp)
                {
                    inFlightKeys.Remove(res.Key);
                    store.PutFrozen(res.Cx, res.Cz, res.Jpg, res.FormatVersion);
                    InvalidateTile(res.Cx, res.Cz);
                }
            }
        }

        public static void FlushPending(bool discard = false)
        {
            lock (queueLock)
            {
                if (discard)
                {
                    workerGeneration++;
                    while (pendingQueue.Count > 0)
                        ReturnPixelBuffer(pendingQueue.Dequeue().Rgba);
                    completedQueue.Clear();
                }
                while (pendingQueue.Count > 0 || workerBusy)
                    Monitor.Wait(queueLock);
            }
            if (!discard) DrainCompleted();
        }

        static void ApplyGreyOvertoneBytes(byte[] rgba)
        {
            for (int i = 0; i < rgba.Length; i += 4)
            {
                byte pr = rgba[i], pg = rgba[i + 1], pb = rgba[i + 2];
                float lum = 0.299f * pr + 0.587f * pg + 0.114f * pb;
                float r = (pr + lum) * 0.29f + 21.42f;
                float g = (pg + lum) * 0.29f + 22.68f;
                float b = (pb + lum) * 0.29f + 23.52f;
                rgba[i] = (byte)Math.Clamp((int)r, 0, 255);
                rgba[i + 1] = (byte)Math.Clamp((int)g, 0, 255);
                rgba[i + 2] = (byte)Math.Clamp((int)b, 0, 255);
                rgba[i + 3] = 255;
            }
        }

        static Texture2D RentTexture(int width, int height)
        {
            if (PoolTexturesEnabled && texPool.Count > 0)
            {
                var tex = texPool.Pop();
                if (tex.width != width || tex.height != height)
                    tex.Reinitialize(width, height, TextureFormat.RGBA32, false);
                return tex;
            }
            return new Texture2D(width, height, TextureFormat.RGBA32, false);
        }

        static Material RentMaterial(Texture2D tex)
        {
            if (PoolTexturesEnabled && matPool.Count > 0)
            {
                var mat = matPool.Pop();
                mat.mainTexture = tex;
                mat.color = Color.white;
                return mat;
            }
            return new Material(ShaderDatabase.MetaOverlay)
            {
                mainTexture = tex,
                color = Color.white
            };
        }

        static void ReturnOrDestroy(Texture2D tex, Material mat)
        {
            if (PoolTexturesEnabled)
            {
                if (tex != null)
                {
                    if (texPool.Count < MaxCachedTextures) texPool.Push(tex);
                    else UnityEngine.Object.Destroy(tex);
                }
                if (mat != null)
                {
                    mat.mainTexture = null;
                    if (matPool.Count < MaxCachedTextures) matPool.Push(mat);
                    else UnityEngine.Object.Destroy(mat);
                }
            }
            else
            {
                if (tex != null) UnityEngine.Object.Destroy(tex);
                if (mat != null) UnityEngine.Object.Destroy(mat);
            }
        }

        static long Key(int cx, int cz)
        {
            int x = GlobalGrid.Current != null ? GlobalGrid.Mod(cx, GlobalGrid.Current.CircumferenceChunks) : cx;
            return ((long)x << 32) | (uint)cz;
        }

        public static void ClearCache()
        {
            FlushPending(discard: true);
            foreach (var entry in cache.Values)
            {
                if (entry.Texture != null) UnityEngine.Object.Destroy(entry.Texture);
                if (entry.Material != null) UnityEngine.Object.Destroy(entry.Material);
            }
            while (texPool.Count > 0) UnityEngine.Object.Destroy(texPool.Pop());
            while (matPool.Count > 0) UnityEngine.Object.Destroy(matPool.Pop());
            lock (queueLock) pixelPool.Clear();
            cache.Clear();
            lru.Clear();
            versions.Clear();
            capturedVersions.Clear();
            latestStamps.Clear();
            inFlightKeys.Clear();
            SkippedCaptures = 0;
            lastDrainFrame = -1;
        }

        public static void InvalidateTile(int cx, int cz)
        {
            long key = Key(cx, cz);
            versions[key] = versions.TryGetValue(key, out int v) ? v + 1 : 1;
            if (cache.TryGetValue(key, out var entry))
            {
                lru.Remove(entry.Node);
                cache.Remove(key);
                ReturnOrDestroy(entry.Texture, entry.Material);
            }
        }

        [HarmonyPatch(typeof(MapDrawer), nameof(MapDrawer.MapMeshDirty), typeof(IntVec3), typeof(ulong), typeof(bool), typeof(bool))]
        static class Patch_MapMeshDirtyVersion
        {
            static void Postfix(Map ___map, IntVec3 loc, bool regenAdjacentCells)
            {
                if (!ContentVersioningEnabled || SnapshotScope.Active) return;
                if (Windows.TryGetInitialized(___map, out var w))
                    w.BumpSlotVersionAtCell(loc, regenAdjacentCells);
            }
        }

        static void EnsureCaptureSetup()
        {
            if (camGo != null && captureCam != null && captureRt != null) return;
            camGo = new GameObject("OpenWorld_ChunkCaptureCam");
            UnityEngine.Object.DontDestroyOnLoad(camGo);
            captureCam = camGo.AddComponent<Camera>();
            captureCam.enabled = false;
            captureCam.orthographic = true;
            captureCam.orthographicSize = 25f;
            captureCam.aspect = 1f;
            captureCam.nearClipPlane = 0.5f;
            captureCam.farClipPlane = 65.5f;
            captureCam.cullingMask = 0;
            captureCam.clearFlags = CameraClearFlags.Color;
            captureCam.backgroundColor = new Color(0.14f, 0.14f, 0.14f, 1f);
            captureCam.transform.rotation = Quaternion.Euler(90f, 0f, 0f);

            captureRt = new RenderTexture(CaptureRes, CaptureRes, 0, RenderTextureFormat.ARGB32)
            {
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                name = "OpenWorld_ChunkCaptureRT"
            };
            captureRt.Create();
            captureCam.targetTexture = captureRt;
            captureReadTex = new Texture2D(CaptureRes, CaptureRes, TextureFormat.RGBA32, false);
            InstallReadbackReuse();
            Camera.onPreRender += OnCaptureCameraPreRender;
        }

        // Waylith copies every pixel into a fresh byte[] before returning it to the
        // caller. Only our private, synchronous readback can borrow the same buffer.
        static void InstallReadbackReuse()
        {
            var type = UnityStubs.Rendering.CameraTextureRenderer.Current?.GetType();
            if (type?.FullName != "RimWorldWaylith.Rendering.CameraTextureBaker") return;
            try
            {
                var method = AccessTools.DeclaredMethod(type, "TryReadPixels",
                    new[] { typeof(RenderTexture), typeof(byte[]).MakeByRefType() });
                if (method != null)
                    new Harmony("matt.openworld.frozen").Patch(method,
                        transpiler: new HarmonyMethod(typeof(FrozenChunks), nameof(ReusePixels)));
            }
            catch (Exception ex) { Log.Warning($"[OpenWorld] Using standard pixel readback: {ex.Message}"); }
        }

        static IEnumerable<CodeInstruction> ReusePixels(IEnumerable<CodeInstruction> code)
        {
            var instructions = code.ToList();
            int i = instructions.FindIndex(c => c.opcode == OpCodes.Newarr && Equals(c.operand, typeof(byte)));
            if (i > 0 && i + 1 < instructions.Count && instructions[i - 1].opcode == OpCodes.Conv_Ovf_I &&
                instructions[i + 1].opcode == OpCodes.Stind_Ref)
            {
                instructions[i].opcode = OpCodes.Ldarg_1;
                instructions[i].operand = null;
                instructions.Insert(i + 1, new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(FrozenChunks), nameof(PixelBuffer))));
            }
            return instructions;
        }

        static byte[] PixelBuffer(nint length, RenderTexture source)
        {
            if (readingCapture && ReferenceEquals(source, captureRt) && length == CaptureRes * CaptureRes * 4)
                return readPixels ??= new byte[length];
            return new byte[length];
        }

        static void OnCaptureCameraPreRender(Camera cam)
        {
            if (!captureRequested || cam != captureCam || captureWindow == null) return;
            captureRequested = false;
            var map = captureWindow.map;
            var sections = drawerSections(map.mapDrawer);
            if (sections == null) return;

            var captureList = immediateCaptureField?.GetValue(null) as List<Waylith.Rendering.MeshDrawCommand>;
            if (captureList == null) return;

            int width = sections.GetLength(0), height = sections.GetLength(1);
            int minSX = Math.Clamp(captureRect.minX / Section.Size, 0, width - 1);
            int maxSX = Math.Clamp(captureRect.maxX / Section.Size, 0, width - 1);
            int minSZ = Math.Clamp(captureRect.minZ / Section.Size, 0, height - 1);
            int maxSZ = Math.Clamp(captureRect.maxZ / Section.Size, 0, height - 1);

            var realView = lastViewRect();
            int frameNow = Time.frameCount;
            int getFrameBefore = lastViewRectGetFrame();
            var meter = ExpeditionMetrics.Active;
            bool diag = meter != null && meter.ShouldLogFrozenCull(getFrameBefore == frameNow, map.dynamicDrawManager.DrawThings.Count);
            if (diag) meter.BeginFrozenCullDiagnostic(captureRect, realView, frameNow, getFrameBefore);
            bool prevCapturing = CylinderRender.CapturingChunk;
            CylinderRender.CapturingChunk = true;
            lastViewRect() = captureRect.ExpandedBy(1);
            try
            {
                GlobalRendererUtility.UpdateGlobalShadersParams();
                PlantFallColors.SetFallShaderGlobals(map);
                map.waterInfo.SetTextures();

                var trySample = ExpeditionMetrics.StartSample();
                for (int sx = minSX; sx <= maxSX; sx++)
                    for (int sz = minSZ; sz <= maxSZ; sz++)
                        if (sections[sx, sz] != null && sections[sx, sz].dirtyFlags != 0)
                            sections[sx, sz].TryUpdate(captureRect);
                trySample?.End("frozenTryUpdate", false);

                using (Waylith.Rendering.MeshDrawSubmission.BeginCapture(captureList))
                {
                    var secSample = ExpeditionMetrics.StartSample();
                    for (int sx = minSX; sx <= maxSX; sx++)
                        for (int sz = minSZ; sz <= maxSZ; sz++)
                            sections[sx, sz]?.DrawSection();
                    secSample?.End("frozenDrawSection", false);

                    var dynSample = ExpeditionMetrics.BeginFrozenDrawDynamic();
                    map.dynamicDrawManager.DrawDynamicThings();
                    dynSample?.EndFrozenDrawDynamic();
                }
            }
            finally
            {
                if (diag) meter.FinishFrozenCullDiagnostic(map.dynamicDrawManager.DrawThings.Count);
                lastViewRect() = realView;
                CylinderRender.CapturingChunk = prevCapturing;
            }
        }

        public static void Capture(Window w, int cx, int cz, CellRect rect)
        {
            var store = ChunkStore.Current;
            if (w == null || w.map == null || w.Building || w.LazyMeshes || store == null) return;
            if (drawerSections(w.map.mapDrawer) == null) return;
            DrainCompleted();
            long key = Key(cx, cz);
            long slotVer = w.GetSlotVersion(cx, cz);
            int targetFormat = PreGreyEnabled ? FrozenTile.CurrentFormatVersion : 0;
            if (ContentVersioningEnabled && capturedVersions.TryGetValue(key, out var capInfo) &&
                capInfo.SlotVersion == slotVer && capInfo.FormatVersion == targetFormat &&
                ((store.TryGetFrozenTile(cx, cz, out var existingTile) && existingTile.FormatVersion == targetFormat) || inFlightKeys.Contains(key)))
            {
                SkippedCaptures++;
                return;
            }
            try
            {
                EnsureCaptureSetup();
                captureCam.transform.position = new Vector3(rect.minX + 25f, 30f, rect.minZ + 25f);
                captureWindow = w;
                captureRect = rect;
                captureRequested = true;
                var sample = ExpeditionMetrics.StartSample();
                captureCam.Render();
                sample?.End("frozenRender");
                sample = ExpeditionMetrics.StartSample();
                captureRequested = false;
                captureWindow = null;

                // Waylith already has RGBA8 bytes in top-down order.
                var renderer = UnityStubs.Rendering.CameraTextureRenderer.Current;
                const int stride = CaptureRes * 4;
                const int byteCount = stride * CaptureRes;
                bool bulk = false;
                byte[] pixels = null;
                try
                {
                    readingCapture = true;
                    bulk = renderer != null && renderer.TryReadPixels(captureRt, out pixels) &&
                        pixels?.Length == byteCount;
                }
                finally { readingCapture = false; }

                byte[] workBuf = RentPixelBuffer(byteCount);
                if (bulk)
                {
                    Buffer.BlockCopy(pixels, 0, workBuf, 0, byteCount);
                }
                else
                {
                    ReadCapture();
                    var fallbackPx = captureReadTex.GetPixels32();
                    for (int y = 0; y < CaptureRes; y++)
                    {
                        int srcRow = (CaptureRes - 1 - y) * CaptureRes;
                        int dstRow = y * stride;
                        for (int x = 0; x < CaptureRes; x++)
                        {
                            var c = fallbackPx[srcRow + x];
                            int o = dstRow + x * 4;
                            workBuf[o] = c.r;
                            workBuf[o + 1] = c.g;
                            workBuf[o + 2] = c.b;
                            workBuf[o + 3] = c.a;
                        }
                    }
                }
                sample?.End("frozenRead");

                if (SelfTest.Mode == "stream" && !checkedCapture)
                {
                    ReadCapture();
                    byte[] rawJpg = EncodeTopDownRgbaToJpg(workBuf, CaptureRes, CaptureRes, JpgQuality, new MemoryStream(65536));
                    SelfTest.Check(bulk && rawJpg.AsSpan().SequenceEqual(captureReadTex.EncodeToJPG(JpgQuality)),
                        "stream: bulk frozen image matches vanilla readback byte for byte");
                    SelfTest.Check(bulk && ReferenceEquals(pixels, readPixels), "stream: private frozen readback uses reusable pixels");
                    checkedCapture = true;
                }

                long stamp = Interlocked.Increment(ref nextStamp);
                latestStamps[key] = stamp;
                capturedVersions[key] = (slotVer, targetFormat);

                sample = ExpeditionMetrics.StartSample();
                if (AsyncEncodeEnabled)
                {
                    inFlightKeys.Add(key);
                    EnsureWorker();
                    lock (queueLock)
                    {
                        pendingQueue.Enqueue(new EncodeJob
                        {
                            Key = key,
                            Cx = cx,
                            Cz = cz,
                            Stamp = stamp,
                            FormatVersion = targetFormat,
                            SlotVersion = slotVer,
                            Generation = workerGeneration,
                            Rgba = workBuf,
                            Store = store
                        });
                        Monitor.Pulse(queueLock);
                    }
                    sample?.End("frozenJpg");
                }
                else
                {
                    inFlightKeys.Remove(key);
                    byte[] jpg;
                    try
                    {
                        if (targetFormat >= FrozenTile.CurrentFormatVersion)
                            ApplyGreyOvertoneBytes(workBuf);
                        jpg = EncodeTopDownRgbaToJpg(workBuf, CaptureRes, CaptureRes, JpgQuality, encodeStream);
                    }
                    finally { ReturnPixelBuffer(workBuf); }
                    sample?.End("frozenJpg");
                    if (jpg != null && jpg.Length > 0)
                    {
                        store.PutFrozen(cx, cz, jpg, targetFormat);
                        InvalidateTile(cx, cz);
                    }
                }
            }
            catch (Exception ex)
            {
                captureRequested = false;
                captureWindow = null;
                Log.Warning($"[OpenWorld] FrozenChunks.Capture failed for ({cx},{cz}): {ex.Message}");
            }
        }

        static bool checkedCapture;
        static void ReadCapture()
        {
            var prevActive = RenderTexture.active;
            RenderTexture.active = captureRt;
            try { captureReadTex.ReadPixels(new Rect(0, 0, CaptureRes, CaptureRes), 0, 0); }
            finally { RenderTexture.active = prevActive; }
        }

        /// <summary>Skip drawing pawns and silhouettes into frozen chunk captures (AoE2 fog freezes terrain/buildings, not units).</summary>
        [HarmonyPatch(typeof(Pawn), nameof(Pawn.DynamicDrawPhaseAt))]
        static class Patch_SkipPawnsInCapture
        {
            static bool Prefix() => !CylinderRender.CapturingChunk;
        }

        [HarmonyPatch(typeof(SilhouetteUtility), nameof(SilhouetteUtility.CanHighlightAny))]
        static class Patch_SkipSilhouettesInCapture
        {
            static bool Prefix(ref bool __result)
            {
                if (!CylinderRender.CapturingChunk) return true;
                __result = false;
                return false;
            }
        }

        public static bool IsDiscovered(Window viewer, int cx, int cz, out Window otherOwner)
        {
            otherOwner = null;
            var store = ChunkStore.Current;
            if (store != null && (store.TryGetFrozen(cx, cz, out _) || store.HasSnapshot(cx, cz)))
                return true;
            foreach (var w in Windows.All)
            {
                if (w == viewer || w.Building) continue;
                if (w.Owns(cx, cz) && !w.Pending.Contains(w.SlotIndex(cx, cz)))
                {
                    otherOwner = w;
                    return true;
                }
            }
            return false;
        }

        public static Material GetMaterial(Window viewer, int cx, int cz)
        {
            int frame = Time.frameCount;
            if (lastDrainFrame != frame)
            {
                lastDrainFrame = frame;
                DrainCompleted();
            }
            long key = Key(cx, cz);
            int ver = versions.TryGetValue(key, out int v) ? v : 0;
            if (cache.TryGetValue(key, out var existing) && existing.Version == ver)
            {
                lru.Remove(existing.Node);
                lru.AddFirst(existing.Node);
                return existing.Material;
            }

            var store = ChunkStore.Current;
            FrozenTile tile = null;
            bool hasJpg = store != null && store.TryGetFrozenTile(cx, cz, out tile);
            if (!hasJpg && !inFlightKeys.Contains(key))
            {
                if (lazyCaptureFrame != frame) { lazyCaptureFrame = frame; lazyCapturesThisFrame = 0; }
                if (lazyCapturesThisFrame < 1)
                {
                    foreach (var other in Windows.All)
                    {
                        if (other == viewer || other.Building || other.LazyMeshes) continue;
                        if (other.Owns(cx, cz) && !other.Pending.Contains(other.SlotIndex(cx, cz)))
                        {
                            lazyCapturesThisFrame++;
                            Capture(other, cx, cz, other.SlotRect(cx, cz));
                            hasJpg = store != null && store.TryGetFrozenTile(cx, cz, out tile);
                            ver = versions.TryGetValue(key, out int nv) ? nv : 0;
                            break;
                        }
                    }
                }
            }

            Texture2D tex = hasJpg
                ? DecodeWithGreyOvertone(tile.Jpg, tile.FormatVersion, existing?.Texture)
                : BuildFallbackTexture(store?.Peek(cx, cz), existing?.Texture);
            if (tex == null) return null;

            if (cache.TryGetValue(key, out existing))
            {
                if (existing.Texture != null && !ReferenceEquals(existing.Texture, tex))
                    ReturnOrDestroy(existing.Texture, null);
                existing.Texture = tex;
                existing.Material.mainTexture = tex;
                existing.Version = ver;
                lru.Remove(existing.Node);
                lru.AddFirst(existing.Node);
                return existing.Material;
            }

            while (cache.Count >= MaxCachedTextures && lru.Last != null)
            {
                long victim = lru.Last.Value;
                lru.RemoveLast();
                if (cache.TryGetValue(victim, out var old))
                {
                    cache.Remove(victim);
                    ReturnOrDestroy(old.Texture, old.Material);
                }
            }

            var mat = RentMaterial(tex);
            var node = lru.AddFirst(key);
            cache[key] = new CacheEntry { Key = key, Version = ver, Texture = tex, Material = mat, Node = node };
            return mat;
        }

        static Texture2D DecodeWithGreyOvertone(byte[] jpg, int formatVersion, Texture2D reuse)
        {
            var tex = reuse ?? RentTexture(CaptureRes, CaptureRes);
            if (!tex.LoadImage(jpg))
            {
                if (reuse == null) ReturnOrDestroy(tex, null);
                return null;
            }
            if (formatVersion < FrozenTile.CurrentFormatVersion)
            {
                ApplyGreyOvertone(tex);
            }
            else
            {
                tex.wrapMode = TextureWrapMode.Clamp;
                tex.filterMode = FilterMode.Bilinear;
            }
            return tex;
        }

        static void ApplyGreyOvertone(Texture2D tex)
        {
            var pixels = tex.GetPixels32();
            // Desaturate + veil 42% with AoE2 fog grey (51, 54, 56) to match BorderFogDrawer's edge fade seamlessly.
            for (int i = 0; i < pixels.Length; i++)
            {
                var p = pixels[i];
                float lum = 0.299f * p.r + 0.587f * p.g + 0.114f * p.b;
                float r = Mathf.Lerp(p.r, lum, 0.50f) * 0.58f + 51f * 0.42f;
                float g = Mathf.Lerp(p.g, lum, 0.50f) * 0.58f + 54f * 0.42f;
                float b = Mathf.Lerp(p.b, lum, 0.50f) * 0.58f + 56f * 0.42f;
                pixels[i] = new Color32((byte)Mathf.Clamp((int)r, 0, 255), (byte)Mathf.Clamp((int)g, 0, 255), (byte)Mathf.Clamp((int)b, 0, 255), 255);
            }
            tex.SetPixels32(pixels);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            tex.Apply(false);
        }

        /// <summary>Fallback for snapshots loaded from saves that predate FrozenTile JPG captures.</summary>
        static Texture2D BuildFallbackTexture(ChunkSnapshot s, Texture2D reuse = null)
        {
            if (s == null || s.CellCount != 2500) return null;
            var tex = reuse ?? RentTexture(50, 50);
            if (tex.width != 50 || tex.height != 50)
                tex.Reinitialize(50, 50, TextureFormat.RGBA32, false);
            var pixels = new Color32[2500];
            var values = new int[s.CellCount * 8];
            DataSerializeUtility.LoadInt(s.Grids, values.Length, (i, v) => values[i] = v);
            var palette = s.Palette;
            for (int n = 0; n < s.CellCount; n++)
            {
                int p = n * 8;
                bool fogged = values[p + 7] != 0;
                Color c;
                if (fogged)
                {
                    c = new Color(0.08f, 0.085f, 0.09f, 1f);
                }
                else
                {
                    int tIdx = values[p];
                    var terrain = tIdx > 0 && tIdx <= palette.Count ? DefDatabase<TerrainDef>.GetNamedSilentFail(palette[tIdx - 1]) : null;
                    c = terrain != null ? MinimapImage.TerrainColor(terrain) : new Color(0.35f, 0.3f, 0.22f, 1f);
                }
                var cell = s.CellAt(n);
                int lx = GlobalGrid.Mod(cell.x, 50), lz = GlobalGrid.Mod(cell.z, 50);
                pixels[lz * 50 + lx] = c;
            }
            if (s.PackedRocks != null)
            {
                Color rockColor = new Color(0.55f, 0.48f, 0.36f, 1f);
                for (int i = 0; i < s.PackedRocks.Length; i++)
                {
                    var cell = s.CellAt(s.PackedRocks[i].CellIndex);
                    int lx = GlobalGrid.Mod(cell.x, 50), lz = GlobalGrid.Mod(cell.z, 50);
                    pixels[lz * 50 + lx] = rockColor;
                }
            }
            foreach (var t in s.Things)
            {
                if (t is Building b)
                {
                    Color bc = b.def.IsWall ? new Color(0.75f, 0.72f, 0.65f, 1f) : new Color(0.55f, 0.48f, 0.36f, 1f);
                    foreach (var cell in b.OccupiedRect())
                    {
                        int lx = GlobalGrid.Mod(cell.x, 50), lz = GlobalGrid.Mod(cell.z, 50);
                        pixels[lz * 50 + lx] = bc;
                    }
                }
            }
            tex.SetPixels32(pixels);
            ApplyGreyOvertone(tex);
            return tex;
        }
    }
}
