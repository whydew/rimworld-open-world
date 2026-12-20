using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace OpenWorld
{
    /// <summary>
    /// Step 2b far-slot dormancy (throttles uninvolved wild animals and wild plants >= 3 chunks
    /// from colonists, hostiles, home area, player job targets, and camera view) plus
    /// Building_SteamGeyser sustainer cleanup on DeSpawn.
    /// </summary>
    public static class Dormancy
    {
        internal const int ActiveRadius = 1;
        const int SubChunkSize = 25;
        const int RefreshIntervalTicks = 15;
        const int AnimalTickModulus = 90;
        const int PlantTickLongModulus = 20;

        sealed class SlotState
        {
            public int Stride;
            public int LastRefreshTick = -999;
            public int CachedHomeCount = -1;
            public int CachedHomeTick = -999;
            public bool[] Active = Array.Empty<bool>();
            public bool[] HomeMask = Array.Empty<bool>();
        }

        static readonly Dictionary<int, SlotState> states = new Dictionary<int, SlotState>();
        static readonly Action<Building_SteamGeyser> endSpray =
            AccessTools.MethodDelegate<Action<Building_SteamGeyser>>(AccessTools.Method(typeof(Building_SteamGeyser), "EndSpray"));

        public static void ClearCache() { states.Clear(); cachedMap = null; cachedWindow = null; cachedState = null; }
        internal static void ClearMapCache(Map map)
        {
            if (ReferenceEquals(map, cachedMap)) { cachedMap = null; cachedWindow = null; cachedState = null; }
            if (map != null) states.Remove(map.uniqueID);
        }

        internal static void MarkRadius(bool[] grid, int slots, int sx, int sz)
        {
            int minX = Math.Max(0, sx - ActiveRadius);
            int maxX = Math.Min(slots - 1, sx + ActiveRadius);
            int minZ = Math.Max(0, sz - ActiveRadius);
            int maxZ = Math.Min(slots - 1, sz + ActiveRadius);
            for (int z = minZ; z <= maxZ; z++)
            {
                int row = z * slots;
                for (int x = minX; x <= maxX; x++)
                    grid[row + x] = true;
            }
        }

        static void MarkCell(bool[] grid, int stride, IntVec3 c, int mapX, int mapZ)
        {
            if ((uint)c.x >= (uint)mapX || (uint)c.z >= (uint)mapZ) return;
            MarkRadius(grid, stride, c.x / SubChunkSize, c.z / SubChunkSize);
        }

        static Map cachedMap;
        static Window cachedWindow;
        static SlotState cachedState;

        internal static bool IsDormantCell(Map map, IntVec3 c)
            => IsDormantCell(map, c, Find.TickManager.TicksGame);

        static bool IsDormantCell(Map map, IntVec3 c, int ticks)
        {
            if (map == null) return false;
            Window w;
            SlotState state;
            if (ReferenceEquals(map, cachedMap))
            {
                w = cachedWindow;
                state = cachedState;
            }
            else
            {
                if (!Windows.TryGetInitialized(map, out w)) return false;
                if (!states.TryGetValue(map.uniqueID, out state))
                {
                    state = new SlotState();
                    states[map.uniqueID] = state;
                }
                cachedMap = map;
                cachedWindow = w;
                cachedState = state;
            }
            if (w == null || w.Building || !w.Initialized) return false;
            int stride = w.Size / SubChunkSize;
            int count = stride * stride;
            if (count <= 0) return false;
            if (state.Stride != stride || state.Active.Length != count)
            {
                state.Stride = stride;
                state.Active = new bool[count];
                state.HomeMask = new bool[count];
                state.LastRefreshTick = -999;
                state.CachedHomeCount = -1;
            }

            if (ticks - state.LastRefreshTick >= RefreshIntervalTicks || ticks < state.LastRefreshTick)
            {
                RefreshState(map, w, state, ticks, stride);
            }

            int sx = c.x / SubChunkSize;
            int sz = c.z / SubChunkSize;
            if ((uint)sx >= (uint)stride || (uint)sz >= (uint)stride) return false;
            return !state.Active[sz * stride + sx];
        }

        static void RefreshState(Map map, Window w, SlotState state, int ticks, int stride)
        {
            state.LastRefreshTick = ticks;
            int mapX = map.Size.x, mapZ = map.Size.z;
            var active = state.Active;
            Array.Clear(active, 0, active.Length);

            var group = w.Group;
            for (int i = 0; i < group.Count; i++)
            {
                var p = group[i];
                if (!p.Spawned) continue;
                MarkCell(active, stride, p.Position, mapX, mapZ);
                var job = p.CurJob;
                if (job != null)
                {
                    if (job.targetA.IsValid) MarkCell(active, stride, job.targetA.Cell, mapX, mapZ);
                    if (job.targetB.IsValid) MarkCell(active, stride, job.targetB.Cell, mapX, mapZ);
                }
            }

            var hostiles = map.attackTargetsCache?.TargetsHostileToColony;
            if (hostiles != null)
            {
                foreach (var target in hostiles)
                {
                    if (target is Thing t && t.Spawned && t.Map == map)
                        MarkCell(active, stride, t.Position, mapX, mapZ);
                }
            }

            var home = map.areaManager?.Home;
            if (home != null && home.TrueCount > 0)
            {
                if (home.TrueCount != state.CachedHomeCount || ticks - state.CachedHomeTick >= 250 || ticks < state.CachedHomeTick)
                {
                    state.CachedHomeCount = home.TrueCount;
                    state.CachedHomeTick = ticks;
                    Array.Clear(state.HomeMask, 0, state.HomeMask.Length);
                    foreach (var cell in home.ActiveCells)
                    {
                        int sx = cell.x / SubChunkSize;
                        int sz = cell.z / SubChunkSize;
                        if ((uint)sx < (uint)stride && (uint)sz < (uint)stride)
                            state.HomeMask[sz * stride + sx] = true;
                    }
                }
                for (int i = 0; i < state.HomeMask.Length; i++)
                    if (state.HomeMask[i]) MarkRadius(active, stride, i % stride, i / stride);
            }

            // In multiplayer each player's camera differs, so only pawns and home areas wake animals.
            if (!Mp.Active && map == Find.CurrentMap && Find.CameraDriver != null)
            {
                var view = Find.CameraDriver.CurrentViewRect.ExpandedBy(10);
                int minSX = Math.Clamp(view.minX / SubChunkSize, 0, stride - 1);
                int maxSX = Math.Clamp(view.maxX / SubChunkSize, 0, stride - 1);
                int minSZ = Math.Clamp(view.minZ / SubChunkSize, 0, stride - 1);
                int maxSZ = Math.Clamp(view.maxZ / SubChunkSize, 0, stride - 1);
                for (int sz = minSZ; sz <= maxSZ; sz++)
                    for (int sx = minSX; sx <= maxSX; sx++)
                        MarkRadius(active, stride, sx, sz);
            }
        }

        [HarmonyPatch(typeof(Thing), nameof(Thing.DoTick))]
        static class Patch_DormantAnimalTick
        {
            static bool Prefix(Thing __instance)
            {
                if (__instance is not Pawn p || p.Faction != null || !p.Spawned || p.def.race?.Animal != true) return true;
                int ticks = Find.TickManager.TicksGame;
                if ((ticks + p.thingIDNumber) % AnimalTickModulus == 0) return true;
                if (p.Downed || p.Dead || p.InMentalState || p.health.hediffSet.hediffs.Count != 0) return true;
                if (!IsDormantCell(p.Map, p.Position, ticks)) return true;
                return p.HostileTo(Faction.OfPlayer) || p.IsBurning() || p.IsFighting();
            }
        }

        [HarmonyPatch(typeof(Plant), nameof(Plant.TickLong))]
        static class Patch_DormantWildPlantTickLong
        {
            static bool Prefix(Plant __instance)
            {
                if (__instance.sown || __instance.Blighted || __instance.Faction != null || !__instance.Spawned) return true;
                int ticks = Find.TickManager.TicksGame;
                if ((ticks / 2000 + __instance.thingIDNumber) % PlantTickLongModulus == 0) return true;
                return !IsDormantCell(__instance.Map, __instance.Position, ticks);
            }
        }

        [HarmonyPatch(typeof(Thing), nameof(Thing.DeSpawn))]
        static class Patch_GeyserEndSprayOnDeSpawn
        {
            static void Prefix(Thing __instance)
            {
                if (__instance is Building_SteamGeyser geyser)
                    endSpray(geyser);
            }
        }
    }
}
