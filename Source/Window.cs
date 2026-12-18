using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.Sound;
using LudeonTK;

namespace OpenWorld
{
    // The slot table is the authority for global positions; no pawn lap state is needed.
    public sealed class Window : MapComponent
    {
        // A moving window's width in chunks: the "Render distance" setting, or -openWorldSize in self-tests (750 by default).
        // A full map list pass and tick work grow with the square of this.
        public const int MinRingSlots = 7, DefaultRingSlots = 11, MaxRingSlots = 19;
        public static int SettingSlots = DefaultRingSlots;
        public static bool CompactSplits;
        internal const int CompactSlots = 5;
        public static int RingSlots => LiveRingSlots() ?? SettingSlots;
        // All torus windows of a game share one size (Cylinder), so a setting changed mid-game applies to the next game.
        internal static int? LiveRingSlots() => Current.Game == null ? null
            : Find.Maps.Where(Cylinder.On).Select(m => (int?)(m.Size.x / GlobalGrid.ChunkSize)).FirstOrDefault();
        public int Slots = MaxRingSlots;
        // Keep local coordinates identical across maps, including multi-cell
        // buildings and zones. The unused outer slots stay unowned and void.
        internal int Margin;
        internal int LiveSlots => Slots - 2 * Margin;
        internal int LiveX => OriginX + Margin;
        internal int LiveZ => OriginZ + Margin;
        public bool Fixed;
        public int Size => Slots * GlobalGrid.ChunkSize;
        public int PhaseX => Fixed ? OriginX : 0;
        public int PhaseZ => Fixed ? OriginZ : 0;
        public IntVec3 Center => new IntVec3(OriginX + Slots / 2, 0, OriginZ + Slots / 2);
        public IntVec3 SlotOf(int x, int z) => new IntVec3(GlobalGrid.Mod(x - PhaseX, Slots), 0, GlobalGrid.Mod(z - PhaseZ, Slots));
        public CellRect SlotRect(int x, int z) { var slot = SlotOf(x, z); return SlotRect(slot.z * Slots + slot.x); }
        public int OriginX, OriginZ;
        public bool Initialized, Idle, Building, LazyMeshes, Transferring;
        public List<bool> Owned = new List<bool>();
        public List<int> ChunkX = new List<int>(), ChunkZ = new List<int>();
        public ChunkGenerator Generator;
        public IntVec3 StartCell;
        public double GenerationMilliseconds;
        public List<ChunkSnapshot> EdgeStashes = new List<ChunkSnapshot>();
        public List<int> EdgeSlots = new List<int>();
        public readonly HashSet<int> Pending = new HashSet<int>();
        internal readonly Queue<Section> RecycledSections = new Queue<Section>();
        public RecycleInfo LastRecycle;
        public List<Thing> EdgeWalls = new List<Thing>();
        public int Recycles, SpreadMessages;
        int lastSpreadMessage = -100000;
        public static Action<Window, RecycleInfo> AfterRecycle;
        public bool AutoMove = true;
        byte[] savedSnow;
        public sealed class RecycleInfo
        {
            public int Dx, Dz, ThingsMoved, Leftovers, Steps;
            public int GenerationSteps, GeneratedCells, MaxGenerationCells;
            public double WorstStepMs;
            public double TotalMs, UnloadMs, LoadMs, GenerateMs, EdgeRemoveMs, CaptureMs, EdgePlaceMs, RegionsMs, FogMs, CatchUpMs;
            public List<CellRect> Slots = new List<CellRect>();
            public List<Thing> Unloaded = new List<Thing>();
        }
        public static bool PlayerPawn(Thing thing) => thing is Pawn p && ((p.RaceProps.Humanlike && p.Faction == Faction.OfPlayer) || p.IsPrisonerOfColony);
        public static bool GroupCacheEnabled = true;
        List<Pawn> cachedGroup;
        int cachedGroupTick = -1, cachedGroupFrame = -1, cachedGroupSpawned = -1;
        public List<Pawn> Group
        {
            get
            {
                if (!GroupCacheEnabled)
                    return map.mapPawns.AllPawnsSpawned.Where(p => PlayerPawn(p)).ToList();
                var spawned = map.mapPawns.AllPawnsSpawned;
                int tick = Current.Game != null && Find.TickManager != null ? Find.TickManager.TicksGame : -1;
                int frame = UnityEngine.Time.frameCount;
                int count = spawned.Count;
                if (cachedGroup != null && cachedGroupTick == tick && cachedGroupFrame == frame && cachedGroupSpawned == count)
                    return cachedGroup;
                var list = new List<Pawn>(cachedGroup?.Count ?? 4);
                for (int i = 0; i < count; i++)
                {
                    var p = spawned[i];
                    if (PlayerPawn(p)) list.Add(p);
                }
                cachedGroup = list;
                cachedGroupTick = tick;
                cachedGroupFrame = frame;
                cachedGroupSpawned = count;
                return cachedGroup;
            }
        }
        public IntVec3 GlobalCell(IntVec3 cell)
        {
            int index = cell.z / 50 * Slots + cell.x / 50;
            return new IntVec3(ChunkX[index] * 50 + cell.x % 50, 0, ChunkZ[index] * 50 + cell.z % 50);
        }
        public IntVec3 LocalCell(IntVec3 global) => new IntVec3(GlobalGrid.Mod(global.x - PhaseX * 50, Size), 0, GlobalGrid.Mod(global.z - PhaseZ * 50, Size));
        public bool InRange(int x, int z) => x >= LiveX && x < LiveX + LiveSlots && z >= LiveZ && z < LiveZ + LiveSlots;
        public IntVec3 ResolveChunk(int x, int z)
        {
            int circ = Current.Game != null && Find.World != null ? GlobalGrid.Current.CircumferenceChunks : 0;
            return circ > 0 ? new IntVec3(OriginX + GlobalGrid.Mod(x - OriginX, circ), 0, z) : new IntVec3(x, 0, z);
        }
        public IntVec3 ResolveChunk(IntVec3 c) => ResolveChunk(c.x, c.z);
        public int SlotIndex(int x, int z) { var slot = SlotOf(x, z); return slot.z * Slots + slot.x; }
        public bool Owns(int x, int z) => InRange(x, z) && (Owned.Count == 0 || Owned[SlotIndex(x, z)]);
        static long nextContentVersion = 1;
        long[] slotContentVersions;
        internal static long NextContentVersion() => System.Threading.Interlocked.Increment(ref nextContentVersion);
        void EnsureSlotVersions()
        {
            int n = Slots * Slots;
            if (n > 0 && (slotContentVersions == null || slotContentVersions.Length != n)) slotContentVersions = new long[n];
        }
        internal long GetSlotVersion(int x, int z)
        {
            EnsureSlotVersions();
            int idx = SlotIndex(x, z);
            if (slotContentVersions[idx] == 0) slotContentVersions[idx] = NextContentVersion();
            return slotContentVersions[idx];
        }
        internal void SetSlotRestoredClean(int x, int z, bool cleanCatchUp)
        {
            EnsureSlotVersions();
            int idx = SlotIndex(x, z);
            slotContentVersions[idx] = cleanCatchUp && FrozenChunks.TryGetCapturedSlotVersion(x, z, out long capVer)
                ? capVer : NextContentVersion();
        }
        internal void SetSlotVersionDirty(int x, int z)
        {
            EnsureSlotVersions();
            slotContentVersions[SlotIndex(x, z)] = NextContentVersion();
        }
        internal void BumpSlotVersionAtCell(IntVec3 loc, bool adjacent)
        {
            if (!Initialized || Building || Slots <= 0) return;
            EnsureSlotVersions();
            int sx = loc.x / 50, sz = loc.z / 50;
            void Bump(int ix, int iz)
            {
                if ((uint)ix >= (uint)Slots || (uint)iz >= (uint)Slots) return;
                int idx = iz * Slots + ix;
                if ((Owned.Count == 0 || Owned[idx]) && !Pending.Contains(idx))
                    slotContentVersions[idx] = NextContentVersion();
            }
            Bump(sx, sz);
            if (adjacent)
            {
                int mx = loc.x % 50, mz = loc.z % 50;
                if (mx == 0) Bump(sx - 1, sz); else if (mx == 49) Bump(sx + 1, sz);
                if (mz == 0) Bump(sx, sz - 1); else if (mz == 49) Bump(sx, sz + 1);
            }
        }
        public void SetOwned(int x, int z, bool value)
        {
            if (Owned.Count == 0) Owned = Enumerable.Repeat(true, Slots * Slots).ToList();
            int idx = SlotIndex(x, z);
            Owned[idx] = value;
            if (!value && slotContentVersions != null) slotContentVersions[idx] = 0;
        }
        // The caller has already unloaded the slot, including clearing its cell grids.
        public void MakeForeign(int x, int z)
        {
            foreach (var step in MakeForeignSteps(x, z)) { }
        }
        IEnumerable<bool> MakeForeignSteps(int x, int z)
        {
            SetOwned(x, z, false);
            foreach (var step in ChunkSnapshot.ClearRectsToVoidSteps(map, new[] { SlotRect(x, z) })) yield return step;
        }
        // Vanilla validates terrain when it queues nextCell, then pays the movement cost over
        // several ticks. Entry only rechecks buildings: the slot may have become void meanwhile.
        [HarmonyPatch(typeof(Pawn_PathFollower), "TryEnterNextPathCell")]
        static class Patch_SlotEntry
        {
            static bool Prefix(Pawn_PathFollower __instance, Pawn ___pawn)
            {
                var map = ___pawn.Map;
                if (!Windows.IsWindow(map)) return true;
                var w = map.GetComponent<Window>(); var cell = __instance.nextCell;
                if (!w.Initialized || !cell.InBounds(map)) return true;
                int slot = cell.z / 50 * w.Slots + cell.x / 50;
                int dx = Cylinder.On(map) ? Cylinder.DeltaX(___pawn.Position.x, cell.x) : cell.x - ___pawn.Position.x;
                int dz = Cylinder.On(map) ? Cylinder.DeltaZ(___pawn.Position.z, cell.z) : cell.z - ___pawn.Position.z;
                if ((w.Owned.Count == 0 || w.Owned[slot]) && !w.Pending.Contains(slot) &&
                    cell.GetTerrain(map).defName != "OpenWorld_Void" &&
                    !Cylinder.CrossesWrapEdge(map, ___pawn.Position, new IntVec3(dx, 0, dz))) return true;
                if (SelfTest.Enabled)
                    Log.Message($"[OWTEST] blockedEntry pawn={___pawn.ThingID} map={map.uniqueID} cell={cell} chunk=({w.ChunkX[slot]},{w.ChunkZ[slot]}) pending={w.Pending.Contains(slot)}");
                __instance.ResetToCurrentPosition();
                return false;
            }
        }
        public override void MapComponentTick()
        {
            if (!Initialized || Idle || Building) return;
            if (Find.TickManager.TicksGame % 250 == 0) PathPoolTrim.Trim(map);
            DriveWalk();
        }
        public override void MapComponentOnGUI() => Minimap.OnGUI(this);
        public override void MapComponentUpdate() => MinimapImage.Update();
        public int ClimateWanted = -1;
        public void UpdateWindow()
        {
            if (Fixed || Idle || Building || Loading.ForWindow(this)) return;
            // Loaders hold the window like colonists, so a chain of loaders linked to the group is never recycled away.
            var anchors = Windows.Anchors(this);
            var cells = anchors.Select(p => GlobalCell(p.Position)).ToList();
            if (cells.Count == 0) return;
            int circumference = GlobalGrid.Current.CircumferenceChunks;
            var xs = cells.Select(c => GlobalGrid.Mod(GlobalGrid.FloorDiv(c.x, 50), circumference)).OrderBy(x => x).ToList();
            int start = xs[0], gap = -1;
            for (int i = 0; i < xs.Count; i++)
            {
                int next = i + 1 < xs.Count ? xs[i + 1] : xs[0] + circumference;
                if (next - xs[i] > gap) { gap = next - xs[i]; start = next % circumference; }
            }
            int width = circumference - gap + 1;
            int centerX = start + (width - 1) / 2;
            centerX += (int)Math.Round((Center.x - centerX) / (double)circumference) * circumference;
            int minZ = cells.Min(c => GlobalGrid.FloorDiv(c.z, 50)), maxZ = cells.Max(c => GlobalGrid.FloorDiv(c.z, 50));
            int spreadLimit = Math.Max(3, LiveSlots - 4);
            bool wide = width > spreadLimit, tall = maxZ - minZ + 1 > spreadLimit;
            if (wide || tall) WarnSpread();
            // Hysteresis: recentre only when the group is 2+ chunks off centre, so walking along a chunk border
            // doesn't recycle a whole row back and forth.
            int offX = centerX - Center.x, offZ = GlobalGrid.FloorDiv(minZ + maxZ, 2) - Center.z;
            int dx = wide || Math.Abs(offX) < 2 ? 0 : Math.Sign(offX);
            int dz = tall || Math.Abs(offZ) < 2 ? 0 : Math.Sign(offZ);
            // A compact group walking out together gives us the approach to the
            // second chunk to prepare the strip. Keep normal hysteresis for
            // stationary anchors, turns, splits and transfers between windows.
            if (dx == 0 && dz == 0 && !wide && !tall && width <= Windows.LinkDistance + 1 &&
                maxZ - minZ <= Windows.LinkDistance && (Margin > 0 || Windows.All.Count == 1))
            {
                int Outbound(bool eastWest)
                {
                    int Axis(IntVec3 c) => eastWest ? c.x : c.z;
                    int center = Axis(Center) * GlobalGrid.ChunkSize + GlobalGrid.ChunkSize / 2;
                    int offset = cells.Min(Axis) + cells.Max(Axis) - 2 * center;
                    // Leave ten cells between opposite triggers to avoid
                    // recycling back and forth when crossing a border.
                    if (Math.Abs(offset) < GlobalGrid.ChunkSize + 10) return 0;
                    int direction = Math.Sign(offset);
                    int near = int.MaxValue, far = int.MinValue;
                    for (int i = 0; i < anchors.Count; i++)
                    {
                        if (anchors[i] is not Pawn pawn || !pawn.pather.Moving) return 0;
                        var dest = pawn.pather.Destination.Cell;
                        if (!dest.InBounds(map)) return 0;
                        int at = direction * (Axis(cells[i]) - center);
                        int target = direction * (Axis(GlobalCell(dest)) - center);
                        if (target <= at) return 0;
                        near = Math.Min(near, target);
                        far = Math.Max(far, target);
                    }
                    return near + far >= 2 * GlobalGrid.ChunkSize ? direction : 0;
                }
                dx = Outbound(true);
                if (dx == 0) dz = Outbound(false);
            }
            // A fixed loader can own the adjacent chunk. At the two-chunk approach
            // distance it must be inside the wrap margin before a merge can start.
            if (LiveSlots < 9 && Windows.AutoMerge && dx == 0 && dz == 0 && !wide && !tall)
            {
                foreach (var other in Windows.All.Where(w => w.Fixed && !w.Building))
                {
                    foreach (var loader in Windows.Loaders(other))
                    {
                        var c = ResolveChunk(Windows.Chunk(other, loader));
                        if (!InRange(c.x, c.z) || Windows.Near(this, c) > 2) continue;
                        if (c.x == LiveX || c.x == LiveX + LiveSlots - 1) dx = Math.Sign(offX);
                        if (c.z == LiveZ || c.z == LiveZ + LiveSlots - 1) dz = Math.Sign(offZ);
                    }
                }
            }
            if (dx != 0) Recycle(dx, 0);
            else if (dz != 0) Recycle(0, dz);
        }
        void WarnSpread()
        {
            if (Find.TickManager.TicksGame - lastSpreadMessage < 2500) return;
            lastSpreadMessage = Find.TickManager.TicksGame; SpreadMessages++;
            Messages.Message("Too far apart: the window can't stretch further", MessageTypeDefOf.RejectInput, false);
        }
        public RecycleInfo Recycle(int dx, int dz)
        {
            if (Fixed || Idle || Building) return null;
            if (Math.Abs(dx) + Math.Abs(dz) != 1) throw new ArgumentException("Recycle needs one cardinal step");
            var leaving = new List<IntVec3>();
            for (int i = 0; i < LiveSlots; i++) leaving.Add(dx != 0
                ? new IntVec3(dx > 0 ? LiveX : LiveX + LiveSlots - 1, 0, LiveZ + i)
                : new IntVec3(LiveX + i, 0, dz > 0 ? LiveZ : LiveZ + LiveSlots - 1));
            var anchors = Windows.Anchors(this);
            if (anchors.Any(p => leaving.Any(c => SlotRect(c.x, c.z).Contains(p.Position)))) { WarnSpread(); return null; }
            int nextEast = GlobalGrid.Mod((OriginX + dx + Slots) * 50 - 1, Size);
            int nextNorth = GlobalGrid.Mod((OriginZ + dz + Slots) * 50 - 1, Size);
            if (Group.Any(p => p.Position.x == nextEast || p.Position.z == nextNorth)) { WarnSpread(); return null; }
            if (Loading.ForWindow(this)) return null;
            var info = new RecycleInfo { Dx = dx, Dz = dz };
            Loading.Enqueue("recycle", this, RecycleSteps(dx, dz, leaving, info), (steps, worst) => { info.Steps = steps; info.WorstStepMs = worst; AfterRecycle?.Invoke(this, info); });
            return info;
        }
        bool RecycleBlocked(List<IntVec3> leaving, int dx, int dz)
        {
            int east = GlobalGrid.Mod((OriginX + dx + Slots) * 50 - 1, Size), north = GlobalGrid.Mod((OriginZ + dz + Slots) * 50 - 1, Size);
            // Caravan pack animals travel with the group, so they pin chunks like colonists do.
            var caravanMembers = OpenWorldCaravan.All.SelectMany(c => c.Members).Where(p => p != null && p.Spawned && p.Map == map);
            return Windows.Anchors(this).Concat(caravanMembers).Distinct().Any(p => leaving.Any(c => SlotRect(c.x, c.z).Contains(p.Position))) ||
                Group.Concat(caravanMembers).Any(p => p.Position.x == east || p.Position.z == north);
        }
        IEnumerable<bool> RecycleSteps(int dx, int dz, List<IntVec3> leaving, RecycleInfo info)
        {
            Generator ??= new ChunkGenerator(GlobalGrid.Current);
            var genBefore = (double[])Generator.PhaseMs.Clone();
            var unloadBefore = (double[])ChunkSnapshot.UnloadPhaseMs.Clone();
            var timer = new Stopwatch();
            void FinishStep()
            {
                info.Steps++; info.TotalMs += timer.Elapsed.TotalMilliseconds;
                info.WorstStepMs = Math.Max(info.WorstStepMs, timer.Elapsed.TotalMilliseconds);
            }
            Window Receiver(IntVec3 c) => Windows.All.FirstOrDefault(w => w != this && !w.Building && w.InRange(w.ResolveChunk(c).x, c.z));
            // A frozen image is a view of the departing ground. Capture it while the
            // map can still tick, before taking any simulation snapshots. Recheck
            // anchors below, and recapture anything that changed during the pass.
            var prepared = new Dictionary<Section, bool>();
            if (Windows.All.Count == 1 && !Find.TickManager.Paused && !RecycleBlocked(leaving, dx, dz))
            {
                WindowMeshes.PreparedImages = prepared;
                try
                {
                    foreach (var old in leaving)
                    {
                        var slot = SlotRect(old.x, old.z);
                        if (!Owns(old.x, old.z) || !ChunkSnapshot.HasUnfoggedCell(map, slot)) continue;
                        timer.Restart();
                        FrozenChunks.Capture(this, old.x, old.z, slot);
                        // A later photo can share a changed section with an earlier one.
                        // Never turn its invalid entry back on.
                        foreach (var section in WindowMeshes.InSlot(map, slot)) prepared.TryAdd(section, true);
                        info.CaptureMs += timer.Elapsed.TotalMilliseconds;
                        info.UnloadMs += timer.Elapsed.TotalMilliseconds;
                        FinishStep(); yield return true;
                    }
                }
                finally { WindowMeshes.PreparedImages = null; }
            }
            for (int i = 0; i < leaving.Count; i++)
            {
                var address = leaving[i];
                // A pawn can enter a later slot while earlier slots are being emptied. Roll back instead of evicting it.
                if (RecycleBlocked(leaving, dx, dz))
                {
                    foreach (var old in leaving.Where(c => Pending.Contains(SlotIndex(c.x, c.z))).ToList())
                    {
                        var snapshot = ChunkStore.Current.Take(old.x, old.z);
                        if (snapshot != null) { snapshot.Restore(map); CatchUp.Apply(map, snapshot, Find.TickManager.TicksGame - snapshot.UnloadTick); SetOwned(old.x, old.z, true); SetSlotRestoredClean(old.x, old.z, !CatchUp.LastChangedVisuals); }
                        Pending.Remove(SlotIndex(old.x, old.z));
                        map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                        yield return true;
                    }
                    Cylinder.RefreshWrapEdge(this, EastEdge, NorthEdge); map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); WarnSpread(); yield break;
                }
                timer.Restart();
                var rect = SlotRect(address.x, address.z); info.Slots.Add(rect);
                var receiver = Receiver(address);
                if (receiver != null && Owns(address.x, address.z))
                {
                    Pending.Add(SlotIndex(address.x, address.z));
                    foreach (var step in Handover.MoveSteps(this, receiver, new List<IntVec3> { address }))
                    { FinishStep(); yield return step; timer.Restart(); }
                    continue;
                }
                // Unload consecutive owned slots together. Each batch scans the whole map's
                // listers and tick lists once. Stop at handovers and foreign slots.
                Transferring = true;
                try
                {
                    Pending.Add(SlotIndex(address.x, address.z));
                    if (Owns(address.x, address.z))
                    {
                        int first = i;
                        var snapshots = new List<ChunkSnapshot>();
                        while (true)
                        {
                            if (ChunkSnapshot.HasUnfoggedCell(map, rect) && (prepared.Count == 0 ||
                                WindowMeshes.InSlot(map, rect).Any(s => !prepared.GetValueOrDefault(s) || WindowMeshes.Dirty(s))))
                                FrozenChunks.Capture(this, address.x, address.z, rect);
                            snapshots.Add(ChunkSnapshot.Capture(map, rect));
                            info.CaptureMs += timer.Elapsed.TotalMilliseconds;
                            info.UnloadMs += timer.Elapsed.TotalMilliseconds;
                            FinishStep(); yield return true; timer.Restart();
                            if (i + 1 == leaving.Count) break;
                            address = leaving[i + 1];
                            if (!Owns(address.x, address.z) || Receiver(address) != null) break;
                            i++;
                            rect = SlotRect(address.x, address.z);
                            info.Slots.Add(rect);
                            Pending.Add(SlotIndex(address.x, address.z));
                        }
                        foreach (var step in ChunkSnapshot.UnloadManySteps(map, snapshots, clearToVoid: true))
                        {
                            info.UnloadMs += timer.Elapsed.TotalMilliseconds;
                            FinishStep(); yield return step; timer.Restart();
                        }
                        for (int j = first; j <= i; j++)
                        {
                            var old = leaving[j];
                            var snapshot = snapshots[j - first];
                            rect = SlotRect(old.x, old.z);
                            info.Leftovers += rect.Cells.SelectMany(c => c.GetThingList(map)).Distinct().Count(t => rect.Contains(t.Position));
                            ChunkStore.Current.Put(old.x, old.z, snapshot);
                            info.Unloaded.AddRange(snapshot.Things);
                            info.ThingsMoved += snapshot.Things.Count + (snapshot.PackedPlants?.Length ?? 0) + (snapshot.PackedRocks?.Length ?? 0);
                            SetOwned(old.x, old.z, false);
                        }
                        info.UnloadMs += timer.Elapsed.TotalMilliseconds;
                    }
                    else
                    {
                        FinishStep(); yield return true; timer.Restart();
                        foreach (var step in MakeForeignSteps(address.x, address.z))
                        { FinishStep(); yield return step; timer.Restart(); }
                    }
                    double regStart = timer.Elapsed.TotalMilliseconds;
                    map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                    info.RegionsMs += timer.Elapsed.TotalMilliseconds - regStart;
                }
                finally { Transferring = false; }
                FinishStep(); yield return true;
            }
            // The next edge can acquire a pawn after the last leaving step. Restore the old strip if so.
            if (RecycleBlocked(leaving, dx, dz))
            {
                foreach (var old in leaving)
                {
                    var snapshot = ChunkStore.Current.Take(old.x, old.z);
                    if (snapshot != null) { snapshot.Restore(map); CatchUp.Apply(map, snapshot, Find.TickManager.TicksGame - snapshot.UnloadTick); SetOwned(old.x, old.z, true); SetSlotRestoredClean(old.x, old.z, !CatchUp.LastChangedVisuals); }
                    Pending.Remove(SlotIndex(old.x, old.z));
                    map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); yield return true;
                }
                Cylinder.RefreshWrapEdge(this, EastEdge, NorthEdge);
                WarnSpread(); yield break;
            }
            // Move the invisible wrap boundary onto the void leaving strip; the pending strip stays void until FillSlot.
            int oldEast = EastEdge, oldNorth = NorthEdge;
            OriginX += dx; OriginZ += dz;
            // The physical strip rotates by Slots, while the incoming live
            // strip can occupy different, previously empty slots.
            for (int i = 0; i < Slots; i++)
            {
                int x = OriginX + (dx == 0 ? i : dx > 0 ? Slots - 1 : 0);
                int z = OriginZ + (dz == 0 ? i : dz > 0 ? Slots - 1 : 0);
                int slot = SlotIndex(x, z);
                ChunkX[slot] = x; ChunkZ[slot] = z;
            }
            if (Margin > 0)
            {
                for (int i = 0; i < leaving.Count; i++)
                {
                    var old = leaving[i];
                    Pending.Remove(SlotIndex(old.x, old.z));
                    int x = old.x + dx * LiveSlots, z = old.z + dz * LiveSlots;
                    Pending.Add(SlotIndex(x, z));
                    info.Slots[i] = SlotRect(x, z);
                }
            }
            timer.Restart();
            Cylinder.RefreshWrapEdge(this, oldEast, oldNorth);
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            info.RegionsMs += timer.Elapsed.TotalMilliseconds;
            FinishStep(); yield return true;
            timer.Restart(); Windows.FollowTile(this); FinishStep(); yield return true;
            var completed = new HashSet<Section>();
            for (int i = 0; i < leaving.Count; i++)
            {
                timer.Restart();
                int nx = leaving[i].x + dx * LiveSlots, nz = leaving[i].z + dz * LiveSlots;
                foreach (var step in Windows.FillSlot(this, new IntVec3(nx, 0, nz), info))
                {
                    FinishStep(); yield return step; timer.Restart();
                }
                WindowMeshes.WarmSlot(map, info.Slots[i], i + 1 < leaving.Count ? info.Slots[i + 1] : CellRect.Empty, completed);
                FinishStep(); yield return true;
            }
            timer.Restart();
            // Prioritize the last few sections over unrelated offscreen work on a cold map.
            RecycledSections.Clear();
            foreach (var section in completed)
                if (WindowMeshes.Dirty(section)) RecycledSections.Enqueue(section);
            Recycles++; LastRecycle = info;
            Log.Message($"[OWTEST] perf recycle={Recycles} dx={dx} dz={dz} totalMs={info.TotalMs:F1} unloadMs={info.UnloadMs:F1} loadMs={info.LoadMs:F1} generateMs={info.GenerateMs:F1} thingsMoved={info.ThingsMoved} phases: edgeRemove={info.EdgeRemoveMs:F0} capture={info.CaptureMs:F0} edgePlace={info.EdgePlaceMs:F0} regions={info.RegionsMs:F0} fog={info.FogMs:F0} catchUp={info.CatchUpMs:F0}; generate: sample={Generator.PhaseMs[0] - genBefore[0]:F0} grids={Generator.PhaseMs[1] - genBefore[1]:F0} rock={Generator.PhaseMs[2] - genBefore[2]:F0} plants={Generator.PhaseMs[3] - genBefore[3]:F0} total={Generator.PhaseMs[4] - genBefore[4]:F0}; unload: meta={ChunkSnapshot.UnloadPhaseMs[0] - unloadBefore[0]:F0} jobs={ChunkSnapshot.UnloadPhaseMs[1] - unloadBefore[1]:F0} despawn={ChunkSnapshot.UnloadPhaseMs[2] - unloadBefore[2]:F0} clear={ChunkSnapshot.UnloadPhaseMs[3] - unloadBefore[3]:F0} steps={info.Steps} worstStepMs={info.WorstStepMs:F1}");
            FinishStep(); yield return true;
        }
        public string DumpOwnership() => $"origin=({OriginX},{OriginZ}) snapshots={ChunkStore.Current.Snapshots.Count} recycles={Recycles} " +
            string.Join(" ", Enumerable.Range(0, ChunkX.Count).Select(i => $"slot({i % Slots},{i / Slots})=({ChunkX[i]},{ChunkZ[i]}){(Owned.Count == 0 || Owned[i] ? "owned" : "foreign")}"));
        struct WalkOrder
        {
            public IntVec3 Target;
            public bool RequireDrafted;
        }
        [ThreadStatic] internal static bool IssuingWalkJob;
        readonly Dictionary<Pawn, WalkOrder> walkTargets = new Dictionary<Pawn, WalkOrder>();
        readonly Dictionary<Pawn, (int best, int stalls)> walkProgress = new Dictionary<Pawn, (int, int)>();
        public void WalkGroup(int dx, int dz, int chunks, IEnumerable<Pawn> walkers = null)
        {
            foreach (var p in (walkers ?? Group).Where(p => p.IsColonistPlayerControlled))
            {
                walkProgress.Remove(p);
                walkTargets[p] = new WalkOrder
                {
                    Target = GlobalCell(p.Position) + new IntVec3(dx * chunks * 50, 0, dz * chunks * 50),
                    RequireDrafted = false
                };
            }
        }
        public bool WalkToGlobal(IEnumerable<Pawn> pawns, IntVec3 globalTarget)
        {
            var list = pawns.Where(p => p != null && p.Spawned && p.Map == map && p.Drafted && p.CanTakeOrder).ToList();
            if (list.Count == 0) return false;
            int ordered = 0;
            bool fleck = false;
            foreach (var p in list)
            {
                walkProgress.Remove(p);
                var order = new WalkOrder { Target = globalTarget, RequireDrafted = true };
                walkTargets[p] = order;
                if (StepWalk(p, order, immediate: true, showFleck: !fleck, out bool issued))
                {
                    if (issued) { ordered++; fleck = true; }
                }
                else
                {
                    walkTargets.Remove(p);
                    walkProgress.Remove(p);
                    if (issued) { ordered++; fleck = true; }
                }
            }
            if (ordered > 1) SoundDefOf.ColonistOrdered.PlayOneShotOnCamera();
            return ordered > 0;
        }
        public void CancelWalk(Pawn pawn)
        {
            if (pawn == null) return;
            walkTargets.Remove(pawn);
            walkProgress.Remove(pawn);
        }
        internal bool TryTakeWalkOrder(Pawn pawn, out IntVec3 target, out bool requireDrafted)
        {
            if (pawn != null && walkTargets.TryGetValue(pawn, out var order))
            {
                walkTargets.Remove(pawn);
                walkProgress.Remove(pawn);
                target = order.Target;
                requireDrafted = order.RequireDrafted;
                return true;
            }
            target = IntVec3.Invalid;
            requireDrafted = false;
            return false;
        }
        internal void SetWalkOrder(Pawn pawn, IntVec3 target, bool requireDrafted)
        {
            if (pawn == null) return;
            walkProgress.Remove(pawn);
            walkTargets[pawn] = new WalkOrder { Target = target, RequireDrafted = requireDrafted };
        }
        void DriveWalk()
        {
            foreach (var pair in walkTargets.ToList())
            {
                if (!StepWalk(pair.Key, pair.Value, immediate: false, showFleck: false, out _))
                {
                    walkTargets.Remove(pair.Key);
                    walkProgress.Remove(pair.Key);
                }
            }
        }
        bool StepWalk(Pawn pawn, WalkOrder order, bool immediate, bool showFleck, out bool issued)
        {
            issued = false;
            if (!pawn.Spawned || pawn.Map != map || pawn.Dead || pawn.Downed) return false;
            if (order.RequireDrafted && !pawn.Drafted) return false;

            var at = GlobalCell(pawn.Position);
            var target = order.Target;
            int tcx = GlobalGrid.FloorDiv(target.x, 50), tcz = GlobalGrid.FloorDiv(target.z, 50);

            // Once a player-ordered discovered destination enters this window, hand off to an exact vanilla Goto.
            if (order.RequireDrafted && Owns(tcx, tcz) && !Pending.Contains(SlotIndex(tcx, tcz)))
            {
                var localTarget = LocalCell(target);
                var near = CellFinder.StandableCellNear(localTarget, map, 2.9f);
                if (near.IsValid)
                {
                    var finalDest = RCellFinder.BestOrderedGotoDestNear(near, pawn);
                    if (finalDest.IsValid && pawn.CanReach(finalDest, PathEndMode.OnCell, Danger.Deadly) &&
                        (!ModsConfig.BiotechActive || !pawn.IsColonyMech || MechanitorUtility.InMechanitorCommandRange(pawn, finalDest)))
                    {
                        issued = IssueWalkGoto(pawn, finalDest, requireDrafted: true, showFleck);
                        return false;
                    }
                }
            }

            int distance = Math.Abs(at.x - target.x) + Math.Abs(at.z - target.z);
            if (distance <= 3) return false;
            if (!immediate && pawn.pather.Moving) return true;

            // The target can sit inside rock or water; stop once several orders in a row bring no progress.
            if (!walkProgress.TryGetValue(pawn, out var progress) || distance < progress.best) progress = (distance, 0);
            else progress.stalls++;
            walkProgress[pawn] = progress;
            if (progress.stalls > 6) { Log.Message($"[OpenWorld] walk: {pawn.LabelShort} stopped {distance} cells from its target (no progress)"); return false; }

            // Real terrain has mountains and water: aim for the farthest reachable cell ahead, sidestepping if needed.
            int dx = target.x - at.x, dz = target.z - at.z;
            float len = Mathf.Sqrt((float)dx * dx + (float)dz * dz);
            float ux = dx / len, uz = dz / len;
            float px = -uz, pz = ux;
            IntVec3 dest = IntVec3.Invalid;
            foreach (int step in new[] { 35, 25, 15, 8, 3 })
            {
                int clampedStep = Math.Min(step, Mathf.CeilToInt(len));
                foreach (int side in new[] { 0, 10, -10, 20, -20, 30, -30 })
                {
                    var g = at + new IntVec3(
                        Mathf.RoundToInt(ux * clampedStep + px * side), 0,
                        Mathf.RoundToInt(uz * clampedStep + pz * side));
                    int gcx = GlobalGrid.FloorDiv(g.x, 50), gcz = GlobalGrid.FloorDiv(g.z, 50);
                    if (!Owns(gcx, gcz) || Pending.Contains(SlotIndex(gcx, gcz))) continue;
                    var c = LocalCell(g);
                    if (c.Standable(map) && pawn.CanReach(c, PathEndMode.OnCell, Danger.Deadly) &&
                        (!ModsConfig.BiotechActive || !pawn.IsColonyMech || MechanitorUtility.InMechanitorCommandRange(pawn, c)))
                    {
                        dest = c;
                        break;
                    }
                }
                if (dest.IsValid) break;
            }
            if (!dest.IsValid)
            {
                if (Loading.ForWindow(this) || Transferring) return true;
                Log.Warning($"[OpenWorld] walk: {pawn.LabelShort} has no reachable cell ahead of {at}; stopping");
                return false;
            }
            issued = IssueWalkGoto(pawn, dest, order.RequireDrafted, showFleck);
            return true;
        }
        bool IssueWalkGoto(Pawn pawn, IntVec3 dest, bool requireDrafted, bool showFleck)
        {
            if (!requireDrafted && pawn.drafter != null) pawn.drafter.Drafted = true;
            IssuingWalkJob = true;
            bool ok;
            try { ok = pawn.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, dest), JobTag.Misc); }
            finally { IssuingWalkJob = false; }
            if (ok && showFleck) FleckMaker.Static(dest, map, FleckDefOf.FeedbackGoto);
            return ok;
        }
        public bool Walking => walkTargets.Count > 0;

        public int EastEdge => Fixed ? -1 : GlobalGrid.Mod((OriginX + Slots) * GlobalGrid.ChunkSize - 1, Size);
        public int NorthEdge => Fixed ? -1 : GlobalGrid.Mod((OriginZ + Slots) * GlobalGrid.ChunkSize - 1, Size);
        public Window(Map map) : base(map) { Windows.Register(this); }

        public void Generate()
        {
            var timer = Stopwatch.StartNew();
            var grid = GlobalGrid.Current;
            if (Windows.SplitCenter.HasValue) { Windows.Generate(this, Windows.SplitCenter.Value); return; }
            Slots = map.Size.x / GlobalGrid.ChunkSize; // the start map is sized by Patch_OpenWorldStart
            var center = grid.CellOfTile(map.Tile);
            int cx = (int)center.x / GlobalGrid.ChunkSize, cz = (int)center.y / GlobalGrid.ChunkSize;
            Destinations.Current.Landing(new IntVec3(cx, 0, cz), map.Tile.tileId);
            OriginX = cx - Slots / 2; OriginZ = cz - Slots / 2;
            ChunkX = Enumerable.Repeat(0, Slots * Slots).ToList(); ChunkZ = Enumerable.Repeat(0, Slots * Slots).ToList();
            Generator = new ChunkGenerator(grid);
            for (int z = OriginZ; z < OriginZ + Slots; z++)
                for (int x = OriginX; x < OriginX + Slots; x++)
                    foreach (var step in Landmarks.EnsureSteps(new IntVec3(x, 0, z))) { }
            for (int z = OriginZ; z < OriginZ + Slots; z++)
                for (int x = OriginX; x < OriginX + Slots; x++)
                {
                    var slot = SlotOf(x, z); int index = slot.z * Slots + slot.x;
                    ChunkX[index] = x; ChunkZ[index] = z;
                    var snapshot = ChunkStore.Current.Take(x, z);
                    if (snapshot == null) Generator.Generate(map, x, z, SlotRect(x, z));
                    else { snapshot.Rebase(SlotRect(x, z)); snapshot.Restore(map); }
                    foreach (var step in Settlements.Steps(map, x, z, SlotRect(x, z))) { }
                }
            StartCell = LocalCell(new IntVec3((int)center.x, 0, (int)center.y));
            var centerRect = SlotRect(cx, cz).ContractedBy(12);
            var candidates = centerRect.Cells.Where(c => c.Standable(map) && !c.Roofed(map) && c.GetTerrain(map).affordances.Contains(TerrainAffordanceDefOf.Heavy)).OrderBy(c => c.DistanceToSquared(StartCell)).ToList();
            // A cavern start has no open sky: land in the nearest open cave cell rather than a cleared box sealed in rock.
            foreach (int margin in new[] { 0, GlobalGrid.ChunkSize })
                if (candidates.Count == 0)
                    candidates = SlotRect(cx, cz).ExpandedBy(margin).ClipInsideMap(map).Cells
                        .Where(c => c.Standable(map) && c.GetTerrain(map).affordances.Contains(TerrainAffordanceDefOf.Heavy)).OrderBy(c => c.DistanceToSquared(StartCell)).Take(1).ToList();
            if (candidates.Count > 0) StartCell = candidates[0];
            else
            {
                // Even a coastal/mountain start must have space for the scenario's arrivals.
                StartCell = SlotRect(cx, cz).CenterCell;
                foreach (var cell in CellRect.CenteredOn(StartCell, 8))
                {
                    foreach (var thing in cell.GetThingList(map).ToList()) thing.Destroy(DestroyMode.Vanish);
                    map.terrainGrid.SetTerrain(cell, TerrainDefOf.Soil);
                    map.roofGrid.SetRoof(cell, null);
                }
            }
            Windows.FollowTile(this);
            MapGenerator.PlayerStartSpot = StartCell;
            Initialized = true;
            // Enable before vanilla start/fog steps rebuild regions and reveal the arrival area.
            if (!Fixed) Cylinder.Enable(map);
            GenerationMilliseconds = timer.Elapsed.TotalMilliseconds;
            Log.Message($"[OWTEST] perf generation chunks={Slots * Slots} meanMs={Generator.TotalMilliseconds / (Slots * Slots):F2} maxMs={Generator.MaxMilliseconds:F2} totalMs={GenerationMilliseconds:F0} thingsPerChunk={Generator.GeneratedThings / (float)(Slots * Slots):F1}");
        }

        CellRect SlotRect(int slot) => new CellRect(slot % Slots * 50, slot / Slots * 50, 50, 50);
        IEnumerable<IntVec3> EdgeCells(int slot) => EdgeCells(slot, EastEdge, NorthEdge);
        IEnumerable<IntVec3> EdgeCells(int slot, int east, int north)
        {
            var rect = SlotRect(slot);
            if (east >= rect.minX && east <= rect.maxX)
                for (int z = rect.minZ; z <= rect.maxZ; z++) yield return new IntVec3(east, 0, z);
            if (north >= rect.minZ && north <= rect.maxZ)
                for (int x = rect.minX; x <= rect.maxX; x++) if (x != east) yield return new IntVec3(x, 0, north);
        }
        public List<int> LiftEdge(IEnumerable<int> slots)
        {
            if (Fixed) return new List<int>();
            var lifted = new HashSet<int>(slots);
            bool changed;
            do
            {
                changed = false;
                for (int n = 0; n < EdgeSlots.Count; n++)
                {
                    int slot = EdgeSlots[n];
                    if (!lifted.Contains(slot) && EdgeStashes[n].Things.Any(t => lifted.Any(i => t.OccupiedRect().Overlaps(SlotRect(i)))))
                        changed |= lifted.Add(slot);
                    if (lifted.Contains(slot))
                        foreach (var t in EdgeStashes[n].Things)
                            foreach (int other in EdgeSlots)
                                if (EdgeCells(other).Any(c => t.OccupiedRect().Contains(c))) changed |= lifted.Add(other);
                }
            } while (changed);
            var walls = EdgeWalls.Where(t => lifted.Contains(t.Position.z / 50 * Slots + t.Position.x / 50)).ToList();
            if (walls.Count > 0)
                using (new SnapshotScope())
                    BatchRemoval.Run(map, walls, () => { foreach (var wall in walls) if (wall.Spawned) wall.DeSpawn(); });
            EdgeWalls.RemoveAll(walls.Contains);
            for (int n = EdgeSlots.Count - 1; n >= 0; n--)
                if (lifted.Contains(EdgeSlots[n])) { EdgeStashes[n].AdoptFog(map); EdgeStashes[n].Restore(map); EdgeStashes.RemoveAt(n); EdgeSlots.RemoveAt(n); }
            return lifted.ToList();
        }
        internal List<int> LiftEdgeForRestore(ChunkSnapshot snapshot)
        {
            if (Fixed) return new List<int>();
            var slots = snapshot.Things.Where(t => t.def.Size != IntVec2.One)
                .SelectMany(t => t.OccupiedRect().Cells)
                .Where(c => c.InBounds(map) && (c.x == EastEdge || c.z == NorthEdge))
                .Select(c => c.z / 50 * Slots + c.x / 50)
                .Distinct().Where(EdgeSlots.Contains).ToList();
            return slots.Count == 0 ? slots : LiftEdge(slots);
        }
        public void SealEdge(IEnumerable<int> slots) { }
        public IEnumerable<string> SealEdgeSteps(IEnumerable<int> slots) { yield break; }
        public void RemoveWrapEdge() => LiftEdge(EdgeSlots.ToList());
        public void PlaceWrapEdge() { }
        public override void FinalizeInit()
        {
            if (Initialized)
            {
                if (EdgeWalls.Count > 0 || EdgeStashes.Count > 0) RemoveWrapEdge();
                if (!Fixed) Cylinder.Enable(map);
                if (savedSnow != null)
                {
                    DataSerializeUtility.LoadInt(savedSnow, map.Area, (i, bits) =>
                    {
                        var c = map.cellIndices.IndexToCell(i); float depth = BitConverter.Int32BitsToSingle(bits);
                        if (map.snowGrid.GetDepth(c) != depth) map.snowGrid.SetDepth(c, depth);
                    });
                    savedSnow = null;
                }
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            }
        }
        public override void ExposeData()
        {
            Scribe_Values.Look(ref Slots, "slots", 15); // Older saves omitted the original maximum.
            Scribe_Values.Look(ref Margin, "inactiveMargin");
            Scribe_Values.Look(ref Fixed, "fixedWindow");
            Scribe_Values.Look(ref Initialized, "openWorldWindow");
            Scribe_Values.Look(ref Idle, "idleShell");
            if (Scribe.mode == LoadSaveMode.PostLoadInit && Idle) Pending.UnionWith(Enumerable.Range(0, Slots * Slots));
            Scribe_Values.Look(ref AutoMove, "autoMove", true);
            if (Initialized)
            {
                if (Scribe.mode == LoadSaveMode.Saving) savedSnow = DataSerializeUtility.SerializeInt(map.Area, i => BitConverter.SingleToInt32Bits(map.snowGrid.GetDepth(map.cellIndices.IndexToCell(i))));
                DataExposeUtility.LookByteArray(ref savedSnow, "exactSnow");
            }
            Scribe_Values.Look(ref Recycles, "recycles");
            Scribe_Collections.Look(ref EdgeStashes, "edgeStashes", LookMode.Deep);
            Scribe_Collections.Look(ref EdgeSlots, "edgeSlots", LookMode.Value);
            Scribe_Collections.Look(ref EdgeWalls, "edgeWalls", LookMode.Reference);
            Scribe_Values.Look(ref OriginX, "originX"); Scribe_Values.Look(ref OriginZ, "originZ");
            Scribe_Values.Look(ref StartCell, "startCell");
            Scribe_Collections.Look(ref Owned, "owned", LookMode.Value);
            Owned ??= new List<bool>();
            Scribe_Collections.Look(ref ChunkX, "chunkX", LookMode.Value);
            Scribe_Collections.Look(ref ChunkZ, "chunkZ", LookMode.Value);
        }
    }

    public class OpenWorldMod : Mod
    {
        readonly OpenWorldSettings settings;
        public OpenWorldMod(ModContentPack content) : base(content)
        {
            settings = GetSettings<OpenWorldSettings>();
            // Self-tests never write settings, so -openWorldSize can stand in for the slider.
            if (SelfTest.Enabled) Window.SettingSlots = Math.Clamp(SelfTest.Size / GlobalGrid.ChunkSize, Window.MinRingSlots, Window.MaxRingSlots);
            if (SelfTest.Enabled) Window.CompactSplits = GenCommandLine.CommandLineArgPassed("openWorldCompactSplits");
            var harmony = new Harmony("matt.openworld");
            SelfTest.InitLog(harmony);
            harmony.PatchAll(typeof(OpenWorldMod).Assembly);
            PerspectiveShiftCompat.Install(harmony);
            SelfTest.PatchesReady = true;
            Log.Message($"[OpenWorld] GC server={System.Runtime.GCSettings.IsServerGC} concurrent={AppContext.GetData("System.GC.Concurrent") ?? "default"} latency={System.Runtime.GCSettings.LatencyMode}");
        }
        internal static readonly (string Label, int Slots, string Tip)[] Presets =
        {
            ("Light", Window.MinRingSlots, "The smallest windows: least memory and CPU time, for big mod lists or older computers."),
            ("Balanced", Window.DefaultRingSlots, "The default."),
            ("Large", 15, "750 x 750 cells, the size the mod's performance was measured at. Sees farther and costs more memory and CPU time."),
        };
        public override string SettingsCategory() => "Open World";
        public override void WriteSettings() { if (!SelfTest.Enabled) base.WriteSettings(); }
        public override void DoSettingsWindowContents(UnityEngine.Rect inRect)
        {
            var listing = new Listing_Standard(); listing.Begin(inRect);
            int width = Window.SettingSlots * GlobalGrid.ChunkSize;
            listing.Label($"Render distance: {width} x {width} cells ({Window.SettingSlots} chunks across)");
            Window.SettingSlots = UnityEngine.Mathf.RoundToInt(listing.Slider(Window.SettingSlots, Window.MinRingSlots, Window.MaxRingSlots));
            var row = listing.GetRect(30); float buttonWidth = (row.width - 8 * (Presets.Length - 1)) / Presets.Length;
            for (int i = 0; i < Presets.Length; i++)
            {
                var (label, slots, tip) = Presets[i];
                var button = new UnityEngine.Rect(row.x + i * (buttonWidth + 8), row.y, buttonWidth, row.height);
                TooltipHandler.TipRegion(button, tip);
                if (Widgets.ButtonText(button, $"{label} ({slots}x{slots})")) Window.SettingSlots = slots;
                if (Window.SettingSlots == slots) Widgets.DrawHighlightSelected(button);
            }
            listing.Label("Sets the area loaded and simulated in each window. Only new colonies use it: a running or loaded colony keeps the size it started with. Larger areas cost more memory and CPU time.");
            if (Window.LiveRingSlots() is int live && live != Window.SettingSlots)
            {
                int liveWidth = live * GlobalGrid.ChunkSize;
                GUI.color = ColorLibrary.Gold;
                listing.Label($"This colony stays at {liveWidth} x {liveWidth} cells ({live} chunks across). Start a new colony to use the new size.");
                GUI.color = Color.white;
            }
            listing.CheckboxLabeled("Compact travel windows", ref Window.CompactSplits,
                "New small groups that split off simulate only the central 5 or 6 chunks across. Existing windows keep their loaded area.");
            listing.Gap();
            listing.CheckboxLabeled("Enable fast travel", ref FastTravel.Enabled, "Opt-in: allow instant fast travel between discovered destinations on the world map.");
            listing.Gap();
            listing.CheckboxLabeled("Raids on outposts while away", ref AwayEvents.Enabled);
            listing.Label($"Raid chance per day: {AwayEvents.ChancePerDay:P0}");
            AwayEvents.ChancePerDay = listing.Slider(AwayEvents.ChancePerDay, 0, .25f);
            listing.Label($"Building hit chance: {AwayEvents.BuildingHitChance:P0}");
            AwayEvents.BuildingHitChance = listing.Slider(AwayEvents.BuildingHitChance, 0, 1);
            listing.Label($"Damage multiplier: {AwayEvents.DamageMultiplier:F2}x");
            AwayEvents.DamageMultiplier = listing.Slider(AwayEvents.DamageMultiplier, 0, 2);
            listing.Label($"Item steal chance: {AwayEvents.ItemStealChance:P0}");
            AwayEvents.ItemStealChance = listing.Slider(AwayEvents.ItemStealChance, 0, 1);
            listing.Gap();
            if (listing.ButtonText("Minimap settings...")) Find.WindowStack.Add(new Dialog_MinimapSettings());
            listing.End();
        }
    }
    public sealed class OpenWorldSettings : ModSettings
    {
        public override void ExposeData()
        {
            Scribe_Values.Look(ref Window.SettingSlots, "windowSlots", Window.DefaultRingSlots);
            Scribe_Values.Look(ref Window.CompactSplits, "compactSplits");
            Window.SettingSlots = Math.Clamp(Window.SettingSlots, Window.MinRingSlots, Window.MaxRingSlots);
            Scribe_Values.Look(ref FastTravel.Enabled, "fastTravel", false);
            Scribe_Values.Look(ref AwayEvents.Enabled, "awayRaids", true);
            Scribe_Values.Look(ref AwayEvents.ChancePerDay, "raidChancePerDay", .04f);
            Scribe_Values.Look(ref AwayEvents.BuildingHitChance, "buildingHitChance", .5f);
            Scribe_Values.Look(ref AwayEvents.DamageMultiplier, "damageMultiplier", 1f);
            Scribe_Values.Look(ref AwayEvents.ItemStealChance, "itemStealChance", .5f);
            MinimapSettings.ExposeData();
        }
    }
    public static class OpenWorldDebugActions
    {
        [DebugAction("Open World", "Walk group N chunks", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        public static List<DebugActionNode> Walk()
        {
            var nodes = new List<DebugActionNode>();
            foreach (var d in new[] { ("N", 0, 1), ("E", 1, 0), ("S", 0, -1), ("W", -1, 0) })
                foreach (int n in new[] { 1, 2, 5, 10 })
                    nodes.Add(new DebugActionNode($"{d.Item1} {n} chunks", DebugActionType.Action, () => Find.CurrentMap.GetComponent<Window>().WalkGroup(d.Item2, d.Item3, n)));
            return nodes;
        }
        [DebugAction("Open World", "Force recycle", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        public static List<DebugActionNode> Recycle()
        {
            var nodes = new List<DebugActionNode>();
            foreach (var d in new[] { ("N", 0, 1), ("E", 1, 0), ("S", 0, -1), ("W", -1, 0) })
                nodes.Add(new DebugActionNode(d.Item1, DebugActionType.Action, () => Find.CurrentMap.GetComponent<Window>().Recycle(d.Item2, d.Item3)));
            return nodes;
        }
        [DebugAction("Open World", "Dump chunk ownership + snapshots", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        public static void Dump() => Log.Message("[OpenWorld] " + Find.CurrentMap.GetComponent<Window>().DumpOwnership());
    }

    public sealed class GenStep_OpenWorld : GenStep
    {
        public override int SeedPart => 174934211;
        public override void Generate(Map map, GenStepParams parms) => map.GetComponent<Window>().Generate();
    }

    [HarmonyPatch(typeof(Game), nameof(Game.InitNewGame))]
    public static class Patch_OpenWorldStart
    {
        public static void Prefix()
        {
            // M0 tests deliberately create/recycle their own synthetic terrain and seam fixtures.
            if (SelfTest.Enabled && SelfTest.Mode == "seam") return;
            // The open world is the planet surface. A scenario that starts elsewhere (Odyssey's gravship starts at an
            // orbital relay) keeps its own map; a gravship landing on the surface enters the open world.
            if (Find.GameInitData.startingTile.Layer != Find.WorldGrid.Surface) return;
            Find.GameInitData.mapSize = Window.RingSlots * GlobalGrid.ChunkSize;
            Find.GameInitData.mapGeneratorDef = DefDatabase<MapGeneratorDef>.GetNamed("OpenWorld_Start");
        }
    }

    // GenerateMap appends tile-mutator, biome and parent steps even for a custom generator.
    // Keep both execution passes restricted to our explicit pipeline.
    [HarmonyPatch(typeof(MapGenerator), nameof(MapGenerator.GenerateContentsIntoMap))]
    public static class Patch_OpenWorldGenSteps
    {
        public static void Prefix(ref IEnumerable<GenStepWithParams> genStepDefs, Map map)
        {
            if (map.generatorDef?.defName == "OpenWorld_Start" || map.generatorDef?.defName == "OpenWorld_Window")
                genStepDefs = map.generatorDef.genSteps.Select(d => new GenStepWithParams(d, default(GenStepParams)));
        }
    }

    // Vanilla scales anima trees with map area; a standard start map gets one. The start window is several maps' worth.
    [HarmonyPatch(typeof(GenStep_AnimaTrees), nameof(GenStep_AnimaTrees.DesiredTreeCountForMap))]
    public static class Patch_OneAnimaTree
    {
        public static void Postfix(Map map, ref int __result) { if (map.generatorDef?.defName == "OpenWorld_Start") __result = 1; }
    }

    // The exostrider layout spreads filth under its own pieces. Loading a map spawns buildings over what was loaded and wipes
    // that filth, so a loaded start window would differ from the saved one. Wipe it now, as the first load would.
    [HarmonyPatch(typeof(GenStep_ScatterLayout), "ScatterAt")]
    public static class Patch_LayoutFilth
    {
        public static void Postfix(IntVec3 loc, Map map)
        {
            if (map.generatorDef?.defName != "OpenWorld_Start") return;
            WipeBuriedFilth(map, CellRect.CenteredOn(loc, 12).ClipInsideMap(map));
        }
        /// <summary>Destroys filth that a building on the same cell would wipe when the cell is next spawned or loaded.</summary>
        public static void WipeBuriedFilth(Map map, IEnumerable<IntVec3> cells)
        {
            foreach (var c in cells)
            {
                var things = c.GetThingList(map);
                foreach (var filth in things.OfType<Filth>().ToList())
                    if (things.Any(b => b is Building && GenSpawn.SpawningWipes(b.def, filth.def))) filth.Destroy();
            }
        }
    }

    // Anomaly forgets the monolith while it is unspawned, as it is while its chunk is stored, and a restored chunk spawns it
    // as respawning, which doesn't register it again.
    [HarmonyPatch(typeof(Building_VoidMonolith), nameof(Building_VoidMonolith.SpawnSetup))]
    public static class Patch_RelinkMonolith
    {
        public static void Postfix(Building_VoidMonolith __instance, bool respawningAfterLoad)
        {
            if (respawningAfterLoad && __instance.Spawned && Find.Anomaly != null && Find.Anomaly.monolith == null) Find.Anomaly.monolith = __instance;
        }
    }

    [HarmonyPatch(typeof(MapGenerator), nameof(MapGenerator.MapGeneratorPostInit))]
    public static class Patch_OpenWorldPostGenSteps
    {
        public static void Prefix(ref IEnumerable<GenStepWithParams> genStepDefs, Map map) => Patch_OpenWorldGenSteps.Prefix(ref genStepDefs, map);
    }
}
