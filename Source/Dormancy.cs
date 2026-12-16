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
        public static bool Enabled = true;
        public static bool AnimalThrottleEnabled = true;
        public static bool PlantThrottleEnabled = true;
        public static bool GeyserLeakFixEnabled = true;

        const int ActiveRadius = 2;
        const int RefreshIntervalTicks = 15;
        const int AnimalTickModulus = 10;
        const int PlantTickLongModulus = 5;

        sealed class SlotState
        {
            public int Slots;
            public int LastRefreshTick = -999;
            public int CachedHomeCount = -1;
            public int CachedHomeTick = -999;
            public bool[] Active = Array.Empty<bool>();
            public bool[] HomeMask = Array.Empty<bool>();
        }

        static readonly Dictionary<int, SlotState> states = new Dictionary<int, SlotState>();
        static readonly Action<Building_SteamGeyser> endSpray =
            AccessTools.MethodDelegate<Action<Building_SteamGeyser>>(AccessTools.Method(typeof(Building_SteamGeyser), "EndSpray"));

        public static void ClearCache() => states.Clear();

        static void MarkRadius(bool[] grid, int slots, int sx, int sz)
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

        static void MarkCell(bool[] grid, int slots, IntVec3 c, int mapX, int mapZ)
        {
            if ((uint)c.x >= (uint)mapX || (uint)c.z >= (uint)mapZ) return;
            MarkRadius(grid, slots, c.x / GlobalGrid.ChunkSize, c.z / GlobalGrid.ChunkSize);
        }

        internal static bool IsDormantCell(Map map, IntVec3 c)
        {
            if (map == null || !Windows.TryGetInitialized(map, out var w) || w.Building) return false;
            int slots = w.Slots;
            int count = slots * slots;
            if (count <= 0) return false;

            if (!states.TryGetValue(map.uniqueID, out var state))
            {
                state = new SlotState();
                states[map.uniqueID] = state;
            }
            if (state.Slots != slots || state.Active.Length != count)
            {
                state.Slots = slots;
                state.Active = new bool[count];
                state.HomeMask = new bool[count];
                state.LastRefreshTick = -999;
                state.CachedHomeCount = -1;
            }

            int ticks = Find.TickManager.TicksGame;
            if (ticks - state.LastRefreshTick >= RefreshIntervalTicks || ticks < state.LastRefreshTick)
            {
                RefreshState(map, w, state, ticks);
            }

            int sx = c.x / GlobalGrid.ChunkSize;
            int sz = c.z / GlobalGrid.ChunkSize;
            if ((uint)sx >= (uint)slots || (uint)sz >= (uint)slots) return false;
            return !state.Active[sz * slots + sx];
        }

        static void RefreshState(Map map, Window w, SlotState state, int ticks)
        {
            state.LastRefreshTick = ticks;
            int slots = w.Slots;
            int mapX = map.Size.x, mapZ = map.Size.z;
            var active = state.Active;
            Array.Clear(active, 0, active.Length);

            var group = w.Group;
            for (int i = 0; i < group.Count; i++)
            {
                var p = group[i];
                if (!p.Spawned) continue;
                MarkCell(active, slots, p.Position, mapX, mapZ);
                var job = p.CurJob;
                if (job != null)
                {
                    if (job.targetA.IsValid) MarkCell(active, slots, job.targetA.Cell, mapX, mapZ);
                    if (job.targetB.IsValid) MarkCell(active, slots, job.targetB.Cell, mapX, mapZ);
                }
            }

            var hostiles = map.attackTargetsCache?.TargetsHostileToColony;
            if (hostiles != null)
            {
                foreach (var target in hostiles)
                {
                    if (target is Thing t && t.Spawned && t.Map == map)
                        MarkCell(active, slots, t.Position, mapX, mapZ);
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
                        int sx = cell.x / GlobalGrid.ChunkSize;
                        int sz = cell.z / GlobalGrid.ChunkSize;
                        if ((uint)sx < (uint)slots && (uint)sz < (uint)slots)
                            state.HomeMask[sz * slots + sx] = true;
                    }
                }
                for (int i = 0; i < state.HomeMask.Length; i++)
                    if (state.HomeMask[i]) MarkRadius(active, slots, i % slots, i / slots);
            }

            if (map == Find.CurrentMap && Find.CameraDriver != null)
            {
                var view = Find.CameraDriver.CurrentViewRect.ExpandedBy(10);
                int minSX = Math.Clamp(view.minX / GlobalGrid.ChunkSize, 0, slots - 1);
                int maxSX = Math.Clamp(view.maxX / GlobalGrid.ChunkSize, 0, slots - 1);
                int minSZ = Math.Clamp(view.minZ / GlobalGrid.ChunkSize, 0, slots - 1);
                int maxSZ = Math.Clamp(view.maxZ / GlobalGrid.ChunkSize, 0, slots - 1);
                for (int sz = minSZ; sz <= maxSZ; sz++)
                    for (int sx = minSX; sx <= maxSX; sx++)
                        MarkRadius(active, slots, sx, sz);
            }
        }

        [HarmonyPatch(typeof(Thing), nameof(Thing.DoTick))]
        static class Patch_DormantAnimalTick
        {
            static bool Prefix(Thing __instance)
            {
                if (!Enabled || !AnimalThrottleEnabled) return true;
                if (__instance is not Pawn p) return true;
                if (!p.Spawned || !p.RaceProps.Animal || p.Faction != null) return true;
                if ((Find.TickManager.TicksGame + p.thingIDNumber) % AnimalTickModulus == 0) return true;
                if (p.Downed || p.Dead || p.InMentalState || p.HostileTo(Faction.OfPlayer) ||
                    p.IsBurning() || p.IsFighting() || p.health.hediffSet.hediffs.Count != 0)
                    return true;
                return !IsDormantCell(p.Map, p.Position);
            }
        }

        [HarmonyPatch(typeof(Plant), nameof(Plant.TickLong))]
        static class Patch_DormantWildPlantTickLong
        {
            static bool Prefix(Plant __instance)
            {
                if (!Enabled || !PlantThrottleEnabled) return true;
                if (__instance.sown || __instance.Blighted || __instance.Faction != null || !__instance.Spawned) return true;
                if ((Find.TickManager.TicksGame / 2000 + __instance.thingIDNumber) % PlantTickLongModulus == 0) return true;
                return !IsDormantCell(__instance.Map, __instance.Position);
            }
        }

        [HarmonyPatch(typeof(Thing), nameof(Thing.DeSpawn))]
        static class Patch_GeyserEndSprayOnDeSpawn
        {
            static void Prefix(Thing __instance)
            {
                if (GeyserLeakFixEnabled && __instance is Building_SteamGeyser geyser)
                    endSpray(geyser);
            }
        }
    }
}
