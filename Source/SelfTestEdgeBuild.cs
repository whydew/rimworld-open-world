using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        // The optional no-build border removal (NoBuildBorder): setting off/on, construction and zones at the physical
        // seam, footprints at the moving wrap edge, pending slots, recycling, relocation, save/load, settings round trip,
        // raid and visitor arrivals, and a simulated third-party border-removal mod.
        public static IEnumerable<Func<bool>> EdgeBuild()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            var map = Find.CurrentMap; var window = map.GetComponent<Window>();
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused; window.AutoMove = false;
            yield return () => !Loading.Busy;
            int size = map.Size.x;
            if (!SelfTest.Check(Cylinder.On(map) && !window.Fixed && map.Size.z == size, "edgebuild: the start window is a moving torus window")) yield break;
            SelfTest.Check(NoBuildBorder.Enabled, "edgebuild: the setting is on in a fresh profile");
            NoBuildBorder.Enabled = false;

            // Keep each wrap edge inside the map, so a footprint could straddle it.
            if (window.EastEdge == size - 1) { window.Recycle(1, 0); yield return () => !Loading.Busy; }
            if (window.NorthEdge == size - 1) { window.Recycle(0, 1); yield return () => !Loading.Busy; }
            if (!SelfTest.Check(window.EastEdge < size - 1 && window.NorthEdge < size - 1, $"edgebuild: wrap edges east={window.EastEdge} north={window.NorthEdge} lie inside the {size}-cell map")) yield break;

            // Fixture rows and columns at chunk centres, as far from the colonists as possible.
            int Far(Func<Pawn, int> axis) => Enumerable.Range(0, window.Slots).Select(k => k * 50 + 25)
                .OrderByDescending(v => window.Group.Select(p => Math.Abs(Cylinder.Delta(axis(p), v, size))).DefaultIfEmpty(size).Min()).First();
            int zMid = Far(p => p.Position.z), xMid = Far(p => p.Position.x);
            IntVec3 C(int x, int z) => Cylinder.Wrap(new IntVec3(x, 0, z));
            void Pad(IntVec3 at, int radius)
            {
                var rect = CellRect.CenteredOn(at, radius);
                ClearWrappedRect(map, rect);
                foreach (var c in rect) map.fogGrid.Unfog(Cylinder.Wrap(c));
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            }
            string edgeReason = "TooCloseToMapEdge".Translate();
            var wall = new Designator_Build(ThingDefOf.Wall); wall.SetStuffDef(ThingDefOf.WoodLog);
            var table = DefDatabase<ThingDef>.GetNamed("Table2x2c");
            AcceptanceReport Wall(IntVec3 c) => wall.CanDesignateCell(c);
            AcceptanceReport Table(IntVec3 c) => GenConstruct.CanPlaceBlueprintAt(table, c, Rot4.North, map, stuffDef: ThingDefOf.WoodLog);
            AcceptanceReport Zone(IntVec3 c) => new Designator_ZoneAddStockpile_Resources().CanDesignateCell(c);
            string Show(AcceptanceReport r) => r.Accepted ? "accepted" : "refused" + (r.Reason.NullOrEmpty() ? "" : $" ({r.Reason})");
            bool Edge(AcceptanceReport r) => !r.Accepted && r.Reason == edgeReason;
            SelfTest.Info($"edgebuild: size={size} east={window.EastEdge} north={window.NorthEdge} zMid={zMid} xMid={xMid}");

            var nearX = C(4, zMid + 8); var nearZ = C(xMid, size - 4); var zoneCell = C(3, zMid + 12);
            var eastPad = C(window.EastEdge, zMid); var northPad = C(xMid, window.NorthEdge); var zSeam = C(xMid, 0);
            foreach (var c in new[] { nearX, nearZ, zoneCell, eastPad, northPad, zSeam }) Pad(c, 3);

            // Off: vanilla's borders follow the physical edge, which here is a seam inside the world.
            SelfTest.Check(Edge(Wall(nearX)) && Edge(Wall(nearZ)), $"edgebuild: off: walls near the physical edge are refused ({Show(Wall(nearX))}, {Show(Wall(nearZ))})");
            SelfTest.Check(Edge(Zone(zoneCell)), $"edgebuild: off: a stockpile near the physical edge is refused ({Show(Zone(zoneCell))})");

            NoBuildBorder.Enabled = true;
            SelfTest.Check(Wall(nearX).Accepted && Wall(nearZ).Accepted, $"edgebuild: on: walls near the physical edge are accepted ({Show(Wall(nearX))}, {Show(Wall(nearZ))})");
            SelfTest.Check(Zone(zoneCell).Accepted, $"edgebuild: on: a stockpile near the physical edge is accepted ({Show(Zone(zoneCell))})");
            SelfTest.Check(Table(zSeam).Accepted, $"edgebuild: on: a 2x2 table on the physical z seam is accepted ({Show(Table(zSeam))})");
            SelfTest.Check(Edge(Table(eastPad)) && Edge(Table(northPad)),
                $"edgebuild: on: 2x2 tables across the wrap edges are refused ({Show(Table(eastPad))}, {Show(Table(northPad))})");
            SelfTest.Check(Wall(C(window.EastEdge - 1, zMid)).Accepted && Wall(C(window.EastEdge + 2, zMid)).Accepted,
                "edgebuild: on: walls one cell clear of the wrap edge's flanks are accepted");
            SelfTest.Check(new CellRect(window.EastEdge, zMid, 2, 1).InNoBuildEdgeArea(map) && !new CellRect(nearX.x - 1, nearX.z - 1, 3, 3).InNoBuildEdgeArea(map),
                "edgebuild: on: a rectangle check refuses the wrap edge and allows the physical edge");
            new Designator_ZoneAddStockpile_Resources().DesignateMultiCell(new[] { zoneCell });
            SelfTest.Check(map.zoneManager.ZoneAt(zoneCell) is Zone_Stockpile, "edgebuild: on: a stockpile is designated near the physical edge");

            // A 5x5 room built through the designator across the physical x seam: its 3x3 inside spans x = size-1, 0, 1.
            Pad(C(0, zMid), 5);
            var wallCells = new List<IntVec3>(); var inside = new List<IntVec3>();
            for (int dx = -2; dx <= 2; dx++)
                for (int dz = -2; dz <= 2; dz++)
                    (Math.Abs(dx) == 2 || Math.Abs(dz) == 2 ? wallCells : inside).Add(C(dx, zMid + dz));
            SelfTest.Check(wallCells.All(c => Wall(c).Accepted), $"edgebuild: on: every wall of a room across the seam is accepted ({wallCells.Count(c => Wall(c).Accepted)}/{wallCells.Count})");
            foreach (var c in wallCells) wall.DesignateSingleCell(c);
            SelfTest.Check(wallCells.All(c => c.GetThingList(map).Any(t => t is Blueprint_Build)), "edgebuild: on: the designator placed every wall blueprint");
            // Finish construction instantly: replace each blueprint with its wall.
            foreach (var c in wallCells)
            {
                foreach (var b in c.GetThingList(map).OfType<Blueprint_Build>().ToList()) b.Destroy(DestroyMode.Vanish);
                var built = ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.WoodLog); built.SetFaction(Faction.OfPlayer);
                GenSpawn.Spawn(built, c, map);
            }
            foreach (var c in inside) map.roofGrid.SetRoof(c, RoofDefOf.RoofConstructed);
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            var wallGlobals = wallCells.Select(c => window.GlobalCell(c)).ToList(); var insideGlobals = inside.Select(c => window.GlobalCell(c)).ToList();
            bool RoomIntact(string when)
            {
                var m = Find.CurrentMap; var w = m.GetComponent<Window>();
                int walls = wallGlobals.Count(g => w.LocalCell(g).GetEdifice(m)?.def == ThingDefOf.Wall);
                var room = w.LocalCell(insideGlobals[0]).GetRoom(m);
                bool one = room != null && insideGlobals.All(g => w.LocalCell(g).GetRoom(m) == room) && room.CellCount == 9 && !room.TouchesMapEdge;
                return SelfTest.Check(walls == wallGlobals.Count && one,
                    $"edgebuild: {when}: the seam room has {walls}/{wallGlobals.Count} walls, one enclosed room={one} (cells={room?.CellCount}, edge={room?.TouchesMapEdge})");
            }
            RoomIntact("built");
            using (var path = map.pathFinder.FindPathNow(C(-1, zMid), C(1, zMid), TraverseParms.For(TraverseMode.PassDoors)))
                SelfTest.Check(path.Found && path.NodesLeftCount <= 3, $"edgebuild: a path inside the room crosses the seam (nodes={path.NodesLeftCount})");
            foreach (var wait in Screenshot("edgebuild_seam_room", C(0, zMid), 20)) yield return wait;

            // Pending slots keep vanilla's answer, whatever the setting.
            bool Vanilla(IntVec3 c) => c.InNoBuildEdgeArea(map) == c.CloseToEdge(map, GenGrid.NoBuildEdgeWidth) && c.InNoZoneEdgeArea(map) == c.CloseToEdge(map, GenGrid.NoZoneEdgeWidth);
            int nearSlot = nearX.z / 50 * window.Slots + nearX.x / 50;
            bool added = window.Pending.Add(nearSlot);
            try
            {
                SelfTest.Check(Vanilla(nearX) && Vanilla(C(nearX.x + 20, nearX.z)) && Edge(Wall(nearX)),
                    $"edgebuild: on: a pending slot keeps vanilla's border ({Show(Wall(nearX))})");
            }
            finally { if (added) window.Pending.Remove(nearSlot); }

            // Recycling: pending strips keep vanilla's answer while they load, and the wrap edge's refusal moves with it.
            int samples = 0, mismatches = 0;
            bool SamplePending()
            {
                foreach (int slot in window.Pending.ToList())
                {
                    var r = new CellRect(slot % window.Slots * 50, slot / window.Slots * 50, 50, 50);
                    foreach (var c in new[] { r.Min, r.Min + new IntVec3(4, 0, 4), r.CenterCell, r.Max })
                    { samples++; if (!Vanilla(c)) mismatches++; }
                }
                return !Loading.Busy;
            }
            int oldEast = window.EastEdge, roomChunk = GlobalGrid.FloorDiv(window.GlobalCell(C(0, zMid)).x, 50), leavingChunk = window.LiveX;
            if (!SelfTest.Check(window.Recycle(1, 0) != null, "edgebuild: recycle east starts")) yield break;
            yield return SamplePending;
            SelfTest.Info($"edgebuild: room chunk x={roomChunk}, recycled-out chunk x={leavingChunk} ({(roomChunk == leavingChunk ? "room unloaded" : "room stayed live")})");
            SelfTest.Check(window.EastEdge == GlobalGrid.Mod(oldEast + 50, size), $"edgebuild: the wrap edge moved from {oldEast} to {window.EastEdge}");
            Pad(C(window.EastEdge, zMid), 3); Pad(C(oldEast, zMid), 3);
            SelfTest.Check(Edge(Table(C(window.EastEdge, zMid))) && Table(C(oldEast, zMid)).Accepted,
                $"edgebuild: after a recycle the new wrap edge refuses a straddling table ({Show(Table(C(window.EastEdge, zMid)))}) and the old one accepts it ({Show(Table(C(oldEast, zMid)))})");
            if (!SelfTest.Check(window.Recycle(-1, 0) != null, "edgebuild: recycle back west starts")) yield break;
            yield return SamplePending;
            SelfTest.Check(samples > 0 && mismatches == 0, $"edgebuild: pending cells kept vanilla's border during both recycles ({mismatches}/{samples} differ)");
            RoomIntact("after recycling east and back");

            // Relocating away and back stores the room's chunks as snapshots and restores them.
            var home = window.Center;
            Windows.Relocate(window, home + new IntVec3(40, 0, 0)); yield return () => !Loading.Busy;
            map = Find.CurrentMap; window = map.GetComponent<Window>(); window.AutoMove = false; Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            Windows.Relocate(window, home); yield return () => !Loading.Busy;
            map = Find.CurrentMap; window = map.GetComponent<Window>(); window.AutoMove = false; Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            RoomIntact("after relocating away and back");

            // The setting is a mod setting: it round-trips through the settings file, and an older file without it reads as on.
            string settingsPath = Path.Combine(GenFilePaths.SaveDataFolderPath, "OpenWorld_edgebuild_settings.xml");
            bool ReadSetting(string xml, bool before)
            {
                File.WriteAllText(settingsPath, xml);
                NoBuildBorder.Enabled = before;
                OpenWorldSettings read = null;
                Scribe.loader.InitLoading(settingsPath);
                try { Scribe_Deep.Look(ref read, "ModSettings"); } finally { Scribe.loader.FinalizeLoading(); }
                return NoBuildBorder.Enabled;
            }
            NoBuildBorder.Enabled = false;
            Scribe.saver.InitSaving(settingsPath, "SettingsBlock");
            try { ModSettings written = new OpenWorldSettings(); Scribe_Deep.Look(ref written, "ModSettings"); } finally { Scribe.saver.FinalizeSaving(); }
            string offXml = File.ReadAllText(settingsPath);
            bool roundTrip = ReadSetting(offXml, true);
            bool legacy = ReadSetting(System.Text.RegularExpressions.Regex.Replace(offXml, @"\s*<removeNoBuildBorder>[^<]*</removeNoBuildBorder>", ""), false);
            File.Delete(settingsPath);
            SelfTest.Check(offXml.Contains("<removeNoBuildBorder>False</removeNoBuildBorder>") && !roundTrip && legacy,
                $"edgebuild: a saved opt-out survives reload (enabled={roundTrip}) and a settings file without it reads as on (legacy={legacy})");
            NoBuildBorder.Enabled = true;

            // Save/load.
            var zoneGlobal = window.GlobalCell(zoneCell);
            var oldGame = Current.Game;
            GameDataSaveLoader.SaveGame("OpenWorld_edgebuild_selftest"); GameDataSaveLoader.LoadGame("OpenWorld_edgebuild_selftest");
            yield return () => Current.Game != oldGame && Current.ProgramState == ProgramState.Playing && Find.CurrentMap?.GetComponent<Window>()?.Initialized == true && !Loading.Busy;
            map = Find.CurrentMap; window = map.GetComponent<Window>(); window.AutoMove = false; Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            RoomIntact("after save/load");
            SelfTest.Check(map.zoneManager.ZoneAt(window.LocalCell(zoneGlobal)) is Zone_Stockpile, "edgebuild: the stockpile near the physical edge survives save/load");
            wall = new Designator_Build(ThingDefOf.Wall); wall.SetStuffDef(ThingDefOf.WoodLog);
            var fresh = C(6, zMid - 10); Pad(fresh, 2);
            SelfTest.Check(Wall(fresh).Accepted && Edge(Table(C(window.EastEdge, zMid))),
                $"edgebuild: after save/load the physical edge stays open and the wrap edge stays guarded ({Show(Wall(fresh))}, {Show(Table(C(window.EastEdge, zMid)))})");

            // Arrivals with the setting on and player walls along part of the physical edge.
            var line = Enumerable.Range(zMid + 14, 50).Select(z => C(0, z)).Where(c => !NoBuildBorder.FlanksWrapEdge(c.z, window.NorthEdge, size) &&
                c.Standable(map) && c.GetEdifice(map) == null && !c.GetThingList(map).Any(t => t is Pawn)).ToList();
            foreach (var c in line) { var w = ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.WoodLog); w.SetFaction(Faction.OfPlayer); GenSpawn.Spawn(w, c, map); }
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            bool Landed(Pawn p)
            {
                var c = p.Position; int slot = c.z / 50 * window.Slots + c.x / 50;
                return p.Spawned && p.Map == map && c.Standable(map) && (window.Owned.Count == 0 || window.Owned[slot]) && !window.Pending.Contains(slot) &&
                    c.GetTerrain(map).defName != "OpenWorld_Void";
            }
            var arrivals = new List<Pawn>();
            List<Pawn> Arrive(IncidentDef def, IncidentParms parms, string what)
            {
                var before = map.mapPawns.AllPawnsSpawned.ToHashSet();
                bool fired = def.Worker.TryExecute(parms);
                var pawns = map.mapPawns.AllPawnsSpawned.Where(p => !before.Contains(p) && p.Faction == parms.faction).ToList();
                arrivals.AddRange(pawns);
                SelfTest.Check(fired && pawns.Count > 0 && pawns.All(Landed),
                    $"edgebuild: on: {what} arrived on live standable cells ({pawns.Count(Landed)}/{pawns.Count}, fired={fired})");
                return pawns;
            }
            var hostile = Find.FactionManager.AllFactions.FirstOrDefault(f => f.def.humanlikeFaction && !f.def.hidden && f.HostileTo(Faction.OfPlayer) &&
                f.def.pawnGroupMakers?.Any(m => m.kindDef == PawnGroupKindDefOf.Combat) == true);
            if (hostile != null)
                Arrive(IncidentDefOf.RaidEnemy, new IncidentParms { target = map, points = 300, faction = hostile, forced = true,
                    raidStrategy = RaidStrategyDefOf.ImmediateAttack, raidArrivalMode = PawnsArrivalModeDefOf.EdgeWalkIn }, "an edge walk-in raid");
            else SelfTest.Info("edgebuild: no hostile humanlike faction; raid skipped");
            var friendly = Find.FactionManager.AllFactions.FirstOrDefault(f => !f.IsPlayer && f.def.humanlikeFaction && !f.def.hidden && !f.temporary &&
                !f.HostileTo(Faction.OfPlayer) && f.def.pawnGroupMakers?.Any(m => m.kindDef == PawnGroupKindDefOf.Peaceful) == true);
            if (friendly != null)
            {
                var parms = StorytellerUtility.DefaultParmsNow(IncidentDefOf.VisitorGroup.category, map);
                parms.faction = friendly; parms.forced = true;
                Arrive(IncidentDefOf.VisitorGroup, parms, "a visitor group");
            }
            else SelfTest.Info("edgebuild: no friendly humanlike faction; visitors skipped");
            foreach (var p in arrivals) if (p.Spawned) p.Destroy(DestroyMode.Vanish);

            // A third-party border-removal mod, simulated in both common shapes: a prefix that skips vanilla, and a postfix.
            var near = C(4, zMid - 16); Pad(near, 2);
            var straddle = C(window.EastEdge, zMid);
            var target = AccessTools.Method(typeof(GenGrid), nameof(GenGrid.InNoBuildEdgeArea));
            const string otherMod = "openworld.selftest.borderremoval";
            var other = new Harmony(otherMod);
            foreach (var shape in new[] { "prefix", "postfix" })
            {
                if (shape == "prefix") other.Patch(target, prefix: new HarmonyMethod(typeof(SelfTestScripts), nameof(OtherModPrefix)));
                else other.Patch(target, postfix: new HarmonyMethod(typeof(SelfTestScripts), nameof(OtherModPostfix)));
                try
                {
                    NoBuildBorder.Enabled = false;
                    SelfTest.Check(Wall(near).Accepted, $"edgebuild: {shape} mod, setting off: the other mod's removal applies ({Show(Wall(near))})");
                    NoBuildBorder.Enabled = true;
                    SelfTest.Check(Wall(near).Accepted && Edge(Table(straddle)),
                        $"edgebuild: {shape} mod, setting on: the edge stays open and the wrap edge stays guarded ({Show(Wall(near))}, {Show(Table(straddle))})");
                }
                finally { other.UnpatchAll(otherMod); }
            }
            NoBuildBorder.Enabled = false;
            SelfTest.Check(Edge(Wall(near)), $"edgebuild: with the other mod removed and the setting off, vanilla's border is back ({Show(Wall(near))})");
            SelfTest.Check(SelfTest.Errors == 0, $"edgebuild: zero red errors ({SelfTest.Errors})");
        }

        static bool OtherModPrefix(ref bool __result) { __result = false; return false; }
        static void OtherModPostfix(ref bool __result) => __result = false;
    }
}
