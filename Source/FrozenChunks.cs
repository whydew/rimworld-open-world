using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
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
        const int JpgQuality = 75;

        sealed class CacheEntry
        {
            public long Key;
            public int Version;
            public Texture2D Texture;
            public Material Material;
            public LinkedListNode<long> Node;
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
        static byte[] captureRows;
        static byte[] readPixels;
        [ThreadStatic] static bool readingCapture;
        static bool captureRequested;
        static Window captureWindow;
        static CellRect captureRect;

        static readonly Dictionary<long, CacheEntry> cache = new Dictionary<long, CacheEntry>();
        static readonly LinkedList<long> lru = new LinkedList<long>();
        static readonly Dictionary<long, int> versions = new Dictionary<long, int>();
        static int lazyCapturesThisFrame;
        static int lazyCaptureFrame = -1;

        static long Key(int cx, int cz)
        {
            int x = GlobalGrid.Current != null ? GlobalGrid.Mod(cx, GlobalGrid.Current.CircumferenceChunks) : cx;
            return ((long)x << 32) | (uint)cz;
        }

        public static void ClearCache()
        {
            foreach (var entry in cache.Values)
            {
                if (entry.Texture != null) UnityEngine.Object.Destroy(entry.Texture);
                if (entry.Material != null) UnityEngine.Object.Destroy(entry.Material);
            }
            cache.Clear();
            lru.Clear();
            versions.Clear();
        }

        public static void InvalidateTile(int cx, int cz)
        {
            long key = Key(cx, cz);
            versions[key] = versions.TryGetValue(key, out int v) ? v + 1 : 1;
            if (cache.TryGetValue(key, out var entry))
            {
                lru.Remove(entry.Node);
                cache.Remove(key);
                if (entry.Texture != null) UnityEngine.Object.Destroy(entry.Texture);
                if (entry.Material != null) UnityEngine.Object.Destroy(entry.Material);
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
            if (w == null || w.map == null || w.Building || w.LazyMeshes || ChunkStore.Current == null) return;
            if (drawerSections(w.map.mapDrawer) == null) return;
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

                // Waylith already has RGBA8 bytes. ReadPixels converts all 262,144
                // pixels to float colors and back. SetPixelData expects bottom-up rows.
                var renderer = UnityStubs.Rendering.CameraTextureRenderer.Current;
                const int stride = CaptureRes * 4;
                bool bulk = false;
                byte[] pixels = null;
                try
                {
                    readingCapture = true;
                    bulk = renderer != null && renderer.TryReadPixels(captureRt, out pixels) &&
                        pixels?.Length == stride * CaptureRes;
                }
                finally { readingCapture = false; }
                if (bulk)
                {
                    captureRows ??= new byte[stride * CaptureRes];
                    for (int y = 0; y < CaptureRes; y++)
                        Buffer.BlockCopy(pixels, y * stride, captureRows, (CaptureRes - 1 - y) * stride, stride);
                    captureReadTex.SetPixelData(captureRows, 0);
                }
                else ReadCapture();
                sample?.End("frozenRead");
                sample = ExpeditionMetrics.StartSample();
                byte[] jpg = captureReadTex.EncodeToJPG(JpgQuality);
                sample?.End("frozenJpg");
                if (SelfTest.Mode == "stream" && !checkedCapture)
                {
                    ReadCapture();
                    SelfTest.Check(bulk && jpg.AsSpan().SequenceEqual(captureReadTex.EncodeToJPG(JpgQuality)),
                        "stream: bulk frozen image matches vanilla readback byte for byte");
                    SelfTest.Check(bulk && ReferenceEquals(pixels, readPixels), "stream: private frozen readback uses reusable pixels");
                    checkedCapture = true;
                }
                if (jpg != null && jpg.Length > 0)
                {
                    ChunkStore.Current.PutFrozen(cx, cz, jpg);
                    InvalidateTile(cx, cz);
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
            long key = Key(cx, cz);
            int ver = versions.TryGetValue(key, out int v) ? v : 0;
            if (cache.TryGetValue(key, out var existing) && existing.Version == ver)
            {
                lru.Remove(existing.Node);
                lru.AddFirst(existing.Node);
                return existing.Material;
            }

            var store = ChunkStore.Current;
            byte[] jpg = null;
            bool hasJpg = store != null && store.TryGetFrozen(cx, cz, out jpg);
            if (!hasJpg)
            {
                int frame = Time.frameCount;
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
                            hasJpg = store != null && store.TryGetFrozen(cx, cz, out jpg);
                            ver = versions.TryGetValue(key, out int nv) ? nv : 0;
                            break;
                        }
                    }
                }
            }

            Texture2D tex = hasJpg ? DecodeWithGreyOvertone(jpg) : BuildFallbackTexture(store?.Peek(cx, cz));
            if (tex == null) return null;

            if (cache.TryGetValue(key, out existing))
            {
                if (existing.Texture != null) UnityEngine.Object.Destroy(existing.Texture);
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
                    if (old.Texture != null) UnityEngine.Object.Destroy(old.Texture);
                    if (old.Material != null) UnityEngine.Object.Destroy(old.Material);
                }
            }

            var mat = new Material(ShaderDatabase.MetaOverlay)
            {
                mainTexture = tex,
                color = Color.white
            };
            var node = lru.AddFirst(key);
            cache[key] = new CacheEntry { Key = key, Version = ver, Texture = tex, Material = mat, Node = node };
            return mat;
        }

        static Texture2D DecodeWithGreyOvertone(byte[] jpg)
        {
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (!tex.LoadImage(jpg))
            {
                UnityEngine.Object.Destroy(tex);
                return null;
            }
            ApplyGreyOvertone(tex);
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
        static Texture2D BuildFallbackTexture(ChunkSnapshot s)
        {
            if (s == null || s.CellCount != 2500) return null;
            var tex = new Texture2D(50, 50, TextureFormat.RGBA32, false);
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
