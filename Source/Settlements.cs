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
        public static CellRect Chunk;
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
            using (Rand.Block(localSeed))
            {
                int width = Rand.RangeInclusive(34, 38), height = Rand.RangeInclusive(34, 38);
                var rect = new CellRect(chunk.CenterCell.x - width / 2, chunk.CenterCell.z - height / 2, width, height);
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
                int oldSeed = seed, oldSequence = sequence; var oldChunk = Chunk;
                var element = stack.Pop();
                try
                {
                    using var scope = new SnapshotScope();
                    BaseGen.globalSettings = settings; BaseGen.symbolStack = stack; MapGenerator.SetVar("UsedRects", used);
                    working() = true; symbolPath() = element.symbolPath; Generating = true; Chunk = chunk; seed = localSeed; sequence = localSequence;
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
                    working() = oldWorking; symbolPath() = oldPath; Generating = oldGenerating; Chunk = oldChunk; seed = oldSeed; sequence = oldSequence;
                }
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                double ms = timer.Elapsed.TotalMilliseconds; total += ms; worst = Math.Max(worst, ms); count++;
                if (ms > 100) Log.Message($"[OWTEST] perf settlementSymbol symbol={element.symbol} ms={ms:F1}");
                yield return true;
            }
            if (!stack.Empty) { Log.Error("[OpenWorld] Settlement symbol limit exceeded"); stack.Clear(); }
            var finish = Stopwatch.StartNew(); Perf.PerfProbe.Hitch("settlement");
            settings.landingPadsGenerated = settings.basePart_landingPadsResolved; settings.Clear();
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); map.powerNetManager.UpdatePowerNetsAndConnections_First();
            Defend(map, new IntVec3(x, 0, z));
            destination.TraderId = map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.Faction == faction &&
                p.RaceProps.Humanlike && !p.Downed && chunk.Contains(p.Position))?.thingIDNumber ?? -1;
            double finishMs = finish.Elapsed.TotalMilliseconds; total += finishMs; worst = Math.Max(worst, finishMs); count++;
            Log.Message($"[OWTEST] perf settlement ms={total:F1} chunk=({x},{z}) faction={faction.Name} steps={count} worstStepMs={worst:F1}");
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
        // Vanilla's SettlementDefeatUtility.CheckDefeated runs on the settlement's own map and re-parents that map to a
        // DestroyedSettlement. Here the base is one chunk of a window map, so the same check and outcome run per chunk:
        // a hostile base that was built (it got a trader) is defeated when free colonists are within a chunk of it and
        // none of its faction's humanlikes there is a threat. Fogged ones count, as on vanilla's base map, and so do
        // sleeping ones, because a chunk stays loaded while colonists merely pass by at night.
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
                if (near.Count == 0 || w.map.mapPawns.SpawnedPawnsInFaction(settlement.Faction).Any(p => p.RaceProps.Humanlike &&
                    Windows.Distance(Windows.Chunk(w, p), d.Chunk) <= 1 &&
                    (GenHostility.IsActiveThreatToPlayer(p, canBeFogged: true) || (!p.Downed && !p.Awake() && !p.IsPrisoner && p.HostileTo(Faction.OfPlayer))))) continue;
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
    [HarmonyPatch(typeof(SymbolResolver_EnsureCanReachMapEdge), nameof(SymbolResolver_EnsureCanReachMapEdge.Resolve))]
    static class Patch_SettlementMapEdge { static bool Prefix() => !Settlements.Generating; }
    // Even minLandingPads=0 permits one Empire pad. Its departing shuttle is map-wide state, outside chunk snapshots.
    [HarmonyPatch(typeof(SymbolResolver_BasePart_Outdoors_Leaf_LandingPad), nameof(SymbolResolver_BasePart_Outdoors_Leaf_LandingPad.CanResolve))]
    static class Patch_SettlementLandingPad
    {
        static bool Prefix(ref bool __result) { if (!Settlements.Generating) return true; __result = false; return false; }
    }
}
