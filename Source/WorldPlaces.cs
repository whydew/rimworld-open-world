using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    public sealed partial class WorldMapUi
    {
        internal sealed class Place : IExposable
        {
            public string Name;
            public IntVec3 Chunk;
            public bool Site, Retired;
            public int TileId = -1;
            public void ExposeData()
            {
                Scribe_Values.Look(ref Name, "name");
                Scribe_Values.Look(ref Chunk, "chunk");
                Scribe_Values.Look(ref TileId, "tile", -1);
                Scribe_Values.Look(ref Site, "site");
                Scribe_Values.Look(ref Retired, "retired");
            }
        }

        internal List<Place> places = new();
        readonly List<IntVec3> outposts = new();
        internal IntVec3 Primary = IntVec3.Invalid;
        Place Designation(IntVec3 c) => places.FirstOrDefault(p => p.Site && p.Chunk == c);
        internal bool HasDesignation(IntVec3 c) => Designation(c) != null;
        internal bool Abandoned(IntVec3 c) => Designation(c)?.Retired == true;
        internal string BaseName(HashSet<IntVec3> keys) =>
            places.FirstOrDefault(p => p.Site && !p.Retired && keys.Contains(p.Chunk))?.Name ?? "Player base";

        public override void ExposeData()
        {
            Scribe_Collections.Look(ref places, "places", LookMode.Deep);
            places ??= new();
            Scribe_Values.Look(ref Primary, "primary", IntVec3.Invalid);
        }

        // Vanilla quest generation needs an occupied map even when the original
        // settlement is stored. Never nominate a loader or a generation scratch map.
        [HarmonyPatch(typeof(Map), nameof(Map.IsPlayerHome), MethodType.Getter)]
        static class HomeMap
        {
            static void Postfix(Map __instance, ref bool __result)
            {
                // Door path costs also ask this from a worker thread.
                if (!__result && Windows.TryGetInitialized(__instance, out var w))
                    __result = w.QuestHome;
            }
        }

        public override void LoadedGame() => LongEventHandler.ExecuteWhenFinished(UpdateQuestHome);

        // MapPawns uses main-thread-only pooled lists. Publish just the result.
        internal void UpdateQuestHome()
        {
            var windows = Windows.All;
            Window home = null;
            foreach (var w in windows)
            {
                if (w.Building || w.Idle || w.Fixed || w.map.mapPawns.FreeColonistsSpawnedCount == 0) continue;
                home ??= w;
                if (!Primary.IsValid) break;
                var c = w.ResolveChunk(Primary.x, Primary.z);
                if (w.InRange(c.x, c.z) && w.Owns(c.x, c.z)) { home = w; break; }
            }
            foreach (var w in windows) w.QuestHome = w == home;
        }

        static PlanetTile Tile(Place p) => new(p.TileId >= 0 ? p.TileId : GlobalGrid.Current.TileAtChunk(p.Chunk.x, p.Chunk.z), Find.WorldGrid.Surface);
        static bool OnScreen(IntVec3 c, out Vector2 point) =>
            Project(Point(c.x * 50 + 25, c.z * 50 + 25), Find.WorldCamera.transform.position, out point);

        void DrawPlaces()
        {
            foreach (var p in places)
            {
                if (p.Retired || !OnScreen(p.Chunk, out var point)) continue;
                var rect = Centered(point + new Vector2(0, 21), Mathf.Min(190, Text.CalcSize(p.Name).x + 14), 25);
                Widgets.DrawWindowBackground(rect);
                var anchor = Text.Anchor;
                Text.Anchor = TextAnchor.MiddleCenter;
                Widgets.Label(rect, p.Name);
                Text.Anchor = anchor;
            }
        }

        void PlaceMenu(Event e, Destination fast, PlanetTile tile)
        {
            if (!tile.Valid || tile.Layer != Find.WorldGrid.Surface) return;
            var mouse = e.mousePosition;
            Refresh(true);
            var options = new List<FloatMenuOption>();
            if (fast != null) options.Add(new FloatMenuOption("Fast travel to " + fast.Name, () => FastTravel.GroupMenu(fast)));
            void Rename(Place p) => Find.WindowStack.Add(new NamePlace(p.Name, name =>
                MpSync.NamePlace(places.IndexOf(p), name, p.TileId, p.Chunk, p.Site)));
            options.Add(new FloatMenuOption("Add map marker...", () => Rename(new Place { Name = "Marker", TileId = tile.tileId, Chunk = Destinations.Address(tile) })));
            foreach (var p in places.Where(p => !p.Site && (Tile(p) == tile ||
                OnScreen(p.Chunk, out var point) && Centered(point + new Vector2(0, 21), 190, 25).Contains(mouse))))
            {
                options.Add(new FloatMenuOption("Rename " + p.Name + "...", () => Rename(p)));
                options.Add(new FloatMenuOption("Remove " + p.Name, () => MpSync.RemovePlace(places.IndexOf(p))));
                AddRoutes(options, p);
            }
            if (outposts.Count > 0)
                options.Add(new FloatMenuOption("Manage home and outposts...", () =>
                    Find.WindowStack.Add(new FloatMenu(outposts.Select(c =>
                        new FloatMenuOption($"{Designation(c)?.Name ?? "Outpost"} ({c.x}, {c.z})" +
                            (Abandoned(c) ? " - abandoned" : Primary == c ? " - home" : ""),
                            () => Manage(c, Rename))).ToList()))));
            Find.WindowStack.Add(new FloatMenu(options));
            e.Use();
        }

        /// <summary>Names the place at <paramref name="index"/>; -1 adds a place, or names the outpost designation at <paramref name="chunk"/>.</summary>
        internal void SetPlaceName(int index, string name, int tileId, IntVec3 chunk, bool site)
        {
            var p = index >= 0 && index < places.Count ? places[index] : site ? Designation(chunk) : null;
            if (p == null) places.Add(p = new Place { TileId = tileId, Chunk = chunk, Site = site });
            p.Name = name;
            Refresh(true);
        }
        internal void RemovePlace(int index)
        {
            if (index < 0 || index >= places.Count) return;
            places.RemoveAt(index);
            Refresh(true);
        }
        internal void SetOutpost(IntVec3 chunk, bool retired, bool home)
        {
            var p = Designation(chunk);
            if (p == null) places.Add(p = new Place { Chunk = chunk, Name = "Outpost", Site = true, TileId = -1 });
            p.Retired = retired;
            if (home) Primary = chunk;
            else if (Primary == chunk) Primary = IntVec3.Invalid;
            UpdateQuestHome();
            Refresh(true);
        }

        static void AddRoutes(List<FloatMenuOption> options, Place p)
        {
            var tile = Tile(p);
            foreach (var caravan in OpenWorldCaravan.All.Where(c => c.Faction == Faction.OfPlayer))
                options.Add(new FloatMenuOption($"Send {caravan.Label} to {p.Name}", Find.World.Impassable(tile) || caravan.EventPaused ? null :
                    () =>
                    {
                        if (p.Site) MpSync.Caravan(caravan, MpSync.CaravanOp.ToCell, tile, p.Chunk * 50 + new IntVec3(25, 0, 25));
                        else MpSync.Caravan(caravan, MpSync.CaravanOp.ToTile, tile);
                    }));
        }

        void Manage(IntVec3 chunk, Action<Place> rename)
        {
            var p = Designation(chunk) ?? new Place { Chunk = chunk, Name = "Outpost", Site = true, TileId = -1 };
            void Set(bool retired, bool home) => MpSync.SetOutpost(chunk, retired, home);
            var options = new List<FloatMenuOption>
            {
                new("Rename...", () => rename(p)),
                new("Make primary home", () => Set(false, true)),
                new(p.Retired ? "Reclaim outpost" : "Abandon designation (keep buildings and supplies)",
                    () => Set(!p.Retired, false))
            };
            AddRoutes(options, p);
            Find.WindowStack.Add(new FloatMenu(options));
        }

        internal sealed class NamePlace : Verse.Window
        {
            string name;
            readonly Action<string> save;
            public NamePlace(string name, Action<string> save)
            {
                this.name = name; this.save = save;
                forcePause = doCloseX = absorbInputAroundWindow = true;
            }
            public override Vector2 InitialSize => new(340, 166);
            public override void DoWindowContents(Rect rect)
            {
                Widgets.Label(new Rect(0, 0, 240, 28), "Place name");
                name = Widgets.TextField(new Rect(0, 34, rect.width, 32), name, 24);
                if (Widgets.ButtonText(new Rect(0, 82, rect.width, 36), "Save")) Submit(name);
            }
            internal void Submit(string value)
            {
                var clean = value.Replace("<", "").Replace(">", "").Trim();
                if (clean.Length == 0) return;
                save(clean);
                Close();
            }
        }
    }
}
