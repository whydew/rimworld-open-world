using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    /// <summary>The Multiplayer mod, seen through its API. Open World runs the same without it.</summary>
    public static class Mp
    {
        /// <summary>A Multiplayer session is running: every peer simulates the same ticks, so simulation code must not read the clock, camera or selection.</summary>
        public static bool Active => MP.enabled && MP.IsInMultiplayer;

        /// <summary>
        /// A player action is only being sent: Multiplayer turns a synced call made from the UI into a command and skips it,
        /// but Harmony postfixes on it still run, on this peer alone. Such a postfix must not change the game; it runs again
        /// when the command executes on every peer.
        /// </summary>
        public static bool Sending => Active && MP.InInterface;

        /// <summary>
        /// Multiplayer ticks the world and each map as separate timelines, and peers can interleave the world with the maps
        /// differently. Map-to-map order is the same on every peer, and maps tick from the last index down to
        /// <c>Find.Maps[0]</c>. So Open World's window work, which changes maps, runs after <c>Find.Maps[0]</c>'s tick,
        /// once every map has ticked. A suspended map skips <c>MapPostTick</c>, but its Harmony postfix still runs.
        /// The world tick also calls <c>MapPostTick</c>, which Multiplayer cancels; the postfix must ignore that call.
        /// </summary>
        internal static void MapsTicked()
        {
            Windows.ManagerTick();
            Loading.MpTick();
            AwayEventManager.MpTick();
        }
        [HarmonyPatch(typeof(Map), nameof(Map.MapPostTick))]
        static class Patch_MapsTicked
        {
            static void Postfix(Map __instance)
            {
                if (Active && Find.Maps.Count > 0 && Find.Maps[0] == __instance && TickingMap() == __instance) MapsTicked();
            }
        }
        static readonly FieldInfo tickingMap = AccessTools.Field("Multiplayer.Client.AsyncTimeComp:tickingMap");
        /// <summary>The map Multiplayer is ticking now, or null between map ticks.</summary>
        static Map TickingMap() => (Map)tickingMap?.GetValue(null);

        /// <summary>
        /// Drawing is local: whether a section mesh or a frozen chunk image is still to build depends on what this peer's
        /// frames already drew. Loading steps build both inside ticks, so in multiplayer they draw randoms from their own state.
        /// </summary>
        [HarmonyPatch]
        static class Patch_LocalRandForDrawing
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(Section), nameof(Section.RegenerateAllLayers));
                yield return AccessTools.Method(typeof(Section), nameof(Section.RegenerateSingleLayer));
                yield return AccessTools.Method(typeof(Section), "RegenerateDirtyLayers");
                yield return AccessTools.Method(typeof(Section), nameof(Section.TryUpdate));
                yield return AccessTools.Method(typeof(FrozenChunks), nameof(FrozenChunks.Capture));
            }
            static void Prefix(out bool __state) { __state = Active; if (__state) Rand.PushState(); }
            static Exception Finalizer(Exception __exception, bool __state) { if (__state) Rand.PopState(); return __exception; }
        }

        static readonly MethodInfo setupMap = AccessTools.Method("Multiplayer.Client.MapSetup:SetupMap");
        /// <summary>
        /// Gives a window map Multiplayer's per-map state (its clock, tick lists and per-faction managers). Multiplayer does
        /// this inside <c>MapGenerator.GenerateMap</c>, which Open World's window maps don't use.
        /// </summary>
        internal static void SetupMap(Map map)
        {
            if (Active && setupMap != null) setupMap.Invoke(null, new object[] { map, false });
        }

        /// <summary>
        /// Multiplayer updates each map's regions, power and glow after its tick. A suspended window (being built or
        /// handed over) skips that alone, as its <c>MapPreTick</c> is skipped; it may not have a drawer yet.
        /// </summary>
        [HarmonyPatch]
        static class Patch_SuspendedMapManagers
        {
            static readonly FieldInfo compMap = AccessTools.Field("Multiplayer.Client.AsyncTimeComp:map");
            static bool Prepare() => compMap != null;
            static IEnumerable<MethodBase> TargetMethods() { yield return AccessTools.Method("Multiplayer.Client.AsyncTimeComp:UpdateManagers"); }
            static bool Prefix(object __instance) => !WindowCreation.Suspended((Map)compMap.GetValue(__instance));
        }

        /// <summary>
        /// In multifaction, a player who joins starts a colony of their own: Multiplayer generates a standard 250x250 start map.
        /// Make it an Open World start window instead, as <see cref="Patch_OpenWorldStart"/> does for the first colony.
        /// </summary>
        [HarmonyPatch(typeof(MapGenerator), nameof(MapGenerator.GenerateMap))]
        static class Patch_FactionStartWindow
        {
            static readonly FieldInfo generatingMap = AccessTools.Field("Multiplayer.Client.Factions.FactionCreator:generatingMap");
            static bool Prepare() => generatingMap != null;
            [HarmonyPriority(Priority.First)]
            static void Prefix(ref IntVec3 mapSize, MapParent parent, ref MapGeneratorDef mapGenerator)
            {
                if (!(bool)generatingMap.GetValue(null) || parent?.Tile.Layer != Find.WorldGrid.Surface) return;
                mapSize = new IntVec3(Window.RingSlots * GlobalGrid.ChunkSize, 1, Window.RingSlots * GlobalGrid.ChunkSize);
                mapGenerator = DefDatabase<MapGeneratorDef>.GetNamed("OpenWorld_Start");
            }
        }

        static readonly MethodInfo pushFaction = AccessTools.Method("Multiplayer.Client.Factions.FactionExtensions:PushFaction", new[] { typeof(Map), typeof(Faction), typeof(bool) });
        static readonly MethodInfo popFaction = AccessTools.Method("Multiplayer.Client.Factions.FactionExtensions:PopFaction", new[] { typeof(Map) });
        /// <summary>
        /// Makes <paramref name="faction"/> the player faction until <see cref="PopFaction"/>, and gives <paramref name="map"/>
        /// that faction's zones, areas and designations. Multiplayer does this for each map's own tick; Open World's window work
        /// runs in <c>Find.Maps[0]</c>'s tick, so it switches per window. Does nothing outside multiplayer or for a non-player faction.
        /// </summary>
        internal static void PushFaction(Map map, Faction faction)
        {
            if (Active && pushFaction != null) pushFaction.Invoke(null, new object[] { map, faction, false });
        }
        internal static void PopFaction(Map map)
        {
            if (Active && popFaction != null) popFaction.Invoke(null, new object[] { map });
        }

        static readonly FieldInfo playerCursor = AccessTools.Field("Multiplayer.Client.PlayerInfo:cursor");
        static readonly FieldInfo playerColor = AccessTools.Field("Multiplayer.Client.PlayerInfo:color");
        /// <summary>Other players looking at <paramref name="map"/>, or at any map when it is null, with their color and cursor cell.</summary>
        public static List<(string name, Map map, Color color, IntVec3 cursor)> Teammates(Map map = null)
        {
            var result = new List<(string, Map, Color, IntVec3)>();
            if (!Active) return result;
            foreach (var p in MP.GetPlayers())
            {
                if (p.Username == MP.PlayerName || p.CurrentMap == null || map != null && p.CurrentMap != map) continue;
                var cursor = playerCursor?.GetValue(p) is Vector3 v ? v.ToIntVec3() : IntVec3.Invalid;
                var color = playerColor?.GetValue(p) is Color c ? c : Color.white;
                result.Add((p.Username, p.CurrentMap, color, cursor.InBounds(p.CurrentMap) ? cursor : p.CurrentMap.Center));
            }
            return result;
        }

        static readonly MethodInfo asyncTimeOf = AccessTools.Method("Multiplayer.Client.Extensions:AsyncTime");
        /// <summary>The list that ticks things of <paramref name="type"/> on <paramref name="map"/>. Multiplayer gives each map its own lists.</summary>
        public static TickList MapTickList(Map map, TickerType type, TickList vanilla)
        {
            if (!Active || asyncTimeOf == null) return vanilla;
            var comp = asyncTimeOf.Invoke(null, new object[] { map });
            if (comp == null) return vanilla;
            string field = type switch { TickerType.Normal => "tickListNormal", TickerType.Rare => "tickListRare", _ => "tickListLong" };
            return (TickList)AccessTools.Field(comp.GetType(), field).GetValue(comp);
        }
    }

    /// <summary>
    /// Where a loading job may pause. Alone, a job pauses after a few milliseconds of work. In multiplayer, every
    /// peer must pause at the same place, so a job pauses after a fixed count of work units instead, and
    /// <see cref="Loading"/> runs a fixed count of units per tick.
    /// </summary>
    public static class LoadBudget
    {
        /// <summary>Work units counted in multiplayer since the running job started. <see cref="Loading"/> resets it
        /// for each job, so a peer that joined later counts the same.</summary>
        public static long Units;
        const int UnitsPerPause = 16;

        /// <summary>True when the job should pause here: <paramref name="ms"/> of work alone, or every <see cref="UnitsPerPause"/> units in multiplayer.</summary>
        public static bool Over(Stopwatch timer, double ms)
        {
            if (!Mp.Active) return timer.Elapsed.TotalMilliseconds >= ms;
            return ++Units % UnitsPerPause == 0;
        }
    }
}
