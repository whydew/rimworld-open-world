using System;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    /// <summary>
    /// Draws the AoE2-style fog of war beyond the active window's owned chunks (and over foreign/pending slots):
    /// - Undiscovered chunks: opaque grey
    /// - Discovered but unloaded chunks: frozen last-seen capture with a grey overtone
    /// - Soft feathered transitions along all boundaries between live, frozen, and undiscovered chunks.
    /// </summary>
    [StaticConstructorOnStartup]
    public static class BorderFogDrawer
    {
        enum Vis : byte { Undiscovered = 0, Frozen = 1, Live = 2 }

        const float EdgeFadeWidth = 2.6f;
        static readonly Color OpaqueGrey = new Color(0.20f, 0.21f, 0.22f, 1f);
        static readonly Color FrozenVeilColor = new Color(0.20f, 0.21f, 0.22f, 0.42f);

        static Material opaqueGreyMat;
        static Material undiscEdgeMat;
        static Material frozenEdgeMat;
        static Material undiscCornerMat;
        static Material frozenCornerMat;
        static Texture2D edgeGradTex;
        static Texture2D cornerGradTex;

        public static int LastOpaqueQuads { get; private set; }
        public static int LastFrozenQuads { get; private set; }

        static Vis[] visGrid;

        public static void ClearCache()
        {
            visGrid = null;
            if (opaqueGreyMat != null) { UnityEngine.Object.Destroy(opaqueGreyMat); opaqueGreyMat = null; }
            if (undiscEdgeMat != null) { UnityEngine.Object.Destroy(undiscEdgeMat); undiscEdgeMat = null; }
            if (frozenEdgeMat != null) { UnityEngine.Object.Destroy(frozenEdgeMat); frozenEdgeMat = null; }
            if (undiscCornerMat != null) { UnityEngine.Object.Destroy(undiscCornerMat); undiscCornerMat = null; }
            if (frozenCornerMat != null) { UnityEngine.Object.Destroy(frozenCornerMat); frozenCornerMat = null; }
            if (edgeGradTex != null) { UnityEngine.Object.Destroy(edgeGradTex); edgeGradTex = null; }
            if (cornerGradTex != null) { UnityEngine.Object.Destroy(cornerGradTex); cornerGradTex = null; }
        }

        static void EnsureAssets()
        {
            if (opaqueGreyMat != null) return;
            opaqueGreyMat = SolidColorMaterials.NewSolidColorMaterial(OpaqueGrey, ShaderDatabase.MetaOverlay);

            edgeGradTex = new Texture2D(64, 1, TextureFormat.RGBA32, false)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };
            var edgePx = new Color32[64];
            for (int x = 0; x < 64; x++)
            {
                float t = x / 63f;
                float s = t * t * (3f - 2f * t);
                edgePx[x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(s * 255f));
            }
            edgeGradTex.SetPixels32(edgePx);
            edgeGradTex.Apply(false);

            cornerGradTex = new Texture2D(32, 32, TextureFormat.RGBA32, false)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };
            var cornerPx = new Color32[32 * 32];
            for (int y = 0; y < 32; y++)
            {
                float v = y / 31f;
                for (int x = 0; x < 32; x++)
                {
                    float u = x / 31f;
                    float dist = Mathf.Sqrt((1f - u) * (1f - u) + (1f - v) * (1f - v));
                    float t = Mathf.Clamp01(1f - dist);
                    float s = t * t * (3f - 2f * t);
                    cornerPx[y * 32 + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(s * 255f));
                }
            }
            cornerGradTex.SetPixels32(cornerPx);
            cornerGradTex.Apply(false);

            undiscEdgeMat = new Material(ShaderDatabase.MetaOverlay) { mainTexture = edgeGradTex, color = OpaqueGrey };
            frozenEdgeMat = new Material(ShaderDatabase.MetaOverlay) { mainTexture = edgeGradTex, color = FrozenVeilColor };
            undiscCornerMat = new Material(ShaderDatabase.MetaOverlay) { mainTexture = cornerGradTex, color = OpaqueGrey };
            frozenCornerMat = new Material(ShaderDatabase.MetaOverlay) { mainTexture = cornerGradTex, color = FrozenVeilColor };
        }

        static Vis Classify(Window w, int cx, int cz)
        {
            if (w.Owns(cx, cz) && !w.Pending.Contains(w.SlotIndex(cx, cz))) return Vis.Live;
            return FrozenChunks.IsDiscovered(w, cx, cz, out _) ? Vis.Frozen : Vis.Undiscovered;
        }

        public static void Draw(Window w)
        {
            if (w == null || !w.Initialized || w.Building || !WorldRendererUtility.DrawingMap) return;
            FrozenChunks.DrainCompleted();
            EnsureAssets();

            CylinderRender.GetActiveBase(w, out int baseX, out int baseZ);
            var view = Find.CameraDriver.CurrentViewRect.ExpandedBy(3);
            int gMinX = view.minX + baseX, gMaxX = view.maxX + baseX;
            int gMinZ = view.minZ + baseZ, gMaxZ = view.maxZ + baseZ;
            int minCX = GlobalGrid.FloorDiv(gMinX, 50) - 1, maxCX = GlobalGrid.FloorDiv(gMaxX, 50) + 1;
            int minCZ = GlobalGrid.FloorDiv(gMinZ, 50) - 1, maxCZ = GlobalGrid.FloorDiv(gMaxZ, 50) + 1;

            int cw = maxCX - minCX + 1, ch = maxCZ - minCZ + 1;
            int needed = cw * ch;
            if (visGrid == null || visGrid.Length < needed) visGrid = new Vis[needed];
            var grid = visGrid;
            for (int dz = 0; dz < ch; dz++)
                for (int dx = 0; dx < cw; dx++)
                    grid[dz * cw + dx] = Classify(w, minCX + dx, minCZ + dz);

            Vis At(int gx, int gz) => grid[(gz - minCZ) * cw + (gx - minCX)];

            float yBase = AltitudeLayer.WorldClipper.AltitudeFor();
            float yFrozenEdge = yBase + 0.01f;
            float yUndiscEdge = yBase + 0.02f;
            float yCorner = yBase + 0.025f;

            int opaqueCount = 0, frozenCount = 0;

            for (int gz = minCZ + 1; gz <= maxCZ - 1; gz++)
            {
                for (int gx = minCX + 1; gx <= maxCX - 1; gx++)
                {
                    Vis v = At(gx, gz);
                    float x0 = gx * 50f - baseX;
                    float z0 = gz * 50f - baseZ;
                    var chunkCenter = new Vector3(x0 + 25f, yBase, z0 + 25f);

                    if (v == Vis.Undiscovered)
                    {
                        opaqueCount++;
                        var mat = Matrix4x4.TRS(chunkCenter, Quaternion.identity, new Vector3(50f, 1f, 50f));
                        Graphics.DrawMesh(MeshPool.plane10, mat, opaqueGreyMat, 0);
                        continue;
                    }

                    if (v == Vis.Frozen)
                    {
                        var frozenMat = FrozenChunks.GetMaterial(w, gx, gz);
                        if (frozenMat != null)
                        {
                            frozenCount++;
                            var mat = Matrix4x4.TRS(chunkCenter, Quaternion.identity, new Vector3(50f, 1f, 50f));
                            Graphics.DrawMesh(MeshPool.plane10, mat, frozenMat, 0);
                        }
                        else
                        {
                            opaqueCount++;
                            var mat = Matrix4x4.TRS(chunkCenter, Quaternion.identity, new Vector3(50f, 1f, 50f));
                            Graphics.DrawMesh(MeshPool.plane10, mat, opaqueGreyMat, 0);
                            continue;
                        }
                    }

                    // Soft feathered edges on the clearer side facing a more shrouded neighbor.
                    Vis east = At(gx + 1, gz), west = At(gx - 1, gz), north = At(gx, gz + 1), south = At(gx, gz - 1);
                    if (east < v) DrawEdge(x0 + 50f - EdgeFadeWidth * 0.5f, z0 + 25f, 0f, east == Vis.Undiscovered ? undiscEdgeMat : frozenEdgeMat, east == Vis.Undiscovered ? yUndiscEdge : yFrozenEdge);
                    if (south < v) DrawEdge(x0 + 25f, z0 + EdgeFadeWidth * 0.5f, 90f, south == Vis.Undiscovered ? undiscEdgeMat : frozenEdgeMat, south == Vis.Undiscovered ? yUndiscEdge : yFrozenEdge);
                    if (west < v) DrawEdge(x0 + EdgeFadeWidth * 0.5f, z0 + 25f, 180f, west == Vis.Undiscovered ? undiscEdgeMat : frozenEdgeMat, west == Vis.Undiscovered ? yUndiscEdge : yFrozenEdge);
                    if (north < v) DrawEdge(x0 + 25f, z0 + 50f - EdgeFadeWidth * 0.5f, 270f, north == Vis.Undiscovered ? undiscEdgeMat : frozenEdgeMat, north == Vis.Undiscovered ? yUndiscEdge : yFrozenEdge);

                    // Rounded outer corners where both cardinal neighbors share `v` and the diagonal neighbor is shrouded.
                    Vis ne = At(gx + 1, gz + 1), se = At(gx + 1, gz - 1), sw = At(gx - 1, gz - 1), nw = At(gx - 1, gz + 1);
                    if (north >= v && east >= v && ne < v) DrawCorner(x0 + 50f - EdgeFadeWidth * 0.5f, z0 + 50f - EdgeFadeWidth * 0.5f, 0f, ne == Vis.Undiscovered ? undiscCornerMat : frozenCornerMat, yCorner);
                    if (south >= v && east >= v && se < v) DrawCorner(x0 + 50f - EdgeFadeWidth * 0.5f, z0 + EdgeFadeWidth * 0.5f, 90f, se == Vis.Undiscovered ? undiscCornerMat : frozenCornerMat, yCorner);
                    if (south >= v && west >= v && sw < v) DrawCorner(x0 + EdgeFadeWidth * 0.5f, z0 + EdgeFadeWidth * 0.5f, 180f, sw == Vis.Undiscovered ? undiscCornerMat : frozenCornerMat, yCorner);
                    if (north >= v && west >= v && nw < v) DrawCorner(x0 + EdgeFadeWidth * 0.5f, z0 + 50f - EdgeFadeWidth * 0.5f, 270f, nw == Vis.Undiscovered ? undiscCornerMat : frozenCornerMat, yCorner);
                }
            }

            LastOpaqueQuads = opaqueCount;
            LastFrozenQuads = frozenCount;
        }

        static void DrawEdge(float cx, float cz, float angleDeg, Material mat, float y)
        {
            var m = Matrix4x4.TRS(new Vector3(cx, y, cz), Quaternion.AngleAxis(angleDeg, Vector3.up), new Vector3(EdgeFadeWidth, 1f, 50f));
            Graphics.DrawMesh(MeshPool.plane10, m, mat, 0);
        }

        static void DrawCorner(float cx, float cz, float angleDeg, Material mat, float y)
        {
            var m = Matrix4x4.TRS(new Vector3(cx, y, cz), Quaternion.AngleAxis(angleDeg, Vector3.up), new Vector3(EdgeFadeWidth, 1f, EdgeFadeWidth));
            Graphics.DrawMesh(MeshPool.plane10, m, mat, 0);
        }
    }
}
