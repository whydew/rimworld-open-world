using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using HarmonyLib;
using RimWorld;
using RimWorld.BaseGen;
using RimWorld.Planet;
using Verse;
using Verse.AI.Group;

namespace OpenWorld
{
    public static class Settlements
    {
        public static bool Generating;
        public static CellRect Chunk, Base;
        static int seed, sequence;
        public static int NextSeed() => unchecked(seed + ++sequence * 176681);
        static int Seed(int x, int z) => unchecked(GlobalGrid.Current.Seed ^ GlobalGrid.Mod(x, GlobalGrid.Current.CircumferenceChunks) * 73856093 ^ z * 19349663);
        static Destination DestinationAt(int x, int z) => Destinations.Current.At(new IntVec3(x, 0, z)).FirstOrDefault(d => d.Settlement?.Faction != null && !d.Settlement.Destroyed);
        public static CellRect? Clearing(int x, int z, CellRect chunk)
        {
            if (DestinationAt(x, z) == null) return null;
            using (Rand.Block(Seed(x, z)))
            {
                int width = Rand.RangeInclusive(34, 38), height = Rand.RangeInclusive(34, 38);
                return new CellRect(chunk.CenterCell.x - width / 2, chunk.CenterCell.z - height / 2, width, height).ExpandedBy(4);
            }
        }
        static readonly Action<SymbolStack.Element> resolve = AccessTools.MethodDelegate<Action<SymbolStack.Element>>(AccessTools.Method(typeof(BaseGen), "Resolve"));
        static readonly AccessTools.FieldRef<bool> working = AccessTools.StaticFieldRefAccess<bool>(AccessTools.Field(typeof(BaseGen), "working"));
        static readonly AccessTools.FieldRef<string> symbolPath = AccessTools.StaticFieldRefAccess<string>(AccessTools.Field(typeof(BaseGen), "currentSymbolPath"));
        public static IEnumerable<bool> Steps(Map map, int x, int z, CellRect chunk)
        {
            var destination = DestinationAt(x, z);
            if (destination == null || GlobalGrid.Current.IsPolar(z)) yield break;
            var faction = destination.Settlement.Faction;
            var settings = new GlobalSettings { map = map, minBuildings = 1, minBarracks = 1, minThroneRooms = faction == Faction.OfEmpire ? 1 : 0 };
            settings.ClearResult();
            var stack = new SymbolStack(); var used = new List<CellRect>();
            int localSeed = Seed(x, z), localSequence = 0, main = 0, count = 0; double total = 0, worst = 0;
            var baseRect = CellRect.Empty;
            using (Rand.Block(localSeed))
            {
                int width = Rand.RangeInclusive(34, 38), height = Rand.RangeInclusive(34, 38);
                var rect = baseRect = new CellRect(chunk.CenterCell.x - width / 2, chunk.CenterCell.z - height / 2, width, height);
                foreach (var c in rect.ExpandedBy(4)) if (c.GetRoof(map)?.isNatural == true) map.roofGrid.SetRoof(c, null);
                stack.Push("settlement", new ResolveParams { rect = rect, faction = faction, edgeThingMustReachMapEdge = false,
                    singlePawnSpawnCellExtraPredicate = c => chunk.Contains(c) && c.Standable(map), settlementPawnGroupSeed = localSeed });
            }
            while (!stack.Empty && count < 100000)
            {
                Perf.PerfProbe.Hitch("settlement"); var timer = Stopwatch.StartNew();
                var oldSettings = BaseGen.globalSettings; var oldStack = BaseGen.symbolStack;
                var oldUsed = MapGenerator.GetVar<List<CellRect>>("UsedRects");
                bool oldWorking = working(), oldGenerating = Generating; string oldPath = symbolPath();
                int oldSeed = seed, oldSequence = sequence; var (oldChunk, oldBase) = (Chunk, Base);
                var element = stack.Pop();
                try
                {
                    using var scope = new SnapshotScope();
                    BaseGen.globalSettings = settings; BaseGen.symbolStack = stack; MapGenerator.SetVar("UsedRects", used);
                    working() = true; symbolPath() = element.symbolPath; Generating = true; Chunk = chunk; Base = baseRect; seed = localSeed; sequence = localSequence;
                    if (stack.Count == main) { settings.mainRect = element.resolveParams.rect; main--; }
                    using (Rand.Block(map.NextGenSeed))
                    {
                        try { resolve(element); }
                        catch (Exception ex) { Log.Error($"[OpenWorld] Error resolving settlement symbol {element.symbol}: {ex}"); }
                    }
                    localSequence = sequence;
                }
                finally
                {
                    MapGenerator.SetVar("UsedRects", oldUsed ?? new List<CellRect>()); BaseGen.globalSettings = oldSettings; BaseGen.symbolStack = oldStack;
                    working() = oldWorking; symbolPath() = oldPath; Generating = oldGenerating; (Chunk, Base) = (oldChunk, oldBase); seed = oldSeed; sequence = oldSequence;
                }
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                double ms = timer.Elapsed.TotalMilliseconds; total += ms; worst = Math.Max(worst, ms); count++;
                if (ms > 100) Perf.TestLog.Trace($"[OWTEST] perf settlementSymbol symbol={element.symbol} ms={ms:F1}");
                yield return true;
            }
            if (!stack.Empty) { Log.Error("[OpenWorld] Settlement symbol limit exceeded"); stack.Clear(); }
            var finish = Stopwatch.StartNew(); Perf.PerfProbe.Hitch("settlement");
            settings.landingPadsGenerated = settings.basePart_landingPadsResolved; settings.Clear();
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); map.powerNetManager.UpdatePowerNetsAndConnections_First();
            Defend(map, new IntVec3(x, 0, z));
            if (SelfTest.Enabled)
            {
                var rooms = baseRect.Cells.Select(c => c.GetRoom(map)).Where(r => r != null && !r.PsychologicallyOutdoors).Distinct().ToList();
                int closed = rooms.Count(r => !Patch_SettlementMapEdge.ReachesClearing(map, baseRect, r.Cells.First(), TraverseParms.For(TraverseMode.PassDoors)));
                SelfTest.Check(rooms.Count > 0 && closed == 0, $"settlement: {rooms.Count - closed}/{rooms.Count} rooms at ({x},{z}) have a door out");
            }
            var defenders = map.mapPawns.SpawnedPawnsInFaction(faction).Where(p => p.RaceProps.Humanlike && chunk.Contains(p.Position)).ToList();
            if (SelfTest.Enabled && map.GetComponent<Window>() is Window w && w.Pending.Contains(w.SlotIndex(x, z)))
                SelfTest.Check(WindowCreation.Suspended(map),
                    $"settlement: {defenders.Count} defenders cannot tick while chunk ({x},{z}) is pending");
            destination.DefenderIds = defenders.Select(p => p.thingIDNumber).ToList();
            destination.TraderId = defenders.FirstOrDefault(p => !p.Downed)?.thingIDNumber ?? -1;
            double finishMs = finish.Elapsed.TotalMilliseconds; total += finishMs; worst = Math.Max(worst, finishMs); count++;
            Perf.TestLog.Trace($"[OWTEST] perf settlement ms={total:F1} chunk=({x},{z}) faction={faction.Name} steps={count} worstStepMs={worst:F1}");
            yield return true;
        }
        public static void Defend(Map map, IntVec3 chunk)
        {
            var rect = map.GetComponent<Window>().SlotRect(chunk.x, chunk.z);
            foreach (var d in Destinations.Current.At(chunk).Where(d => d.Settlement?.Faction != null))
            {
                var faction = d.Settlement.Faction;
                var pawns = map.mapPawns.AllPawnsSpawned.Where(p => rect.Contains(p.Position) && p.Faction == faction && p.RaceProps.Humanlike && p.GetLord() == null).ToList();
                if (pawns.Count > 0) LordMaker.MakeNewLord(faction, new LordJob_DefendBase(faction, rect.CenterCell, 25000), map, pawns);
            }
        }
        // A defender can chase colonists into another window or be stored when its chunk unloads.
        // Lords are rebuilt on reload, so use the original pawns' persistent IDs.
        static bool HasDefenders(Destination d, Window w)
        {
            var faction = d.Settlement.Faction;
            // Pre-roster saves only recorded the trader. Recover the local garrison on first visit.
            d.DefenderIds ??= w.map.mapPawns.SpawnedPawnsInFaction(faction)
                .Where(p => p.RaceProps.Humanlike && Windows.Distance(Windows.Chunk(w, p), d.Chunk) <= 1)
                .Select(p => p.thingIDNumber).Append(d.TraderId).Distinct().ToList();
            foreach (var window in Windows.All)
                foreach (var p in window.map.mapPawns.SpawnedPawnsInFaction(faction))
                    if (d.DefenderIds.Contains(p.thingIDNumber) && (GenHostility.IsActiveThreatToPlayer(p, canBeFogged: true) ||
                        (!p.Downed && !p.Awake() && !p.IsPrisoner && p.HostileTo(Faction.OfPlayer)))) return true;
            // Vanilla's active threat check requires a spawned pawn. Stored pawns are frozen.
            foreach (var snapshot in ChunkStore.Current.Snapshots)
                foreach (var thing in snapshot.Things)
                    if (thing is Pawn p && p.Faction == faction && d.DefenderIds.Contains(p.thingIDNumber) &&
                        !p.Dead && !p.Downed && !p.IsPrisoner && p.MentalStateDef != MentalStateDefOf.PanicFlee) return true;
            return false;
        }
        public static void CheckDefeated(Window w)
        {
            if (w.Transferring || w.Pending.Count > 0) return;
            var colonists = w.map.mapPawns.FreeColonistsSpawned;
            if (colonists.Count == 0) return;
            foreach (var d in Destinations.Current.Entries)
            {
                var settlement = d.Settlement;
                if (settlement == null || settlement.Destroyed || d.TraderId < 0 || settlement.Faction == null ||
                    !settlement.Faction.HostileTo(Faction.OfPlayer)) continue;
                var chunk = w.ResolveChunk(d.Chunk);
                if (!w.Owns(chunk.x, chunk.z)) continue;
                var near = colonists.Where(p => Windows.Distance(Windows.Chunk(w, p), d.Chunk) <= 1).ToList();
                if (near.Count == 0 || HasDefenders(d, w)) continue;
                Defeat(settlement, near);
                return; // the destination list changes
            }
        }
        // Vanilla's outcome without the map swap. A DestroyedSettlement only exists there as the map's parent and
        // leaves with the map; the ruined base stays in its chunk here, so the settlement is just removed. No
        // detection-raid countdown either: that comp raids the settlement's map, which doesn't exist.
        static void Defeat(Settlement settlement, List<Pawn> colonists)
        {
            var faction = settlement.Faction;
            IdeoUtility.Notify_PlayerRaidedSomeone(colonists);
            var text = new StringBuilder();
            text.Append("LetterFactionBaseDefeatedNoRaids".Translate(settlement.Label));
            if (!Find.WorldObjects.Settlements.Any(s => s != settlement && s.Faction == faction))
            {
                faction.defeated = true;
                text.AppendLine(); text.AppendLine();
                text.Append("LetterFactionBaseDefeated_FactionDestroyed".Translate(faction.Name));
            }
            foreach (var other in Find.FactionManager.AllFactions)
            {
                if (other.Hidden || other.IsPlayer || other == faction || !other.HostileTo(faction)) continue;
                var kind = other.PlayerRelationKind;
                Faction.OfPlayer.TryAffectGoodwillWith(other, 20, canSendMessage: false, canSendHostilityLetter: false, HistoryEventDefOf.DestroyedEnemyBase);
                text.AppendLine(); text.AppendLine();
                text.Append("RelationsWith".Translate(other.Name) + ": " + 20.ToStringWithSign());
                other.TryAppendRelationKindChangedInfo(text, kind, other.PlayerRelationKind);
            }
            Find.LetterStack.ReceiveLetter("LetterLabelFactionBaseDefeated".Translate(), text.ToString(), LetterDefOf.PositiveEvent,
                new GlobalTargetInfo(settlement.Tile), faction);
            settlement.Destroy();
            TaleRecorder.RecordTale(TaleDefOf.CaravanAssaultSuccessful, colonists.RandomElement());
            Destinations.Current.Refresh(); WorldOverlay.Invalidate();
        }
    }
    [HarmonyPatch(typeof(Map), "get_NextGenSeed")]
    static class Patch_SettlementSeed
    {
        static bool Prefix(ref int __result) { if (!Settlements.Generating) return true; __result = Settlements.NextSeed(); return false; }
    }
    // Vanilla falls back to random cells across the whole map when the rooms are full; keep loot inside the chunk and drop the rest.
    [HarmonyPatch(typeof(MapGenUtility), nameof(MapGenUtility.GenerateLoot), typeof(Map), typeof(CellRect), typeof(IList<Thing>), typeof(bool))]
    static class Patch_SettlementLoot
    {
        static bool Prefix(Map map, CellRect rect, IList<Thing> things, bool requiresRoof)
        {
            if (!Settlements.Generating) return true;
            var cells = rect.Cells.Where(c => Settlements.Chunk.Contains(c) && c.GetFirstItem(map) == null && c.Standable(map) && (!requiresRoof || c.Roofed(map)) && !c.GetRoom(map).PsychologicallyOutdoors).ToList();
            while (cells.Count > 0 && things.Count > 0)
            {
                int i = Rand.Range(0, cells.Count); var cell = cells[i]; cells.RemoveAt(i);
                int j = Rand.Range(0, things.Count); var thing = things[j]; things.RemoveAt(j);
                GenSpawn.Spawn(thing, cell, map); thing.SetForbidden(true, false);
            }
            foreach (var thing in things) if (!thing.Destroyed) thing.Destroy();
            things.Clear(); return false;
        }
    }
    // Vanilla gives a base's rooms their doors by breaking a way out to a cell that can reach the map edge. A window's map
    // edge is a world away, past chunks that may not exist yet, so a settlement's way out leads to its clearing instead.
    [HarmonyPatch(typeof(Reachability), nameof(Reachability.CanReachMapEdge))]
    static class Patch_SettlementMapEdge
    {
        static bool Prefix(Map ___map, IntVec3 c, TraverseParms traverseParms, ref bool __result)
        {
            if (!Settlements.Generating) return true;
            __result = ReachesClearing(___map, Settlements.Base, c, traverseParms);
            return false;
        }

        internal static bool ReachesClearing(Map map, CellRect settlement, IntVec3 c, TraverseParms traverseParms)
        {
            if (!settlement.Contains(c)) return true;
            var region = c.GetRegion(map);
            if (region == null) return false;
            bool found = false;
            RegionTraverser.BreadthFirstTraverse(region, (from, r) => r.Allows(traverseParms, isDestination: false),
                r => found = !r.extentsClose.FullyContainedWithin(settlement), 9999);
            return found;
        }
    }
    // Even minLandingPads=0 permits one Empire pad. Its departing shuttle is map-wide state, outside chunk snapshots.
    [HarmonyPatch(typeof(SymbolResolver_BasePart_Outdoors_Leaf_LandingPad), nameof(SymbolResolver_BasePart_Outdoors_Leaf_LandingPad.CanResolve))]
    static class Patch_SettlementLandingPad
    {
        static bool Prefix(ref bool __result) { if (!Settlements.Generating) return true; __result = false; return false; }
    }
}
