using System.Collections.Generic;
using System.Text;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    public sealed class WorldMapUi : GameComponent
    {
        internal readonly record struct Colonist(Pawn Pawn, IntVec3 Cell, Vector3 Point, string Name);
        readonly List<Colonist> colonists = new();
        struct Cluster
        {
            public Vector2 Point;
            public int Count;
            public Rect Hit => Centered(Point, Count > 1 ? 22 : 14);
        }
        readonly List<Cluster> clusters = new();
        readonly List<int> membership = new();
        readonly List<string> counts = new() { "", "" };
        readonly StringBuilder names = new();
        float nextColonists, nextBase;
        int hovered = -1;
        string hoveredNames;
        bool active;
        internal bool ShowBaseForTest;
        internal WorldBase Base { get; private set; }
        internal IReadOnlyList<Colonist> Colonists => colonists;
        internal static WorldMapUi Current => Verse.Current.Game.GetComponent<WorldMapUi>();
        public WorldMapUi(Game game) { }

        public override void GameComponentUpdate()
        {
            if (!active || WorldRendererUtility.WorldSelected) return;
            active = false;
            colonists.Clear(); Base = null; nextColonists = nextBase = 0;
        }

        internal void Refresh(bool force = false)
        {
            float now = Time.realtimeSinceStartup;
            if (!force && now < nextColonists) return;
            nextColonists = now + .5f;
            var windows = Windows.All;
            windows.RemoveAll(w => w.Building || w.Transferring);
            colonists.Clear(); hovered = -1;
            foreach (var w in windows)
                foreach (var p in w.map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer))
                {
                    if (!p.IsColonist) continue;
                    var c = w.GlobalCell(p.Position);
                    colonists.Add(new Colonist(p, c, Point(c.x + .5f, c.z + .5f), p.LabelShortCap));
                }
            while (counts.Count <= colonists.Count) counts.Add(counts.Count.ToString());
            if (force || now >= nextBase)
            {
                nextBase = now + 2f;
                Base = WorldBase.FindBase(windows, colonists);
            }
        }

        static Vector3 Point(float x, float z) => GlobalGrid.Current.DirectionOfCell(x, z) * 100f;
        static Rect Centered(Vector2 point, float width) => new Rect(point.x - width / 2, point.y - width / 2, width, width);
        static bool Project(Vector3 point, Vector3 camera, out Vector2 screen)
        {
            screen = default;
            if (Vector3.Dot(camera - point, point) <= 0) return false;
            screen = GenWorldUI.WorldToUIPosition(point);
            return screen.x >= 0 && screen.x <= UI.screenWidth && screen.y >= 0 && screen.y <= UI.screenHeight;
        }

        Rect Layout()
        {
            Refresh();
            var camera = Find.WorldCamera.transform.position;
            clusters.Clear(); membership.Clear();
            foreach (var marker in colonists)
            {
                if (!Project(marker.Point, camera, out var point)) { membership.Add(-1); continue; }
                int index = 0;
                while (index < clusters.Count && (clusters[index].Point - point).sqrMagnitude >= 21 * 21) index++;
                if (index == clusters.Count) clusters.Add(new Cluster { Point = point, Count = 1 });
                else
                {
                    var cluster = clusters[index];
                    cluster.Point += (point - cluster.Point) / ++cluster.Count;
                    clusters[index] = cluster;
                }
                membership.Add(index);
            }
            if (Base == null || !Project(Point(Base.Center.x, Base.Center.y), camera, out var home)) return default;
            foreach (var cluster in clusters)
                if ((cluster.Point - home).sqrMagnitude < 24 * 24) { home += new Vector2(0, -27); break; }
            return Centered(home, 26);
        }

        void Draw()
        {
            if (Event.current.type != EventType.Repaint) return;
            active = true;
            var home = Layout();
            var mouse = Event.current.mousePosition;
            bool hover = !Find.WorldTargeter.IsTargeting && !Mouse.IsInputBlockedNow;
            var color = GUI.color; var font = Text.Font; var anchor = Text.Anchor;
            Text.Font = GameFont.Tiny; Text.Anchor = TextAnchor.MiddleCenter;
            for (int i = 0; i < clusters.Count; i++)
            {
                var cluster = clusters[i];
                float size = cluster.Count > 1 ? 22 : 11;
                GUI.color = new Color(.09f, .13f, .10f);
                GUI.DrawTexture(Centered(cluster.Point, size), TexUI.DotHighlight);
                GUI.color = new Color(.71f, .92f, .52f);
                GUI.DrawTexture(Centered(cluster.Point, size - 5), TexUI.DotHighlight);
                if (cluster.Count > 1)
                {
                    GUI.color = new Color(.09f, .16f, .10f);
                    Widgets.Label(cluster.Hit, counts[cluster.Count]);
                }
            }
            GUI.color = color; Text.Font = font; Text.Anchor = anchor;
            if (home.width > 0)
            {
                Widgets.DrawWindowBackground(home);
                GUI.DrawTexture(home.ContractedBy(3), TexButton.AutoHomeArea);
                if (ShowBaseForTest || (hover && home.Contains(mouse)))
                {
                    const int width = 262, height = 118;
                    var panel = new Rect(Mathf.Clamp(home.xMax + 8, 8, UI.screenWidth - width - 8),
                        Mathf.Clamp(home.y, 8, UI.screenHeight - height - 8), width, height);
                    Widgets.DrawWindowBackground(panel);
                    Text.Font = GameFont.Small; Text.Anchor = TextAnchor.UpperLeft;
                    Widgets.Label(new Rect(panel.x + 9, panel.y + 6, panel.width - 18, 26), "Player base");
                    Widgets.Label(new Rect(panel.x + 9, panel.y + 31, panel.width - 18, 82), Base.Details);
                    Text.Font = font; Text.Anchor = anchor;
                    return;
                }
            }
            for (int i = 0; i < clusters.Count; i++)
            {
                if (!hover || !clusters[i].Hit.Contains(mouse)) continue;
                if (hovered != i)
                {
                    names.Clear();
                    for (int p = 0; p < membership.Count; p++)
                        if (membership[p] == i)
                        {
                            if (names.Length > 0) names.Append(", ");
                            names.Append(colonists[p].Name);
                        }
                    hoveredNames = names.ToString(); hovered = i;
                }
                Text.Font = GameFont.Tiny; Text.Anchor = TextAnchor.UpperLeft;
                float width = Mathf.Min(260, Text.CalcSize(hoveredNames).x + 16);
                float height = Text.CalcHeight(hoveredNames, width - 12) + 8;
                var tip = new Rect(Mathf.Clamp(mouse.x + 14, 0, UI.screenWidth - width), Mathf.Clamp(mouse.y + 20, 0, UI.screenHeight - height), width, height);
                Widgets.DrawWindowBackground(tip);
                Widgets.Label(tip.ContractedBy(4), hoveredNames);
                Text.Font = font; Text.Anchor = anchor;
                return;
            }
            hovered = -1;
        }

        void Click(Event e)
        {
            if (e.button == 1)
            {
                Destination d = null;
                foreach (var obj in GenWorldUI.WorldObjectsUnderMouse(UI.MousePositionOnUI))
                {
                    if (obj is not Settlement) continue;
                    d = FastTravel.AtTile(obj.Tile, obj);
                    if (d != null) break;
                }
                d ??= FastTravel.AtTile(GenWorld.MouseTile());
                if (d == null) return;
                FastTravel.GroupMenu(d); e.Use(); return;
            }
            if (e.button != 0) return;
            var home = Layout();
            if (home.Contains(e.mousePosition))
            {
                var site = Base;
                Refresh(true); // Loading or recycling may have changed the cached view cell.
                if (Base != null && Base.Arrival == site.Arrival)
                {
                    if (Base.Loaded != null) CameraJumper.TryJump(Base.ViewCell, Base.Loaded.map);
                    else FastTravel.GroupMenu(Base.Target());
                }
                e.Use(); return;
            }
            for (int i = 0; i < clusters.Count; i++)
            {
                if (!clusters[i].Hit.Contains(e.mousePosition)) continue;
                if (clusters[i].Count == 1)
                {
                    var pawn = colonists[membership.IndexOf(i)].Pawn;
                    if (pawn.Spawned) CameraJumper.TryJumpAndSelect(pawn);
                }
                else
                {
                    var options = new List<FloatMenuOption>();
                    for (int p = 0; p < membership.Count; p++)
                    {
                        if (membership[p] != i) continue;
                        var marker = colonists[p];
                        if (marker.Pawn.Spawned)
                            options.Add(new FloatMenuOption(marker.Name, () => { if (marker.Pawn.Spawned) CameraJumper.TryJumpAndSelect(marker.Pawn); }));
                    }
                    if (options.Count > 0) Find.WindowStack.Add(new FloatMenu(options));
                }
                e.Use(); return;
            }
        }

        static bool Visible => Verse.Current.ProgramState == ProgramState.Playing && WorldRendererUtility.WorldSelected
            && Find.WorldCamera.gameObject.activeInHierarchy && PlanetLayer.Selected == Find.WorldGrid.Surface
            && !Find.UIRoot.screenshotMode.FiltersCurrentEvent;

        [HarmonyPatch(typeof(WorldInterface), nameof(WorldInterface.WorldInterfaceOnGUI))]
        static class DrawMarkers
        {
            static void Postfix() { if (Visible) Current.Draw(); }
        }

        [HarmonyPatch(typeof(WorldInterface), nameof(WorldInterface.HandleLowPriorityInput))]
        static class ClickMarkers
        {
            static void Prefix()
            {
                var e = Event.current;
                if (e.type == EventType.MouseDown && Visible && !Find.WorldTargeter.IsTargeting
                    && !Find.WorldInterface.tilePicker.Active && !Mouse.IsInputBlockedNow) Current.Click(e);
            }
        }
    }
}
