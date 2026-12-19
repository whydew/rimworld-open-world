using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    public sealed partial class WorldMapUi : GameComponent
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
        readonly HashSet<ChunkSnapshot> newlyStored = new();
        float nextColonists, nextBase;
        int hovered = -1;
        string hoveredNames;
        bool active;
        internal bool ShowBaseForTest;
        internal WorldBase Base { get; private set; }
        internal IReadOnlyList<Colonist> Colonists => colonists;
        internal static WorldMapUi Current => Verse.Current.Game?.GetComponent<WorldMapUi>();
        public WorldMapUi(Game game) { }

        public override void GameComponentUpdate()
        {
            if (Verse.Current.ProgramState == ProgramState.Playing && !LongEventHandler.AnyEventNowOrWaiting) UpdateQuestHome();
            if (newlyStored.Count > 0 && !Loading.Busy && Verse.Current.ProgramState == ProgramState.Playing && !LongEventHandler.AnyEventNowOrWaiting)
            {
                var windows = Windows.All;
                if (!windows.Any(w => w.Transferring || w.Building))
                {
                    var home = WorldBase.FindBase(windows, new List<Colonist>(), newlyStored);
                    newlyStored.Clear();
                    nextBase = nextColonists = 0;
                    if (home?.State == WorldBase.SimulationState.Stored && home.NewlyStored)
                        Messages.Message(WorldBase.StoredWarning, MessageTypeDefOf.CautionInput);
                }
            }
            if (!active || WorldRendererUtility.WorldSelected) return;
            active = false;
            colonists.Clear(); Base = null; nextColonists = nextBase = 0;
        }

        internal void RecordStored(ChunkSnapshot snapshot)
        {
            if (WorldBase.BuildingCount(snapshot) > 0) newlyStored.Add(snapshot);
        }

        internal void Refresh(bool force = false)
        {
            float now = Time.realtimeSinceStartup;
            if (!force && now < nextColonists) return;
            nextColonists = now + .5f;
            var windows = Windows.All.Where(w => !w.Building && !w.Transferring).ToList();
            colonists.Clear(); hovered = -1;
            foreach (var w in windows)
                foreach (var p in w.map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer))
                {
                    if (!p.IsColonist || OpenWorldCaravan.IsMember(p)) continue;
                    var c = w.GlobalCell(p.Position);
                    colonists.Add(new Colonist(p, c, Point(c.x + .5f, c.z + .5f), p.LabelShortCap));
                }
            while (counts.Count <= colonists.Count) counts.Add(counts.Count.ToString());
            if (force || now >= nextBase)
            {
                nextBase = now + 2f;
                outposts.Clear();
                Base = WorldBase.FindBase(windows, colonists, catalog: outposts);
            }
        }

        static Vector3 Point(float x, float z) => GlobalGrid.Current.DirectionOfCell(x, z) * 100f;
        static Rect Centered(Vector2 point, float width, float height) => new Rect(point.x - width / 2, point.y - height / 2, width, height);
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
            DrawPlaces();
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
                GUI.color = Base.State switch
                {
                    WorldBase.SimulationState.Stored => new Color(.95f, .70f, .39f),
                    WorldBase.SimulationState.Loader => new Color(.47f, .83f, 1f),
                    _ => new Color(.71f, .92f, .52f)
                };
                GUI.DrawTexture(home.ContractedBy(3), TexButton.AutoHomeArea);
                GUI.color = color;
                if (ShowBaseForTest || (hover && home.Contains(mouse)))
                {
                    const int width = 284;
                    Text.Font = GameFont.Small;
                    float height = 124 + Text.CalcHeight(Base.SimulationDetails, width - 18);
                    var panel = new Rect(Mathf.Clamp(home.xMax + 8, 8, UI.screenWidth - width - 8),
                        Mathf.Clamp(home.y, 8, UI.screenHeight - height - 8), width, height);
                    Widgets.DrawWindowBackground(panel);
                    Text.Font = GameFont.Small; Text.Anchor = TextAnchor.UpperLeft;
                    Widgets.Label(new Rect(panel.x + 9, panel.y + 6, panel.width - 18, 26), $"{Base.Name} ({Base.StatusLabel})");
                    Widgets.Label(new Rect(panel.x + 9, panel.y + 31, panel.width - 18, 84), Base.Details);
                    Widgets.Label(new Rect(panel.x + 9, panel.y + 116, panel.width - 18, height - 120), Base.SimulationDetails);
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

        internal void Click(Event e, PlanetTile? tileOverride = null)
        {
            if (e.button == 1)
            {
                if (Find.WorldSelector.SelectedObjects.Any(o => o is OpenWorldCaravan || o is Caravan)) return;
                Destination d = null;
                foreach (var obj in GenWorldUI.WorldObjectsUnderMouse(UI.MousePositionOnUI))
                {
                    if (obj is not Settlement) continue;
                    d = FastTravel.AtTile(obj.Tile, obj);
                    if (d != null) break;
                }
                var tile = tileOverride ?? GenWorld.MouseTile();
                d ??= FastTravel.AtTile(tile);
                PlaceMenu(e, FastTravel.Enabled ? d : null, tile); return;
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
                    else if (FastTravel.Enabled) FastTravel.GroupMenu(Base.Target());
                }
                e.Use(); return;
            }
            for (int i = 0; i < clusters.Count; i++)
            {
                if (!clusters[i].Hit.Contains(e.mousePosition)) continue;
                var pawns = new List<Pawn>();
                for (int p = 0; p < membership.Count; p++)
                    if (membership[p] == i && colonists[p].Pawn.Spawned) pawns.Add(colonists[p].Pawn);
                if (pawns.Count > 0) Find.WindowStack.Add(new FloatMenu(MarkerOptions(pawns)));
                e.Use(); return;
            }
        }

        /// <summary>Clicking a colonist marker: fast travel (if enabled), form caravan, or zoom to a colonist.</summary>
        internal static List<FloatMenuOption> MarkerOptions(List<Pawn> pawns)
        {
            var options = new List<FloatMenuOption>();
            var allWindows = pawns.Select(p => p.Map?.GetComponent<Window>()).Where(w => w?.Initialized == true && !w.Idle && !w.Building).Distinct().ToList();
            foreach (var w in allWindows.Where(FastTravel.CanStart))
                options.Add(new FloatMenuOption(allWindows.Count == 1 ? "Fast travel..."
                    : "Fast travel with " + string.Join(", ", w.Group.Select(p => p.LabelShortCap)) + "...", () => FastTravel.TargetFrom(w)));
            foreach (var w in allWindows)
                options.Add(new FloatMenuOption(allWindows.Count == 1 ? "Form caravan..."
                    : "Form caravan from " + string.Join(", ", w.Group.Select(p => p.LabelShortCap)) + "...", () => Find.WindowStack.Add(new Dialog_FormCaravan(w.map))));
            foreach (var pawn in pawns)
                options.Add(new FloatMenuOption("Zoom to " + pawn.LabelShortCap, () => { if (pawn.Spawned) CameraJumper.TryJumpAndSelect(pawn); }));
            return options;
        }

        // The window maps' world objects (the colony settlement, travelling-group camps) follow their group's
        // window; the colonist markers stand in for them, so they are neither drawn nor selectable.
        internal static bool HiddenParent(WorldObject o) => o is MapParent p && Windows.IsWindow(p.Map);

        [HarmonyPatch(typeof(ExpandableWorldObjectsUtility), nameof(ExpandableWorldObjectsUtility.HiddenByRules))]
        static class HideExpandingIcon
        {
            static void Postfix(WorldObject wo, ref bool __result) => __result |= HiddenParent(wo);
        }

        [HarmonyPatch]
        static class HideStaticIcon
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(WorldDrawLayer_WorldObjects_Expandable), "ShouldSkip");
                yield return AccessTools.Method(typeof(WorldDrawLayer_WorldObjects_NonExpandable), "ShouldSkip");
            }
            static void Postfix(WorldObject worldObject, ref bool __result) => __result |= HiddenParent(worldObject);
        }

        [HarmonyPatch(typeof(WorldObject), nameof(WorldObject.SelectableNow), MethodType.Getter)]
        static class Unselectable
        {
            static void Postfix(WorldObject __instance, ref bool __result) => __result &= !HiddenParent(__instance);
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
