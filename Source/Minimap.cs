using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace OpenWorld
{
    [DefOf]
    public static class OpenWorldKeys
    {
        public static KeyBindingDef OpenWorld_ToggleFollowCam, OpenWorld_ToggleMinimap, OpenWorld_MinimapPing;
        static OpenWorldKeys() => DefOfHelper.EnsureInitializedInCtor(typeof(OpenWorldKeys));
    }

    /// <summary>Where each part of the minimap panel sits on screen this frame.</summary>
    public readonly record struct MinimapLayout(Rect Panel, Rect Header, Rect Image, Rect Footer, Rect Grip, Rect Settings);

    [StaticConstructorOnStartup]
    static class Minimap
    {
        const float HeaderHeight = 24, FooterHeight = 18, Pad = 4, BottomMargin = 68, AlertColumn = 154, SettingsWidth = 260;
        static readonly int controlHint = "OpenWorldMinimap".GetHashCode(), dragHint = "OpenWorldMinimapDrag".GetHashCode(),
            gripHint = "OpenWorldMinimapGrip".GetHashCode();
        static readonly Color Background = new(.07f, .075f, .08f, .86f), Border = new(1, 1, 1, .14f), HeaderBar = new(0, 0, 0, .45f);
        static readonly Color MarkerOutline = new(.05f, .05f, .05f, .7f), CameraOutline = new(1, 1, 1, .55f), IconOn = new(1f, .84f, .4f);
        static readonly Color PingPlayer = new(1f, .84f, .3f), PingAttack = new(1f, .25f, .2f);
        static readonly TipSignal Tooltip = new("Click or drag to move the camera. Scroll to zoom. Right-click to ping or copy a location."),
            WorldTooltip = new("The planet around the camera. Click inside this window's box to move the camera. Scroll to zoom.");
        internal static bool Enabled = true, PingArmed, SettingsOpen;
        static readonly System.WeakReference<Map> markerMap = new(null);
        static float nextMarkers, nextSignal, dragStartSize;
        static Vector2 dragStart, settingsScroll;
        static float settingsHeight = 1200;
        static bool? signal;
        static Texture2D noise;
        /// <summary>The view held still while the player drags on the image, so a zoomed image doesn't slide under the cursor.</summary>
        static MinimapView? pinned;

        /// <summary>The anchored view and camera, in global cells, or null when the minimap follows the camera.</summary>
        internal static (float CenterX, float CenterZ, int ZoomIndex, float CameraX, float CameraZ, float RootSize)? Anchor;

        internal static void Invalidate() { MinimapImage.Invalidate(); MinimapWorld.Invalidate(); nextMarkers = 0; }

        internal static MinimapView ComputeView(float gx, float gz, int originX, int originZ, int winSize, int zoomIndex, float[] zooms)
        {
            float span = winSize / zooms[Math.Clamp(zoomIndex, 0, zooms.Length - 1)];
            float cx = gx - originX * GlobalGrid.ChunkSize, cz = gz - originZ * GlobalGrid.ChunkSize;
            return new MinimapView(Mathf.Clamp(cx - span / 2, 0, winSize - span), Mathf.Clamp(cz - span / 2, 0, winSize - span), span);
        }

        internal static MinimapView View(Window w)
        {
            if (pinned is { } held) return held;
            int zoomIndex = Anchor?.ZoomIndex ?? MinimapSettings.ZoomIndex;
            float gx, gz;
            if (Anchor is { } a) { gx = a.CenterX; gz = a.CenterZ; }
            else CylinderRender.GetGlobalViewCenter(w, out gx, out gz);
            return ComputeView(gx, gz, w.OriginX, w.OriginZ, w.Size, zoomIndex, MinimapSettings.Zooms);
        }

        internal static IntVec3 Offset(Window w, IntVec3 local) => new IntVec3(
            GlobalGrid.Mod(local.x - MinimapImage.OffsetX(w), w.Size), 0, GlobalGrid.Mod(local.z - MinimapImage.OffsetZ(w), w.Size));
        internal static Vector2 Offset(Window w, Vector2 local) => new(
            GlobalGrid.Mod(Mathf.FloorToInt(local.x) - MinimapImage.OffsetX(w), w.Size) + local.x % 1,
            GlobalGrid.Mod(Mathf.FloorToInt(local.y) - MinimapImage.OffsetZ(w), w.Size) + local.y % 1);
        internal static IntVec3 Local(Window w, int x, int z) => w.LocalCell(new IntVec3(w.OriginX * GlobalGrid.ChunkSize + x, 0, w.OriginZ * GlobalGrid.ChunkSize + z));

        /// <summary>The window cell (from the window origin) under a point of the minimap image.</summary>
        internal static IntVec3 CellAt(int winSize, MinimapView view, Rect image, Vector2 point) => new(
            Mathf.Clamp((int)(view.MinX + (point.x - image.x) / image.width * view.Span), 0, winSize - 1), 0,
            Mathf.Clamp((int)(view.MinZ + (image.yMax - point.y) / image.height * view.Span), 0, winSize - 1));
        internal static IntVec3 CellAt(Window w, MinimapView view, Rect image, Vector2 point) => CellAt(w.Size, view, image, point);

        /// <summary>The image point for a window position (from the window origin).</summary>
        internal static Vector2 PointAt(MinimapView view, Rect image, Vector2 offset) => new(
            image.x + (offset.x - view.MinX) / view.Span * image.width, image.yMax - (offset.y - view.MinZ) / view.Span * image.height);

        internal static Rect CameraBox(Rect image, Rect view)
        {
            // DrawBox reverses inverted edges, so reject disjoint views before drawing.
            float left = Mathf.Max(image.xMin, view.xMin), top = Mathf.Max(image.yMin, view.yMin);
            float right = Mathf.Min(image.xMax, view.xMax), bottom = Mathf.Min(image.yMax, view.yMax);
            return right - left >= 1 && bottom - top >= 1
                ? Rect.MinMaxRect(left, top, right, bottom) : default;
        }

        /// <summary>Whether the minimap works now: always in free mode, with a powered comms console otherwise.</summary>
        internal static bool HasSignal(Map map, bool force = false)
        {
            if (MinimapSettings.Mode == MinimapMode.Free) { signal = null; return true; }
            float now = Time.realtimeSinceStartup;
            if (!force && signal.HasValue && now < nextSignal) return signal.Value;
            nextSignal = now + 1f;
            bool on = map.listerBuildings.allBuildingsColonist.Any(b => b is Building_CommsConsole c && c.CanUseCommsNow);
            if (signal.HasValue && signal.Value != on && !force)
                (on ? SoundDefOf.CommsWindow_Open : SoundDefOf.CommsWindow_Close).PlayOneShotOnCamera();
            signal = on;
            return on;
        }

        static void DrawNoSignal(Rect image)
        {
            if (noise == null)
            {
                const int n = 128;
                noise = new Texture2D(n, n, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
                var state = UnityEngine.Random.state;
                UnityEngine.Random.InitState(5813);
                for (int i = 0; i < n * n; i++) { float v = UnityEngine.Random.Range(.02f, .16f); noise.SetPixel(i % n, i / n, new Color(v, v, v * 1.1f)); }
                UnityEngine.Random.state = state;
                noise.Apply(false);
            }
            // UnityEngine.Random keeps the static off the game's seeded Rand.
            GUI.DrawTextureWithTexCoords(image, noise, new Rect(UnityEngine.Random.value * .5f, UnityEngine.Random.value * .5f, .5f, .5f));
            var font = Text.Font; var anchor = Text.Anchor;
            Text.Font = GameFont.Medium; Text.Anchor = TextAnchor.MiddleCenter;
            Widgets.Label(image, "No Signal");
            Text.Font = font; Text.Anchor = anchor;
        }

        /// <summary>Splits a run of <paramref name="span"/> cells starting at local cell <paramref name="local"/> where it crosses the ring edge.</summary>
        internal static IEnumerable<(float At, float Length, float Local)> Split(float local, float span, int size)
        {
            float first = Mathf.Min(span, size - local);
            yield return (0, first, local);
            if (first < span) yield return (first, span - first, 0);
        }

        /// <summary>Draws the view from the local-cell image, in up to four pieces where the view crosses the ring buffer's edge.</summary>
        static void DrawImage(Window w, Rect image, MinimapView view, Texture2D texture)
        {
            int n = w.Size;
            float scale = image.width / view.Span;
            float lx = (view.MinX + MinimapImage.OffsetX(w)) % n, lz = (view.MinZ + MinimapImage.OffsetZ(w)) % n;
            foreach (var x in Split(lx, view.Span, n))
                foreach (var z in Split(lz, view.Span, n))
                    GUI.DrawTextureWithTexCoords(new Rect(image.x + x.At * scale, image.yMax - (z.At + z.Length) * scale, x.Length * scale, z.Length * scale),
                        texture, new Rect(x.Local / n, z.Local / n, x.Length / n, z.Length / n));
        }

        static void Draw(Window w, MinimapLayout layout)
        {
            var (panel, image) = (layout.Panel, layout.Image);
            Widgets.DrawBoxSolid(new Rect(panel.x + 2, panel.y + 3, panel.width, panel.height), new Color(0, 0, 0, .3f));
            Widgets.DrawBoxSolid(panel, Background);
            var color = GUI.color;
            GUI.color = Border; Widgets.DrawBox(panel); GUI.color = color;
            Widgets.DrawBoxSolid(layout.Header, HeaderBar);
            if (!HasSignal(w.map)) { DrawNoSignal(image); return; }
            if (MinimapSettings.WorldView) { MinimapWorld.Draw(w, image); return; }
            var view = View(w);
            DrawImage(w, image, view, MinimapImage.Texture(w));

            float now = Time.realtimeSinceStartup;
            if (!markerMap.TryGetTarget(out var map) || map != w.map || now >= nextMarkers) { nextMarkers = now + .5f; Collect(w); }
            MinimapMarkers.CollectProjectiles(w.map);
            GUI.BeginGroup(image);
            var local = new Rect(0, 0, image.width, image.height);
            DrawCamera(w, view, local);
            DrawFinder(w, view, local, now);
            foreach (var m in MinimapMarkers.Markers) DrawMarker(w, view, local, m, now);
            foreach (var m in MinimapMarkers.Projectiles) DrawMarker(w, view, local, m, now);
            DrawPings(w, view, local, now);
            DrawTeammates(w, view, local);
            GUI.EndGroup();
            GUI.color = color;
        }

        static void DrawCamera(Window w, MinimapView view, Rect image)
        {
            var cameraView = Find.CameraDriver.CurrentViewRect;
            CylinderRender.GetGlobalViewCenter(w, out float gx, out float gz);
            float scale = image.width / view.Span;
            float centerX = gx - w.OriginX * GlobalGrid.ChunkSize, centerZ = gz - w.OriginZ * GlobalGrid.ChunkSize;
            var topLeft = PointAt(view, image, new Vector2(centerX - cameraView.Width * .5f, centerZ + cameraView.Height * .5f));
            var projected = new Rect(topLeft.x, topLeft.y, cameraView.Width * scale, cameraView.Height * scale);
            var box = CameraBox(image, projected);
            GUI.color = CameraOutline;
            if (box.width > 0) Widgets.DrawBox(box);
            else
            {
                var delta = projected.center - image.center;
                float distance = Mathf.Max(Mathf.Abs(delta.x), Mathf.Abs(delta.y));
                var edge = image.center + delta * ((image.width / 2 - 4) / Mathf.Max(1, distance));
                GUI.color = new Color(1f, .8f, .36f);
                GUI.DrawTexture(new Rect(edge.x - 5, edge.y - 5, 10, 10), MinimapMarkers.ShapeTexture(MarkerShape.Diamond, false));
            }
        }

        static bool Visible(Rect image, Vector2 p, float margin) =>
            p.x >= -margin && p.y >= -margin && p.x <= image.width + margin && p.y <= image.height + margin;

        static void DrawMarker(Window w, MinimapView view, Rect image, Marker m, float now)
        {
            var p = PointAt(view, image, Offset(w, m.At));
            if (!Visible(image, p, 8)) return;
            var style = MinimapSettings.Style(m.Kind);
            float size = MinimapSettings.MarkerSize(m.Kind) * Mathf.Clamp(Mathf.Sqrt(image.width / 240f), .8f, 1.5f);
            var ring = MinimapMarkers.ShapeTexture(MarkerShape.Ring, false);
            var color = m.Color;
            if (m.Kind == MarkerKind.Fire) color = Color.Lerp(color, Color.yellow, Mathf.PingPong(now * 3 + p.x, 1) * .5f);
            if (m.Pulse)
            {
                // Active threats and downed colonists pulse, so trouble anywhere in a large window shows at a glance.
                float pulse = now * 1.2f % 1f, halo = size + 22 * pulse;
                var tint = m.Kind == MarkerKind.Colonist ? new Color(1f, .55f, .2f) : PingAttack;
                GUI.color = new Color(tint.r, tint.g, tint.b, .85f * (1 - pulse));
                GUI.DrawTexture(new Rect(p.x - halo / 2, p.y - halo / 2, halo, halo), ring);
                if (m.Kind == MarkerKind.Colonist) color = Color.Lerp(color, tint, Mathf.PingPong(now * 2, 1));
            }
            if (MinimapSettings.Glow || style.Shape == MarkerShape.Fuzzy)
            {
                float glow = size * (style.Shape == MarkerShape.Fuzzy ? 2.2f : 3f);
                GUI.color = new Color(color.r, color.g, color.b, style.Shape == MarkerShape.Fuzzy ? .9f : .45f);
                GUI.DrawTexture(new Rect(p.x - glow / 2, p.y - glow / 2, glow, glow), MinimapIcons.Glow);
            }
            if (m.Selected)
            {
                float s = size + 8;
                GUI.color = Color.white;
                GUI.DrawTexture(new Rect(p.x - s / 2, p.y - s / 2, s, s), ring);
            }
            if (style.Shape != MarkerShape.Fuzzy) MinimapMarkers.DrawShape(new Rect(p.x, p.y, 0, 0), style.Shape, color, size);
        }

        static void DrawFinder(Window w, MinimapView view, Rect image, float now)
        {
            if (MinimapMarkers.FinderDef == null) return;
            float blink = .55f + .45f * Mathf.Sin(now * 6);
            var tex = MinimapMarkers.ShapeTexture(MarkerShape.Ring, false);
            GUI.color = new Color(1f, .95f, .35f, blink);
            foreach (var at in MinimapMarkers.Found)
            {
                var p = PointAt(view, image, Offset(w, at));
                if (Visible(image, p, 6)) GUI.DrawTexture(new Rect(p.x - 5, p.y - 5, 10, 10), tex);
            }
        }

        static void DrawPings(Window w, MinimapView view, Rect image, float now)
        {
            var ring = MinimapMarkers.ShapeTexture(MarkerShape.Ring, false);
            foreach (var ping in MinimapPings.Active)
            {
                if (ping.MapId != w.map.uniqueID || !Current(w, ping.Global, out var local)) continue;
                float t = (now - ping.Start) / MinimapPings.Seconds;
                var p = PointAt(view, image, Offset(w, new Vector2(local.x + .5f, local.z + .5f)));
                var tint = ping.Kind == PingKind.Attack ? PingAttack : PingPlayer;
                for (int i = 0; i < 2; i++)
                {
                    float wave = (t * 3 + i * .5f) % 1f, s = 6 + 30 * wave;
                    GUI.color = new Color(tint.r, tint.g, tint.b, (1 - wave) * (1 - t));
                    GUI.DrawTexture(new Rect(p.x - s / 2, p.y - s / 2, s, s), ring);
                }
                MinimapMarkers.DrawShape(new Rect(p.x, p.y, 0, 0), MarkerShape.Diamond, tint, 6);
            }
        }

        /// <summary>Other players' cursors on this window, in their colors, so each player sees where the others are looking.</summary>
        static void DrawTeammates(Window w, MinimapView view, Rect image)
        {
            foreach (var (name, _, tint, cell) in Mp.Teammates(w.map))
            {
                var p = PointAt(view, image, Offset(w, new Vector2(cell.x + .5f, cell.z + .5f)));
                MinimapMarkers.DrawShape(new Rect(p.x, p.y, 0, 0), MarkerShape.Diamond, tint, 8);
                var anchor = Text.Anchor; Text.Anchor = TextAnchor.LowerCenter; Text.Font = GameFont.Tiny;
                GUI.color = Color.white;
                Widgets.Label(new Rect(p.x - 60, p.y - 22, 120, 18), name);
                Text.Anchor = anchor; Text.Font = GameFont.Small;
            }
        }

        /// <summary>The local cell of a global one, if it is still inside this window.</summary>
        internal static bool Current(Window w, IntVec3 global, out IntVec3 local)
        {
            local = w.LocalCell(global);
            return w.GlobalCell(local) == global;
        }

        /// <summary>Pings drawn over the map itself, so a ping placed on the minimap shows where it points.</summary>
        static void DrawMapPings(Window w, float now)
        {
            if (MinimapPings.Active.Count == 0) return;
            var ring = MinimapMarkers.ShapeTexture(MarkerShape.Ring, false);
            var color = GUI.color;
            foreach (var ping in MinimapPings.Active)
            {
                if (ping.MapId != w.map.uniqueID || !Current(w, ping.Global, out var local)) continue;
                float t = (now - ping.Start) / MinimapPings.Seconds;
                var p = local.ToVector3Shifted().MapToUIPosition();
                var tint = ping.Kind == PingKind.Attack ? PingAttack : PingPlayer;
                for (int i = 0; i < 3; i++)
                {
                    float wave = (t * 2.5f + i / 3f) % 1f, s = 20 + 90 * wave;
                    GUI.color = new Color(tint.r, tint.g, tint.b, .9f * (1 - wave) * (1 - t * .7f));
                    GUI.DrawTexture(new Rect(p.x - s / 2, p.y - s / 2, s, s), ring);
                }
                var beam = new Color(tint.r, tint.g, tint.b, 1 - t * .7f);
                Widgets.DrawBoxSolid(new Rect(p.x - 1.5f, p.y - 70, 3, 64), beam);
                MinimapMarkers.DrawShape(new Rect(p.x, p.y - 72, 0, 0), MarkerShape.Diamond, beam, 12);
                if (ping.Sender != null && ping.Kind == PingKind.Player)
                {
                    var anchor = Text.Anchor; Text.Anchor = TextAnchor.LowerCenter; Text.Font = GameFont.Tiny;
                    GUI.color = Color.white;
                    Widgets.Label(new Rect(p.x - 80, p.y - 100, 160, 22), ping.Sender);
                    Text.Anchor = anchor; Text.Font = GameFont.Small;
                }
            }
            GUI.color = color;
        }

        internal static void Collect(Window w)
        {
            markerMap.SetTarget(w.map);
            MinimapMarkers.Collect(w.map);
        }

        internal static void NextColonist(Window w)
        {
            var crew = w.map.mapPawns.FreeColonistsSpawned;
            if (crew.Count == 0) return;
            int current = Find.Selector.SingleSelectedThing is Pawn pawn ? crew.IndexOf(pawn) : -1;
            var next = crew[(current + 1) % crew.Count];
            Find.Selector.ClearSelection();
            Find.Selector.Select(next, false);
            Find.CameraDriver.JumpToCurrentMapLoc(next.Position);
        }

        internal static void ToggleFollow(Window w)
        {
            if (!FollowCam.Enabled && !Find.Selector.SelectedObjects.Exists(o => o is Pawn p && p.Spawned && p.Map == w.map))
            {
                if (w.map.mapPawns.FreeColonistsSpawned.Count == 0) return;
                NextColonist(w);
            }
            FollowCam.Toggle();
        }

        internal static void ToggleAnchor(Window w)
        {
            if (Anchor != null) { Anchor = null; return; }
            var view = View(w);
            CylinderRender.GetGlobalViewCenter(w, out float gx, out float gz);
            Anchor = (view.MinX + view.Span / 2 + w.OriginX * GlobalGrid.ChunkSize, view.MinZ + view.Span / 2 + w.OriginZ * GlobalGrid.ChunkSize,
                MinimapSettings.ZoomIndex, gx, gz, Find.CameraDriver.RootSize);
        }

        internal static void ReturnToAnchor(Window w)
        {
            if (Anchor is not { } a) return;
            FollowCam.Enabled = false;
            CylinderRender.JumpCameraGlobal(w, a.CameraX, a.CameraZ);
            // The reference assembly hides the setter the game has.
            Traverse.Create(Find.CameraDriver).Property("RootSize").SetValue(a.RootSize);
        }

        internal static void Zoom(int steps)
        {
            if (Anchor is { } a) Anchor = a with { ZoomIndex = Math.Clamp(a.ZoomIndex + steps, 0, MinimapSettings.Zooms.Length - 1) };
            else MinimapSettings.ZoomIndex = Math.Clamp(MinimapSettings.ZoomIndex + steps, 0, MinimapSettings.Zooms.Length - 1);
        }

        static bool IconButton(Rect rect, Texture2D icon, string tip, bool on = false)
        {
            TooltipHandler.TipRegion(rect, tip);
            var color = on ? IconOn : Mouse.IsOver(rect) ? Color.white : new Color(1, 1, 1, .7f);
            var saved = GUI.color; GUI.color = color;
            GUI.DrawTexture(rect.ContractedBy(2), icon);
            GUI.color = saved;
            return Widgets.ButtonInvisible(rect);
        }

        static void HeaderButtons(Window w, Rect header, out Rect handle)
        {
            float size = header.height;
            var rect = new Rect(header.x + 2, header.y, size, size);
            bool Next(Texture2D icon, string tip, bool on = false)
            {
                bool clicked = IconButton(rect, icon, tip, on);
                rect.x += size + 2;
                return clicked;
            }
            if (Next(MinimapIcons.Power, $"Hide the minimap ({OpenWorldKeys.OpenWorld_ToggleMinimap.MainKeyLabel} shows it again).")) Enabled = false;
            if (Next(MinimapIcons.Globe, MinimapSettings.WorldView ? "Back to this window's map." : "World view: show the planet around the camera.",
                MinimapSettings.WorldView)) MinimapSettings.WorldView = !MinimapSettings.WorldView;
            if (Next(MinimapIcons.Anchor, Anchor == null
                ? "Anchor: lock the minimap at its zoom and position, and remember the camera."
                : "Release the anchor.", Anchor != null)) ToggleAnchor(w);
            if (Anchor != null && Next(MinimapIcons.Return, "Return the camera to where it was when you anchored.")) ReturnToAnchor(w);
            if (Next(MinimapIcons.Search, MinimapMarkers.FinderDef == null
                ? "Finder: mark every thing like the selected one."
                : $"Clear the {MinimapMarkers.FinderDef.label} marks.", MinimapMarkers.FinderDef != null)) MinimapMarkers.ToggleFinder(w.map);
            string pingKey = OpenWorldKeys.OpenWorld_MinimapPing.MainKey == KeyCode.None ? "" : $" ({OpenWorldKeys.OpenWorld_MinimapPing.MainKeyLabel})";
            if (Next(MinimapIcons.Ping, $"Ping: click the map or minimap to mark a spot{pingKey}.", PingArmed)) PingArmed = !PingArmed;
            if (Next(MinimapIcons.Follow, "Follow the selected pawn. If none is selected, start with the first colonist.\n\n" + "HotKeyTip".Translate() + ": "
                + OpenWorldKeys.OpenWorld_ToggleFollowCam.MainKeyLabel, FollowCam.Enabled) && Cylinder.On(w.map)) ToggleFollow(w);
            if (Next(MinimapIcons.Next, "Select and center on the next colonist in this window.")) NextColonist(w);
            float left = rect.x;
            var gear = new Rect(header.xMax - size - 2, header.y, size, size);
            if (IconButton(gear, MinimapIcons.Gear, "Minimap settings", SettingsOpen)) { if (SettingsOpen) CloseSettings(); else SettingsOpen = true; }
            handle = Rect.MinMaxRect(left, header.y, gear.x - 2, header.yMax);
            TooltipHandler.TipRegion(handle, MinimapSettings.Docked ? "Drag to move the minimap." : "Drag to move the minimap. Right-click to dock it.");
        }

        /// <summary>One line naming a minimap spot (x, z cells from the window origin), for pasting into a bug report.</summary>
        internal static string LocationReport(Window w, int x, int z)
        {
            var grid = GlobalGrid.Current;
            int gx = w.OriginX * GlobalGrid.ChunkSize + x, gz = w.OriginZ * GlobalGrid.ChunkSize + z;
            int cx = GlobalGrid.FloorDiv(gx, GlobalGrid.ChunkSize), cz = GlobalGrid.FloorDiv(gz, GlobalGrid.ChunkSize);
            int wx = GlobalGrid.Mod(gx, grid.CircumferenceCells);
            return $"Open World location: seed={Find.World.info.seedString} tile={grid.TileAtCell(wx + .5f, gz + .5f)} " +
                $"chunk=({GlobalGrid.Mod(cx, grid.CircumferenceChunks)},{cz}) cell=({wx},{gz}) local={Local(w, x, z)} " +
                $"window={w.Slots}x{w.Slots}{(w.Fixed ? " fixed" : "")} slot={w.SlotIndex(cx, cz)} owned={w.Owns(cx, cz)} " +
                $"stored={ChunkStore.Current.HasSnapshot(cx, cz)} tick={Find.TickManager.TicksGame}";
        }

        internal static void CopyLocation(Window w, int x, int z)
        {
            GUIUtility.systemCopyBuffer = LocationReport(w, x, z);
            Messages.Message("Copied location to the clipboard.", MessageTypeDefOf.TaskCompletion, false);
        }

        /// <summary>The global cell under the cursor (on the minimap or the map), else at the camera, east-west wrapped.</summary>
        internal static string CoordinatesLabel(Window w, MinimapLayout layout)
        {
            var mouse = Event.current.mousePosition;
            IntVec3 global;
            if (layout.Image.Contains(mouse) && MinimapSettings.WorldView)
                return MinimapWorld.Describe(MinimapWorld.CellAt(MinimapWorld.View(w), layout.Image, mouse));
            if (layout.Image.Contains(mouse))
            {
                var c = CellAt(w, View(w), layout.Image, mouse);
                global = new IntVec3(w.OriginX * GlobalGrid.ChunkSize + c.x, 0, w.OriginZ * GlobalGrid.ChunkSize + c.z);
            }
            else if (!layout.Panel.Contains(mouse) && UI.MouseCell().InBounds(w.map)) global = w.GlobalCell(UI.MouseCell());
            else
            {
                CylinderRender.GetGlobalViewCenter(w, out float gx, out float gz);
                global = new IntVec3(Mathf.FloorToInt(gx), 0, Mathf.FloorToInt(gz));
            }
            return $"{GlobalGrid.Mod(global.x, GlobalGrid.Current.CircumferenceCells)} x {global.z}";
        }

        /// <summary>The cell to ping: under the cursor on the minimap image, else on the map.</summary>
        static IntVec3? PingTarget(Window w, MinimapLayout layout)
        {
            var mouse = Event.current.mousePosition;
            if (Enabled && layout.Image.Contains(mouse))
            {
                if (!HasSignal(w.map) || MinimapSettings.WorldView) return null;
                var c = CellAt(w, View(w), layout.Image, mouse);
                return Local(w, c.x, c.z);
            }
            if (Enabled && (layout.Panel.Contains(mouse) || (SettingsOpen && layout.Settings.Contains(mouse)))) return null;
            var cell = UI.MouseCell();
            return cell.InBounds(w.map) ? cell : null;
        }

        internal static bool TryPing(Window w, MinimapLayout layout)
        {
            if (PingTarget(w, layout) is not { } cell) return false;
            MinimapPings.PingLocal(w, cell, PingKind.Player);
            return true;
        }

        internal static void HandleKeys(Window w)
        {
            var e = Event.current;
            if (!w.Initialized || w.Building) return;
            if (e.type == EventType.MouseDown && MinimapSettings.PingButton > 0 && e.button == MinimapSettings.PingButton)
            {
                if (TryPing(w, Layout(RightStackTop))) e.Use();
                return;
            }
            if (e.type != EventType.KeyDown) return;
            if (OpenWorldKeys.OpenWorld_ToggleMinimap.KeyDownEvent) { Enabled = !Enabled; e.Use(); }
            else if (OpenWorldKeys.OpenWorld_ToggleFollowCam.KeyDownEvent && Cylinder.On(w.map)) { ToggleFollow(w); e.Use(); }
            else if (OpenWorldKeys.OpenWorld_MinimapPing.KeyDownEvent) { TryPing(w, Layout(RightStackTop)); e.Use(); }
        }

        /// <summary>Top of vanilla's right-edge stack: alerts (154 px wide) above the letters.</summary>
        internal static float RightStackTop => Find.LetterStack.LastTopY - Find.Alerts.AlertsHeight;

        /// <summary>Panel height beyond the square image: header, footer and padding.</summary>
        static float Chrome => HeaderHeight + Pad + (MinimapSettings.Coordinates ? FooterHeight : Pad);

        /// <summary>
        /// The minimap panel. Docked, it sits in the top-right corner and moves beside the alert column once alerts and
        /// letters climb into it. Undocked, it stays where the player dragged it, kept on screen.
        /// </summary>
        internal static Rect Panel(float rightStackTop)
        {
            float chrome = Chrome;
            if (!MinimapSettings.Docked)
            {
                float side = Mathf.Min(MinimapSettings.Size, UI.screenHeight - chrome - 8, UI.screenWidth - 2 * Pad - 8);
                return new Rect(Mathf.Clamp(MinimapSettings.FloatX, 0, UI.screenWidth - side - 2 * Pad),
                    Mathf.Clamp(MinimapSettings.FloatY, 0, UI.screenHeight - side - chrome), side + 2 * Pad, side + chrome);
            }
            float top = Mathf.Clamp(UI.screenHeight - BottomMargin - chrome - MinimapSettings.DefaultSize, 0, 132);
            float size = Mathf.Min(MinimapSettings.Size, UI.screenHeight - top - BottomMargin - chrome);
            var panel = new Rect(UI.screenWidth - size - 2 * Pad - 12, top, size + 2 * Pad, size + chrome);
            if (rightStackTop < panel.yMax + 4) panel.x = UI.screenWidth - AlertColumn - panel.width - 12;
            return panel;
        }

        internal static MinimapLayout Layout(float rightStackTop)
        {
            var panel = Panel(rightStackTop);
            float side = panel.width - 2 * Pad;
            var header = new Rect(panel.x + 1, panel.y + 1, panel.width - 2, HeaderHeight - 2);
            var image = new Rect(panel.x + Pad, panel.y + HeaderHeight, side, side);
            var footer = new Rect(image.x, image.yMax, side, MinimapSettings.Coordinates ? FooterHeight : 0);
            var grip = new Rect(panel.xMax - 14, panel.yMax - 14, 14, 14);
            float height = Mathf.Min(Mathf.Max(panel.height, 460), UI.screenHeight - panel.y - 8);
            var settings = new Rect(panel.x - SettingsWidth - 2, panel.y, SettingsWidth, height);
            if (settings.x < 0) settings.x = panel.xMax + 2;
            return new MinimapLayout(panel, header, image, footer, grip, settings);
        }

        static void DrawGrip(Rect grip)
        {
            var color = new Color(1, 1, 1, Mouse.IsOver(grip) ? .7f : .25f);
            for (int i = 0; i < 3; i++)
                Widgets.DrawLine(new Vector2(grip.xMax - 3 - i * 4, grip.yMax - 2), new Vector2(grip.xMax - 2, grip.yMax - 3 - i * 4), color, 1);
            TooltipHandler.TipRegion(grip, "Drag to resize the minimap.");
        }

        static void CloseSettings()
        {
            SettingsOpen = false;
            LoadedModManager.GetMod<OpenWorldMod>().WriteSettings();
        }

        static void DrawSettings(Rect rect)
        {
            Widgets.DrawBoxSolid(rect, Background);
            var color = GUI.color; GUI.color = Border; Widgets.DrawBox(rect); GUI.color = color;
            if (Widgets.CloseButtonFor(rect.ContractedBy(2))) CloseSettings();
            MinimapSettingsUI.Draw(new Rect(rect.x + 6, rect.y + 22, rect.width - 8, rect.height - 26), ref settingsScroll, ref settingsHeight);
        }

        public static void OnGUI(Window w)
        {
            HandleKeys(w);
            if (!w.Initialized || w.Building || !WorldRendererUtility.DrawingMap || Find.UIRoot.screenshotMode.FiltersCurrentEvent) return;
            var e = Event.current;
            float now = Time.realtimeSinceStartup;
            MinimapPings.Expire();
            if (e.type == EventType.Repaint) DrawMapPings(w, now);
            var layout = Layout(RightStackTop);
            if (!Enabled)
            {
                ArmedPing(w, layout, e);
                return;
            }
            var (panel, image) = (layout.Panel, layout.Image);
            int id = GUIUtility.GetControlID(controlHint, FocusType.Passive, panel);
            int dragId = GUIUtility.GetControlID(dragHint, FocusType.Passive, layout.Header);
            int gripId = GUIUtility.GetControlID(gripHint, FocusType.Passive, layout.Grip);
            if (e.type == EventType.Repaint)
            {
                Draw(w, layout);
                TooltipHandler.TipRegion(image, MinimapSettings.WorldView ? WorldTooltip : Tooltip);
                if (MinimapSettings.Coordinates)
                {
                    var anchor = Text.Anchor; Text.Font = GameFont.Tiny; Text.Anchor = TextAnchor.MiddleCenter;
                    GUI.color = new Color(1, 1, 1, .8f);
                    Widgets.Label(layout.Footer, CoordinatesLabel(w, layout));
                    GUI.color = Color.white; Text.Anchor = anchor; Text.Font = GameFont.Small;
                }
                DrawGrip(layout.Grip);
            }
            HeaderButtons(w, layout.Header, out var handle);
            if (SettingsOpen) DrawSettings(layout.Settings);
            if (ArmedPing(w, layout, e)) return;
            bool signalOk = HasSignal(w.map);
            bool free = !Mouse.IsInputBlockedNow;
            if (e.type == EventType.ScrollWheel && image.Contains(e.mousePosition) && signalOk)
            {
                if (MinimapSettings.WorldView) MinimapWorld.Zoom(e.delta.y < 0 ? 1 : -1);
                else Zoom(e.delta.y < 0 ? 1 : -1);
                e.Use();
            }
            if (e.type == EventType.MouseDown && e.button == 1 && free)
            {
                if (image.Contains(e.mousePosition) && signalOk && !MinimapSettings.WorldView)
                {
                    var c = CellAt(w, View(w), image, e.mousePosition);
                    var local = Local(w, c.x, c.z);
                    var options = new List<FloatMenuOption>
                    {
                        new("Ping here", () => MinimapPings.PingLocal(w, local, PingKind.Player)),
                        new("Copy location for bug report", () => CopyLocation(w, c.x, c.z)),
                    };
                    foreach (var (name, map, _, cell) in Mp.Teammates())
                        options.Add(new FloatMenuOption("Jump to " + name, () => CameraJumper.TryJump(new GlobalTargetInfo(cell, map))));
                    Find.WindowStack.Add(new FloatMenu(options));
                    e.Use();
                }
                else if (handle.Contains(e.mousePosition))
                {
                    var options = new List<FloatMenuOption> { new("Minimap settings", () => SettingsOpen = true) };
                    if (!MinimapSettings.Docked) options.Insert(0, new FloatMenuOption("Dock to the top-right corner", () => MinimapSettings.Docked = true));
                    Find.WindowStack.Add(new FloatMenu(options));
                    e.Use();
                }
            }
            if (e.type == EventType.MouseDown && e.button == 0 && free)
            {
                if (layout.Grip.Contains(e.mousePosition)) { GUIUtility.hotControl = gripId; dragStart = e.mousePosition; dragStartSize = MinimapSettings.Size; e.Use(); }
                else if (image.Contains(e.mousePosition) && signalOk)
                {
                    if (MinimapSettings.WorldView) MinimapWorld.Pinned = MinimapWorld.View(w); else pinned = View(w);
                    GUIUtility.hotControl = id;
                }
                else if (handle.Contains(e.mousePosition)) { GUIUtility.hotControl = dragId; dragStart = e.mousePosition - panel.position; e.Use(); }
            }
            if (GUIUtility.hotControl == dragId && e.type == EventType.MouseDrag)
            {
                MinimapSettings.Docked = false;
                MinimapSettings.FloatX = e.mousePosition.x - dragStart.x; MinimapSettings.FloatY = e.mousePosition.y - dragStart.y;
                e.Use();
            }
            if (GUIUtility.hotControl == gripId && e.type == EventType.MouseDrag)
            {
                var delta = e.mousePosition - dragStart;
                // Docked, the panel grows leftward from the screen edge, so dragging left grows it too.
                float grow = Mathf.Abs(delta.x) > Mathf.Abs(delta.y) ? (MinimapSettings.Docked ? -delta.x : delta.x) : delta.y;
                MinimapSettings.Size = Mathf.Clamp(dragStartSize + grow, MinimapSettings.MinSize, MinimapSettings.MaxSize);
                e.Use();
            }
            if (GUIUtility.hotControl == id && ((e.type == EventType.MouseDown && e.button == 0) || e.type == EventType.MouseDrag))
            {
                IntVec3 target;
                if (!MinimapSettings.WorldView) { var c = CellAt(w, View(w), image, e.mousePosition); target = Local(w, c.x, c.z); }
                else if (!MinimapWorld.LocalOf(w, MinimapWorld.CellAt(MinimapWorld.View(w), image, e.mousePosition), out target)) target = IntVec3.Invalid;
                if (target.IsValid) { FollowCam.Enabled = false; Find.CameraDriver.JumpToCurrentMapLoc(target); }
                e.Use();
            }
            if (e.type == EventType.MouseUp && e.button == 0 && (GUIUtility.hotControl == id || GUIUtility.hotControl == dragId || GUIUtility.hotControl == gripId))
            {
                bool moved = GUIUtility.hotControl != id;
                GUIUtility.hotControl = 0; pinned = null; MinimapWorld.Pinned = null; e.Use();
                if (moved) LoadedModManager.GetMod<OpenWorldMod>().WriteSettings();
            }
            // Clicks on the panel's chrome never fall through to the map below.
            if ((e.type == EventType.MouseDown || e.type == EventType.ScrollWheel)
                && (panel.Contains(e.mousePosition) || (SettingsOpen && layout.Settings.Contains(e.mousePosition)))) e.Use();
        }

        /// <summary>With the ping tool armed, the next left click on the map or minimap places a ping.</summary>
        static bool ArmedPing(Window w, MinimapLayout layout, Event e)
        {
            if (!PingArmed) return false;
            if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape) { PingArmed = false; e.Use(); return true; }
            if (e.type != EventType.MouseDown || Mouse.IsInputBlockedNow) return false;
            if (Enabled && layout.Header.Contains(e.mousePosition)) return false;
            if (e.button == 0 && TryPing(w, layout)) { PingArmed = false; e.Use(); return true; }
            if (e.button == 1) { PingArmed = false; e.Use(); return true; }
            return false;
        }

        [HarmonyPatch(typeof(PlaySettings), nameof(PlaySettings.DoPlaySettingsGlobalControls))]
        static class ToggleButton
        {
            static void Postfix(WidgetRow row, bool worldView)
            {
                if (!worldView && MinimapSettings.ShowButton && Windows.IsWindow(Find.CurrentMap))
                    row.ToggleableIcon(ref Enabled, TexButton.ShowWorldFeatures, "Display a minimap of the current window");
            }
        }
    }
}
