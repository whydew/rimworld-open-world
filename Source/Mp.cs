using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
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

        /// <summary>A field of a Multiplayer type, or null when that mod is not loaded (AccessTools.Field("Type:field") throws then).</summary>
        public static FieldInfo MpField(string typeColonName)
        {
            var parts = typeColonName.Split(':');
            var type = AccessTools.TypeByName(parts[0]);
            return type == null ? null : AccessTools.Field(type, parts[1]);
        }

        /// <summary>
        /// A player action is only being sent: Multiplayer turns a synced call made from the UI into a command and skips it,
        /// but Harmony postfixes on it still run, on this peer alone. Such a postfix must not change the game; it runs again
        /// when the command executes on every peer.
        /// </summary>
        public static bool Sending => Active && MP.InInterface;

        /// <summary>
        /// Open World's window work (splits, merges, recycles and loading steps) changes maps, so in multiplayer it runs
        /// at one place every peer reaches in the same order: after each step of Multiplayer's tick loop, once the world
        /// and every running map have ticked. It runs as many times as the busiest map ticked in that step, so it keeps
        /// pace at any speed. With async time any map may be paused, so this must not wait on one map's tick.
        /// </summary>
        internal static void MapsTicked()
        {
            if (Find.Maps.Count == 0) return;
            using (new MapContext(Find.Maps[0])) Windows.ManagerTick();
            Loading.MpTick();
            using (new MapContext(Find.Maps[0])) AwayEventManager.MpTick();
        }
        static readonly Dictionary<int, int> ticksThisStep = new Dictionary<int, int>();
        static int busiestThisStep;
        /// <summary>Counts each map's ticks in this step. The world tick also calls <c>MapPostTick</c>, which Multiplayer cancels; that call is ignored.</summary>
        [HarmonyPatch(typeof(Map), nameof(Map.MapPostTick))]
        static class Patch_CountMapTicks
        {
            static void Postfix(Map __instance)
            {
                if (!Active || TickingMap() != __instance) return;
                ticksThisStep.TryGetValue(__instance.uniqueID, out int n);
                ticksThisStep[__instance.uniqueID] = ++n;
                if (n > busiestThisStep) busiestThisStep = n;
            }
        }
        [HarmonyPatch]
        static class Patch_TickStep
        {
            static readonly MethodBase doTick = AccessTools.Method("Multiplayer.Client.TickPatch:DoTick");
            static bool Prepare() => doTick != null;
            static MethodBase TargetMethod() => doTick;
            static void Postfix()
            {
                int n = busiestThisStep; busiestThisStep = 0; ticksThisStep.Clear();
                if (!Active) return;
                for (int i = 0; i < n; i++) MapsTicked();
                // A job must finish even when every window it touches is paused or suspended, such as a merge into a
                // paused home. This loop's steps run on every peer whether or not anything ticks.
                if (n == 0 && Loading.Busy && Find.Maps.Count > 0) Loading.MpTick();
            }
        }

        static readonly MethodInfo preContext = AccessTools.Method("Multiplayer.Client.AsyncTimeComp:PreContext");
        static readonly MethodInfo postContext = AccessTools.Method("Multiplayer.Client.AsyncTimeComp:PostContext");
        /// <summary>The map whose context is set now, or null.</summary>
        internal static Map ContextMap { get; private set; }
        /// <summary>
        /// Runs simulation code as Multiplayer runs a map's tick: that map's clock and random state, its faction as the
        /// player faction, and it as <c>Find.CurrentMap</c>. A job that moves the camera sets <c>Find.CurrentMap</c>;
        /// that view is kept for this peer. Does nothing outside multiplayer.
        /// </summary>
        internal readonly struct MapContext : IDisposable
        {
            readonly object comp; readonly Map map, viewed, outer, outerTicking;
            public MapContext(Map map)
            {
                comp = null; this.map = map; viewed = null; outer = ContextMap; outerTicking = null;
                if (!Active || map == null || !Find.Maps.Contains(map) || preContext == null) return;
                comp = AsyncTime(map);
                if (comp == null) return;
                viewed = Find.CurrentMap; ViewedMap = viewed;
                Current.Game.currentMapIndex = (sbyte)map.Index;
                preContext.Invoke(comp, null);
                // Multiplayer counts code as simulation only while a map ticks: outside that it hands out local
                // (negative) thing IDs and treats the calls as UI input.
                outerTicking = TickingMap(); tickingMap.SetValue(null, map);
                ContextMap = map;
                // Between ticks every map holds the local player's zones, storage and haul lists, which differ per peer
                // in multifaction. A job that touches another map must use that map's owner's, as its own tick does.
                foreach (var m in Find.Maps) if (m != map) SetMapFaction(m, Owner(m));
            }
            public void Dispose()
            {
                if (comp == null) return;
                tickingMap.SetValue(null, outerTicking);
                try { postContext.Invoke(comp, null); }
                finally { ContextMap = outer; }
                if (outer == null) { foreach (var m in forgetLater) ForgetMap(m); forgetLater.Clear(); }
                if (outer != null) SetMapFaction(map, Owner(map));
                else foreach (var m in Find.Maps) if (m != map) SetMapFaction(m, Faction.OfPlayer);
                var game = Current.Game;
                var now = game.currentMapIndex >= 0 && game.currentMapIndex < game.Maps.Count ? game.Maps[game.currentMapIndex] : null;
                var keep = now != map && now != null ? now : viewed;
                game.currentMapIndex = (sbyte)(keep == null ? -1 : game.Maps.IndexOf(keep));
            }
        }
        /// <summary>
        /// The map this peer is looking at. In multiplayer, window work runs with <c>Find.CurrentMap</c> set to the
        /// map it works on, so the camera code in it asks this instead.
        /// </summary>
        internal static Map ViewedMap { get => Active && ContextMap != null ? viewedMap : Find.CurrentMap; private set => viewedMap = value; }
        static Map viewedMap;

        static readonly MethodInfo mpComp = AccessTools.Method("Multiplayer.Client.Extensions:MpComp");
        static readonly MethodInfo setMapFaction = AccessTools.Method("Multiplayer.Client.MultiplayerMapComp:SetFaction");
        /// <summary>The player faction a map ticks as: its owner. Other maps keep what they have.</summary>
        static Faction Owner(Map m) => m.ParentFaction is { IsPlayer: true } f ? f : null;
        /// <summary>Points a map's per-faction managers (zones, areas, storage, haul lists) at <paramref name="f"/>'s.</summary>
        static void SetMapFaction(Map m, Faction f)
        {
            if (f == null || mpComp == null || setMapFaction == null) return;
            setMapFaction.Invoke(mpComp.Invoke(null, new object[] { m }), new object[] { f });
        }

        static readonly FieldInfo tickingMap = Mp.MpField("Multiplayer.Client.AsyncTimeComp:tickingMap");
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
            if (!Active || setupMap == null) return;
            setupMap.Invoke(null, new object[] { map, false });
            // Multiplayer starts a new map at the latest clock, paused. A window splits off the window whose job builds
            // it, so it starts on that window's clock and speed instead.
            var comp = AsyncTime(map);
            if (comp == null || ContextMap == null) return;
            // A rival's group can split off another colony's window. The job's colony keeps the map's first managers,
            // which still need their starting areas; the window build adds them only where they're missing.
            if (Owner(map) is { } owner && owner != Faction.OfPlayer)
            {
                map.areaManager.AddStartingAreas();
                SetMapFaction(map, owner);
            }
            var tm = Find.TickManager;
            mapTicks.SetValue(comp, tm.TicksGame);
            gameStartAbsTick.SetValue(comp, tm.gameStartAbsTick);
            desiredSpeed.SetValue(comp, AsyncTime(ContextMap) is { } parent ? desiredSpeed.GetValue(parent) : tm.CurTimeSpeed);
        }

        static readonly AccessTools.FieldRef<TickManager, int> ticksGameInt = AccessTools.FieldRefAccess<TickManager, int>("ticksGameInt");
        static readonly FieldInfo mapTicks = Mp.MpField("Multiplayer.Client.AsyncTimeComp:mapTicks");
        static readonly FieldInfo gameStartAbsTick = Mp.MpField("Multiplayer.Client.AsyncTimeComp:gameStartAbsTickMap");
        static readonly PropertyInfo desiredSpeed = AccessTools.Property("Multiplayer.Client.AsyncTimeComp:DesiredTimeSpeed");
        /// <summary>A map's own clock in multiplayer: its game ticks and absolute ticks. Alone, the game's.</summary>
        internal static (int ticks, long abs) Clock(Map map)
        {
            var comp = Active ? AsyncTime(map) : null;
            if (comp == null || mapTicks == null) return (Find.TickManager.TicksGame, Find.TickManager.TicksAbs);
            int t = (int)mapTicks.GetValue(comp), start = (int)gameStartAbsTick.GetValue(comp);
            return (t, t + (long)(start == 0 ? Find.TickManager.gameStartAbsTick : start));
        }

        /// <summary>
        /// With async time, each window keeps its own clock. When <paramref name="from"/> merges into
        /// <paramref name="to"/>, it joins <paramref name="to"/>'s timeline: its clock and speed become
        /// <paramref name="to"/>'s, and <paramref name="to"/>'s clock never moves, so a base's season and timers don't
        /// either. Returns how far <paramref name="from"/> moved, in ticks and absolute ticks: positive when it skipped
        /// forward, negative when it went back. Zero on a shared clock.
        /// </summary>
        internal static (int ticks, long abs) JoinTimeline(Map from, Map to)
        {
            var fc = Active ? AsyncTime(from) : null; var tc = Active ? AsyncTime(to) : null;
            if (fc == null || tc == null || mapTicks == null) return (0, 0);
            var a = Clock(from); var b = Clock(to);
            mapTicks.SetValue(fc, mapTicks.GetValue(tc));
            gameStartAbsTick.SetValue(fc, gameStartAbsTick.GetValue(tc));
            desiredSpeed.SetValue(fc, desiredSpeed.GetValue(tc));
            if (ContextMap == from) { ticksGameInt(Find.TickManager) = b.ticks; Find.TickManager.gameStartAbsTick = (int)(b.abs - b.ticks); }
            return (b.ticks - a.ticks, b.abs - a.abs);
        }

        /// <summary>
        /// Multiplayer runs some notifications once per faction on a map, then pops back to the current player
        /// faction. Inside a window job that is the job's colony, not the other map's owner; keep that map on its owner's.
        /// </summary>
        [HarmonyPatch]
        static class Patch_PopFactionKeepsOwner
        {
            static readonly MethodBase popFaction = AccessTools.Method("Multiplayer.Client.Factions.FactionExtensions:PopFaction", new[] { typeof(Map) });
            static bool Prepare() => popFaction != null;
            static MethodBase TargetMethod() => popFaction;
            static void Postfix(Map map)
            {
                if (map != null && ContextMap != null && map != ContextMap) SetMapFaction(map, Owner(map));
            }
        }

        /// <summary>
        /// Windows close often, so a player's command can reach every peer just after its map closed. Multiplayer drops
        /// it on every peer alike; it is a warning, not an error.
        /// </summary>
        [HarmonyPatch]
        static class Patch_CommandForClosedMap
        {
            static readonly MethodBase runCommandsFor = AccessTools.Method("Multiplayer.Client.TickPatch:RunCommandsFor");
            static bool Prepare() => runCommandsFor != null;
            static MethodBase TargetMethod() => runCommandsFor;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var error = AccessTools.Method(typeof(Log), nameof(Log.Error), new[] { typeof(string) });
                foreach (var ins in code)
                    yield return ins.Calls(error) ? new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Patch_CommandForClosedMap), nameof(Dropped))).MoveLabelsFrom(ins) : ins;
            }
            static void Dropped(string message) => Log.Warning($"Open World: a command arrived after its map closed and was dropped. {message}");
        }

        /// <summary>
        /// Multiplayer updates each map's regions, power and glow after its tick. A suspended window (being built or
        /// handed over) skips that alone, as its <c>MapPreTick</c> is skipped; it may not have a drawer yet.
        /// </summary>
        [HarmonyPatch]
        static class Patch_SuspendedMapManagers
        {
            static readonly FieldInfo compMap = Mp.MpField("Multiplayer.Client.AsyncTimeComp:map");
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
            static readonly FieldInfo generatingMap = Mp.MpField("Multiplayer.Client.Factions.FactionCreator:generatingMap");
            static bool Prepare() => generatingMap != null;
            [HarmonyPriority(Priority.First)]
            static void Prefix(ref IntVec3 mapSize, MapParent parent, ref MapGeneratorDef mapGenerator)
            {
                if (!(bool)generatingMap.GetValue(null) || parent?.Tile.Layer != Find.WorldGrid.Surface) return;
                mapSize = new IntVec3(Window.RingSlots * GlobalGrid.ChunkSize, 1, Window.RingSlots * GlobalGrid.ChunkSize);
                mapGenerator = DefDatabase<MapGeneratorDef>.GetNamed("OpenWorld_Start");
            }
        }

        static readonly FieldInfo playerCursor = Mp.MpField("Multiplayer.Client.PlayerInfo:cursor");
        static readonly FieldInfo playerColor = Mp.MpField("Multiplayer.Client.PlayerInfo:color");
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

        static readonly List<Map> forgetLater = new List<Map>();
        static readonly FieldInfo mpGame = Mp.MpField("Multiplayer.Client.Multiplayer:game");
        /// <summary>
        /// Multiplayer never drops a removed map's comps, so each would keep the whole map (~230 MB) alive.
        /// Every peer removes a window on the same tick, so they stay in step.
        /// </summary>
        public static void ForgetMap(Map map)
        {
            if (!Active || mpGame?.GetValue(null) is not { } game) return;
            // A job can close the window it runs in; Multiplayer still needs the comps to leave the context.
            if (ContextMap != null) { forgetLater.Add(map); return; }
            foreach (var name in new[] { "mapComps", "asyncTimeComps" })
                if (AccessTools.Field(game.GetType(), name)?.GetValue(game) is System.Collections.IList list)
                    for (int i = list.Count - 1; i >= 0; i--)
                        if (AccessTools.Field(list[i].GetType(), "map")?.GetValue(list[i]) == map) list.RemoveAt(i);
        }

        static readonly MethodInfo asyncTimeOf = AccessTools.Method("Multiplayer.Client.Extensions:AsyncTime");
        static object AsyncTime(Map map) => asyncTimeOf?.Invoke(null, new object[] { map });
        /// <summary>The list that ticks things of <paramref name="type"/> on <paramref name="map"/>. Multiplayer gives each map its own lists.</summary>
        public static TickList MapTickList(Map map, TickerType type, TickList vanilla)
        {
            if (!Active || asyncTimeOf == null) return vanilla;
            var comp = AsyncTime(map);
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
