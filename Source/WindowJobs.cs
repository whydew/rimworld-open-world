using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace OpenWorld
{
    public sealed partial class Windows
    {
        public static Window LastBuilt;
        public static bool LastArrivalBuilt;
        static bool Live(Window w) => w != null && Find.Maps.Contains(w.map) && !w.Idle;
        static bool Safe(Window w, IntVec3 c) => !Travellers(w).Any(p => w.SlotRect(c.x, c.z).Contains(p.Position));
        static bool Start(Window w) => w.map.generatorDef?.defName == "OpenWorld_Start";
        static void Queue(string op, Window owner, IEnumerable<bool> steps)
            => Loading.Enqueue(op, owner, steps);
        static IEnumerable<bool> Create(IntVec3 center, Action<Window> created, int slots = 0, bool fixedWindow = false, Faction faction = null)
        {
            // A job runs as its window's faction, so by default a split or relocation's new window joins that colony.
            if (slots == 0) slots = Window.RingSlots;
            var parent = (MapParent)WorldObjectMaker.MakeWorldObject(DefDatabase<WorldObjectDef>.GetNamed("OpenWorld_Window"));
            parent.Tile = FreeTile(GlobalGrid.Current.TileAtChunk(center.x, center.z)); parent.SetFaction(faction ?? Faction.OfPlayer); Find.WorldObjects.Add(parent);
            foreach (var step in WindowCreation.Steps(parent, center, slots, fixedWindow, w => { LastBuilt = w; created(w); })) yield return step;
        }
        // Recycle and window construction share the same restore/generate/settlement/finalize sequence.
        // Self-test hook: a stored chunk was just restored and caught up, before anything ticks or its edge is sealed.
        public static Action<Window, IntVec3> Restored;
        public static IEnumerable<bool> FillSlot(Window w, IntVec3 c, Window.RecycleInfo info = null)
        {
            double worst = 0, total = 0; int count = 0; string worstPhase = "none";
            using var steps = FillSlotSteps(w, c, info).GetEnumerator();
            while (true)
            {
                if (!Live(w)) yield break;
                var timer = Stopwatch.StartNew(); bool more = steps.MoveNext();
                double ms = timer.Elapsed.TotalMilliseconds; total += ms;
                string phase = more ? steps.Current : "finish";
                if (ms > worst) { worst = ms; worstPhase = phase; }
                if (ms > 75) Perf.TestLog.Trace($"[OWTEST] perf fillPhase chunk={c} phase={phase} ms={ms:F1}");
                if (!more) break;
                count++; yield return true;
            }
            // Report every fill, including restored home chunks and outer-ring generation.
            Perf.TestLog.Trace($"[OWTEST] perf fill chunk={c} steps={count} ms={total:F1} worstStepMs={worst:F1} worstPhase={worstPhase}");
        }
        static IEnumerable<string> FillSlotSteps(Window w, IntVec3 c, Window.RecycleInfo info)
        {
            if (!Live(w) || !w.InRange(c.x, c.z)) yield break;
            w.Generator ??= new ChunkGenerator(GlobalGrid.Current);
            int slot = w.SlotIndex(c.x, c.z); var rect = w.SlotRect(c.x, c.z);
            bool foreign = All.Any(other => other != w && other.Owns(other.ResolveChunk(c).x, c.z));
            if (foreign)
            {
                w.Pending.Remove(slot);
                w.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); yield return "foreignRegions"; yield break;
            }
            var timer = Stopwatch.StartNew();
            foreach (var step in Landmarks.EnsureSteps(c)) yield return "landmark:" + step;
            var snapshot = ChunkStore.Current.Take(c.x, c.z);
            bool settlement = snapshot == null && !GlobalGrid.Current.IsPolar(c.z) && Settlements.Clearing(c.x, c.z, rect).HasValue;
            bool transferring = w.Transferring;
            // Terrain and things become real over several frames. Suspend simulation and map updates
            // until ownership and regions are complete; pending also blocks pawn entry.
            w.Transferring = true; w.Pending.Add(slot);
            try
            {
                if (snapshot != null)
                {
                    snapshot.Rebase(rect);
                    if (info != null) info.LoadMs += timer.Elapsed.TotalMilliseconds;
                    yield return "rebase";
                    using (var restore = snapshot.RestoreSteps(w.map).GetEnumerator())
                        while (true)
                        {
                            timer.Restart(); bool more = restore.MoveNext();
                            if (info != null) info.LoadMs += timer.Elapsed.TotalMilliseconds;
                            if (!more) break;
                            yield return "restore:" + restore.Current;
                        }
                    if (SelfTest.Enabled) SelfTest.Check(w.Transferring && w.Pending.Contains(slot) && !w.Owns(c.x, c.z),
                        "loading: staged restore stayed suspended, pending and unowned");
                    timer.Restart(); Settlements.Defend(w.map, c);
                    if (info != null) { info.LoadMs += timer.Elapsed.TotalMilliseconds; info.ThingsMoved += snapshot.Things.Count + (snapshot.PackedPlants?.Length ?? 0) + (snapshot.PackedRocks?.Length ?? 0); }
                    yield return "defend";
                    timer.Restart(); w.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                    if (info != null) info.RegionsMs += timer.Elapsed.TotalMilliseconds;
                    yield return "restoreRegions";
                    timer.Restart(); CatchUp.Apply(w.map, snapshot, snapshot.Elapsed);
                    if (info != null) info.CatchUpMs += timer.Elapsed.TotalMilliseconds;
                    yield return "catchup";
                    // Exact round-trip checks run while the slot is fully restored.
                    Restored?.Invoke(w, c);
                    yield return "restoredHook";
                }
                else
                {
                    timer.Restart(); w.map.fogGrid.Refog(rect);
                    foreach (int cells in w.Generator.GenerateSteps(w.map, c.x, c.z, rect))
                    {
                        if (info != null)
                        {
                            info.GenerateMs += timer.Elapsed.TotalMilliseconds;
                            if (cells > 0) info.GenerationSteps++;
                            info.GeneratedCells += cells;
                            info.MaxGenerationCells = Math.Max(info.MaxGenerationCells, cells);
                        }
                        yield return "generate";
                        timer.Restart();
                    }
                }
                w.SetOwned(c.x, c.z, true);
                if (snapshot != null) w.SetSlotRestoredClean(c.x, c.z, !CatchUp.LastChangedVisuals);
                else w.SetSlotVersionDirty(c.x, c.z);
                if (!settlement) w.Pending.Remove(slot);
                timer.Restart(); w.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                if (info != null) info.RegionsMs += timer.Elapsed.TotalMilliseconds;
                yield return "regions";
                // BaseGen spawns defenders before its last symbol. Don't let them
                // request paths while Cylinder still blocks this pending slot.
                if (settlement)
                {
                    using var generation = Settlements.Steps(w.map, c.x, c.z, rect).GetEnumerator();
                    while (Live(w))
                    {
                        timer.Restart(); if (!generation.MoveNext()) break;
                        if (info != null) info.GenerateMs += timer.Elapsed.TotalMilliseconds;
                        yield return "settlement";
                    }
                    if (!Live(w)) yield break;
                    w.Pending.Remove(slot);
                }
            }
            finally { w.Transferring = transferring; }
            foreach (var step in RevealSlot(w, c, info)) yield return "fog";
        }
        static IEnumerable<bool> RevealSlot(Window w, IntVec3 c, Window.RecycleInfo info)
        {
            using (var reveal = Handover.RevealSteps(w, new[] { c }).GetEnumerator())
                while (true)
                {
                    var timer = Stopwatch.StartNew(); bool more = reveal.MoveNext();
                    if (info != null) info.FogMs += timer.Elapsed.TotalMilliseconds;
                    if (!more) break;
                    yield return reveal.Current;
                }
        }
        static IEnumerable<bool> Build(Window w, IntVec3 center)
            => FillSlotsBatchSteps(w, Addresses(w).OrderBy(c => Distance(c, center)).ToList());

        static IEnumerable<bool> FillSlotsBatchSteps(Window w, List<IntVec3> chunks)
        {
            if (!Live(w) || chunks.Count == 0) yield break;
            w.Generator ??= new ChunkGenerator(GlobalGrid.Current);
            var toFill = new List<IntVec3>();
            foreach (var c in chunks)
            {
                if (!w.InRange(c.x, c.z) || w.Owns(c.x, c.z)) continue;
                int slot = w.SlotIndex(c.x, c.z);
                if (All.Any(other => other != w && other.Owns(other.ResolveChunk(c).x, c.z))) { w.Pending.Remove(slot); continue; }
                toFill.Add(c);
            }
            if (toFill.Count == 0) yield break;

            var revealed = new List<IntVec3>();
            var settlements = new List<(IntVec3 c, int slot, CellRect rect)>();
            bool oldTransfer = w.Transferring;
            w.Transferring = true;
            var timer = Stopwatch.StartNew();
            try
            {
                foreach (var c in toFill)
                {
                    if (!Live(w) || !w.InRange(c.x, c.z)) yield break;
                    int slot = w.SlotIndex(c.x, c.z);
                    if (All.Any(other => other != w && other.Owns(other.ResolveChunk(c).x, c.z))) { w.Pending.Remove(slot); continue; }
                    var rect = w.SlotRect(c.x, c.z);
                    foreach (var _ in Landmarks.EnsureSteps(c))
                        if (LoadBudget.Over(timer, 6)) { yield return true; timer.Restart(); }
                    var snapshot = ChunkStore.Current.Take(c.x, c.z);
                    bool settlement = snapshot == null && !GlobalGrid.Current.IsPolar(c.z) && Settlements.Clearing(c.x, c.z, rect).HasValue;
                    w.Pending.Add(slot);
                    if (snapshot != null)
                    {
                        snapshot.Rebase(rect);
                        using (var restore = snapshot.RestoreSteps(w.map).GetEnumerator())
                            while (restore.MoveNext())
                                if (LoadBudget.Over(timer, 6)) { yield return true; timer.Restart(); }
                        Settlements.Defend(w.map, c);
                        CatchUp.Apply(w.map, snapshot, snapshot.Elapsed);
                        Restored?.Invoke(w, c);
                    }
                    else
                    {
                        w.map.fogGrid.Refog(rect);
                        foreach (int _ in w.Generator.GenerateSteps(w.map, c.x, c.z, rect))
                            if (LoadBudget.Over(timer, 6)) { yield return true; timer.Restart(); }
                    }
                    w.SetOwned(c.x, c.z, true);
                    if (snapshot != null) w.SetSlotRestoredClean(c.x, c.z, !CatchUp.LastChangedVisuals);
                    else w.SetSlotVersionDirty(c.x, c.z);
                    if (settlement) settlements.Add((c, slot, rect));
                    else { w.Pending.Remove(slot); revealed.Add(c); }
                    if (LoadBudget.Over(timer, 6)) { yield return true; timer.Restart(); }
                }
                if (!Live(w)) yield break;
                w.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                yield return true;

                foreach (var (c, slot, rect) in settlements)
                {
                    using (var gen = Settlements.Steps(w.map, c.x, c.z, rect).GetEnumerator())
                        while (Live(w) && gen.MoveNext())
                            if (LoadBudget.Over(timer, 6)) { yield return true; timer.Restart(); }
                    if (!Live(w)) yield break;
                    w.Pending.Remove(slot);
                    revealed.Add(c);
                }
            }
            finally
            {
                w.Transferring = oldTransfer;
            }
            if (!Live(w)) yield break;
            if (revealed.Count > 0)
                foreach (var step in Handover.RevealSteps(w, revealed)) yield return step;
        }
        public static void Split(Window from, List<Pawn> group) => Split(from, group.Cast<Thing>().ToList());
        static void Split(Window from, List<Thing> anchors, bool shrink = false)
        {
            if (Loading.Busy || !Live(from) || anchors.Count == 0 || (!shrink && anchors.Count == Anchors(from).Count) ||
                anchors.OfType<Pawn>().Any(p => p.carryTracker?.CarriedThing is Pawn)) return;
            Queue("split", from, SplitSteps(from, anchors, shrink));
        }
        // The pawn the camera is on (followed, or selected and drafted), plus the other selected pawns moving with it to another window.
        // Despawning deselects them, so capture before the swap.
        static List<Pawn> CameraSubjects(Window from, ICollection<Pawn> moving)
        {
            if (Mp.ViewedMap != from.map || !(Find.Selector.SelectedObjects.OfType<Pawn>().FirstOrDefault() is Pawn lead) ||
                !moving.Contains(lead) || !(FollowCam.Enabled || lead.Drafted)) return null;
            return Find.Selector.SelectedObjects.OfType<Pawn>().Where(moving.Contains).ToList();
        }
        static void FollowInto(Window to, List<Pawn> subjects)
        {
            subjects = subjects?.Where(p => p.Spawned && p.Map == to.map).ToList();
            if (subjects == null || subjects.Count == 0) return;
            CameraJumper.TryJump(subjects[0], CameraJumper.MovementMode.Cut);
            Find.Selector.ClearSelection();
            foreach (var p in subjects) Find.Selector.Select(p, playSound: false);
        }
        static bool SplitValid(Window from, Window to, List<Thing> anchors, bool shrink)
        {
            if (!Live(from) || !Live(to) || (shrink && !LoaderOnly(from)) || anchors.Any(a => !a.Spawned || a.Map != from.map) ||
                anchors.OfType<Pawn>().Any(p => p.carryTracker?.CarriedThing is Pawn)) return false;
            var clusters = Clusters(from);
            if ((!shrink && clusters.Count < 2) || !clusters.Any(c => (c.Count == anchors.Count && c.All(anchors.Contains) || to.Fixed && c.All(a => !(a is Pawn)) && anchors.All(c.Contains)))) return false;
            var chunks = anchors.Select(a => Chunk(from, a)).Distinct().ToList();
            return chunks.All(c => to.InRange(c.x, c.z)) &&
                !from.Group.Except(anchors.OfType<Pawn>()).Any(p => chunks.Contains(Chunk(from, p)));
        }
        static IEnumerable<bool> SplitSteps(Window from, List<Thing> anchors, bool shrink)
        {
            if (!Live(from) || anchors.Any(a => !a.Spawned || a.Map != from.map)) yield break;
            var center = Center(anchors.Select(a => Chunk(from, a))); Window to = null;
            bool fixedWindow = anchors.All(a => !(a is Pawn));
            int slots = Window.RingSlots;
            if (fixedWindow)
            {
                var bounds = anchors.Select(a => Chunk(from, a)).ToList();
                int minX = bounds.Min(c => c.x), minZ = bounds.Min(c => c.z);
                int width = bounds.Max(c => c.x) - minX + 1, height = bounds.Max(c => c.z) - minZ + 1;
                slots = Math.Clamp(Math.Max(width, height) + 2, 3, Window.RingSlots);
                center = new IntVec3(minX - 1 - Math.Max(0, (slots - width - 2) / 2) + slots / 2, 0,
                    minZ - 1 - Math.Max(0, (slots - height - 2) / 2) + slots / 2);
                // Retain far anchors in the old window when a chain exceeds the largest fixed map.
                anchors = anchors.Where(a => { var c = Chunk(from, a); return c.x >= center.x - slots / 2 && c.x < center.x - slots / 2 + slots && c.z >= center.z - slots / 2 && c.z < center.z - slots / 2 + slots; }).ToList();
            }
            var splitWall = Stopwatch.StartNew();
            // Rival colonies (Multiplayer's multifaction) can share a window while they meet; a group that walks off
            // gets a window of its own colony.
            var faction = anchors.Select(a => a is Pawn p ? p.Faction ?? p.HostFaction : a.Faction).Where(f => f is { IsPlayer: true })
                .GroupBy(f => f).OrderByDescending(g => g.Count()).ThenBy(g => g.Key.loadID).FirstOrDefault()?.Key;
            foreach (var step in Create(center, w => to = w, slots, fixedWindow, faction)) yield return step;
            if (!SplitValid(from, to, anchors, shrink))
            { foreach (var step in CloseSteps(to)) yield return step; yield break; }

            var current = Find.CurrentMap;
            var anchorPawns = anchors.OfType<Pawn>().ToList();
            var transferPawns = new HashSet<Pawn>(anchorPawns);
            foreach (var p in anchorPawns)
            {
                var owc = OpenWorldCaravan.ForPawn(p);
                if (owc != null)
                    foreach (var m in owc.Members)
                        if (m != null && m.Spawned && m.Map == from.map) transferPawns.Add(m);
            }
            var anchorChunks = anchors.Select(a => Chunk(from, a)).Distinct().ToList();
            if (!fixedWindow)
            {
                foreach (var t in Travellers(from))
                {
                    if (transferPawns.Contains(t)) continue;
                    if (t.roping?.RopedByPawn is Pawn roper && transferPawns.Contains(roper))
                    { transferPawns.Add(t); continue; }
                    var tc = Chunk(from, t);
                    if (anchorChunks.Any(a => Distance(tc, a) <= LinkRange(from.LiveSlots)))
                    {
                        var remain = Anchors(from).Except(anchors).Select(a => Chunk(from, a)).ToList();
                        if (remain.Count == 0 || anchorChunks.Min(a => Distance(tc, a)) <= remain.Min(a => Distance(tc, a)))
                            transferPawns.Add(t);
                    }
                }
            }
            // Decide after gathering companions. A distant pack animal can
            // require the full window even when the leaders are together.
            if (Window.CompactSplits && !fixedWindow && anchors.All(a => a is Pawn) &&
                transferPawns.All(p => Distance(center, Chunk(from, p)) <= 1))
            {
                to.Margin = (slots - Window.CompactSlots) / 2;
                to.Pending.RemoveWhere(i => !to.InRange(to.ChunkX[i], to.ChunkZ[i]));
                Log.Message($"[OpenWorld] compact split map={to.map.uniqueID} liveSlots={to.LiveSlots} slots={slots}");
            }
            var pawns = transferPawns.Select(p => (pawn: p, cell: p.Position, drafted: p.Drafted, area: p.playerSettings?.AreaRestrictionInPawnCurrentMap)).ToList();
            // A window doesn't tick while it's built; its group arrives on the clock it left.
            Mp.JoinTimeline(to.map, from.map);
            var ropes = transferPawns.Where(p => p.roping?.RopedByPawn is Pawn r && transferPawns.Contains(r))
                .Select(p => (roper: p.roping.RopedByPawn, ropee: p)).ToList();
            var moveChunks = new List<IntVec3>(anchorChunks);
            foreach (var p in transferPawns)
            {
                var c = Chunk(from, p);
                if (!moveChunks.Contains(c) && from.Owns(c.x, c.z) && to.InRange(c.x, c.z) &&
                    !from.Group.Except(transferPawns).Any(other => Chunk(from, other) == c))
                    moveChunks.Add(c);
            }
            if (!fixedWindow)
            {
                var remainChunks = Anchors(from).Except(anchors).Select(a => Chunk(from, a)).ToList();
                if (remainChunks.Count > 0)
                    foreach (var c in Addresses(from))
                        if (from.Owns(c.x, c.z) && to.InRange(c.x, c.z) && !moveChunks.Contains(c) && Safe(from, c))
                        {
                            int nearTo = anchorChunks.Min(a => Distance(c, a));
                            int nearFrom = remainChunks.Min(a => Distance(c, a));
                            if (nearTo + Hysteresis <= nearFrom) moveChunks.Add(c);
                        }
            }
            List<Pawn> followed = null;
            foreach (var step in Handover.MoveBatchSteps(from, to, moveChunks,
                beforeSwap: () => { followed = CameraSubjects(from, transferPawns); foreach (var p in pawns) Despawn(p.pawn); },
                afterSwap: () => { Spawn(pawns, to, from); foreach (var (roper, ropee) in ropes) if (roper.Spawned && ropee.Spawned) roper.roping?.RopePawn(ropee); })) yield return step;

            foreach (var c in Addresses(to))
                if (!to.Owns(c.x, c.z) && All.Any(o => o != to && o.Owns(o.ResolveChunk(c).x, c.z)))
                    to.Pending.Remove(to.SlotIndex(c.x, c.z));

            var nearChunks = Addresses(to).Where(c => !to.Owns(c.x, c.z) && to.Pending.Contains(to.SlotIndex(c.x, c.z)) &&
                anchorChunks.Any(a => Distance(c, a) <= 1)).OrderBy(c => Distance(c, center)).ToList();
            foreach (var step in FillSlotsBatchSteps(to, nearChunks)) yield return step;

            WindowCreation.Publish(to); Current.Game.CurrentMap = current; FollowInto(to, followed);
            if (!shrink) PerformanceUi.ExtraWindow();
            Perf.TestLog.Trace($"[OWTEST] perf splitPublish wallMs={splitWall.Elapsed.TotalMilliseconds:F1}");
            yield return true;

            var farChunks = Addresses(to).Where(c => !to.Owns(c.x, c.z) && to.Pending.Contains(to.SlotIndex(c.x, c.z)))
                .OrderBy(c => Distance(c, center)).ToList();
            foreach (var step in FillSlotsBatchSteps(to, farChunks)) yield return step;
            foreach (var step in RebalanceSteps(to)) yield return step;
        }
        public static void Rebalance()
        {
            if (Loading.Busy || All.Count < 2) return;
            var moves = RebalanceMoves();
            if (moves.Count > 0) Queue("handover", null, RebalanceSteps(null, moves));
        }
        static bool ShouldRebalance(Window owner, Window target, IntVec3 c)
        {
            int dTarget = Near(target, c), dOwner = Near(owner, c);
            return dTarget + Hysteresis <= dOwner || (!owner.Fixed && dTarget == 1 && dOwner >= 2);
        }
        static List<(Window from, Window to, IntVec3 chunk)> RebalanceMoves()
        {
            var windows = All.Where(w => !w.Building).ToList();
            var moves = new List<(Window from, Window to, IntVec3 chunk)>();
            foreach (var owner in windows)
                foreach (var c in Addresses(owner).Where(c => owner.Owns(c.x, c.z)))
                {
                    var target = windows.Where(w => w != owner && w.InRange(w.ResolveChunk(c).x, c.z)).OrderBy(w => Near(w, c)).FirstOrDefault();
                    if (target != null && Safe(owner, c) && ShouldRebalance(owner, target, c)) moves.Add((owner, target, c));
                }
            return moves;
        }
        static IEnumerable<bool> RebalanceSteps(Window preferred, List<(Window from, Window to, IntVec3 chunk)> planned = null)
        {
            var moves = planned ?? RebalanceMoves();
            foreach (var group in moves.GroupBy(m => (m.from, m.to))
                .OrderBy(g => preferred == null ? g.Min(m => Near(m.to, m.chunk)) : g.Min(m => Distance(m.chunk, preferred.Center))))
            {
                var chunks = group.Where(m => Live(m.from) && Live(m.to) && m.from.Owns(m.chunk.x, m.chunk.z) &&
                    m.to.InRange(m.to.ResolveChunk(m.chunk).x, m.chunk.z) &&
                    !m.to.Owns(m.to.ResolveChunk(m.chunk).x, m.chunk.z) && Safe(m.from, m.chunk) && ShouldRebalance(m.from, m.to, m.chunk))
                    .Select(m => m.chunk).ToList();
                if (chunks.Count > 0)
                    foreach (var step in Handover.MoveBatchSteps(group.Key.from, group.Key.to, chunks)) yield return step;
            }
        }
        static IEnumerable<bool> ShiftWindowSteps(Window w, int newOriginX, int newOriginZ)
        {
            if (!Live(w) || (w.OriginX == newOriginX && w.OriginZ == newOriginZ)) yield break;
            int oldEast = w.EastEdge, oldNorth = w.NorthEdge;
            bool oldTransfer = w.Transferring;
            w.Transferring = true;
            try
            {
                var leavingOwned = new List<(IntVec3 c, ChunkSnapshot snap)>();
                var timer = Stopwatch.StartNew();
                foreach (var c in Addresses(w))
                {
                    if (c.x >= newOriginX + w.Margin && c.x < newOriginX + w.Slots - w.Margin &&
                        c.z >= newOriginZ + w.Margin && c.z < newOriginZ + w.Slots - w.Margin) continue;
                    if (!w.Owns(c.x, c.z)) continue;
                    var rect = w.SlotRect(c.x, c.z);
                    if (ChunkSnapshot.HasUnfoggedCell(w.map, rect)) FrozenChunks.Capture(w, c.x, c.z, rect);
                    leavingOwned.Add((c, ChunkSnapshot.Capture(w.map, rect)));
                    if (LoadBudget.Over(timer, 6)) { yield return true; timer.Restart(); }
                }
                if (leavingOwned.Count > 0)
                {
                    var snaps = leavingOwned.Select(p => p.snap).ToList();
                    foreach (var _ in ChunkSnapshot.UnloadManySteps(w.map, snaps, clearToVoid: true)) yield return true;
                    foreach (var (c, snap) in leavingOwned) { ChunkStore.Current.Put(c.x, c.z, snap); w.SetOwned(c.x, c.z, false); }
                }
                int oldX = w.LiveX, oldZ = w.LiveZ;
                w.OriginX = newOriginX; w.OriginZ = newOriginZ;
                for (int z = w.OriginZ; z < w.OriginZ + w.Slots; z++)
                    for (int x = w.OriginX; x < w.OriginX + w.Slots; x++)
                    {
                        int slot = w.SlotIndex(x, z);
                        if (w.ChunkX[slot] != x || w.ChunkZ[slot] != z)
                        {
                            w.ChunkX[slot] = x; w.ChunkZ[slot] = z;
                            w.SetOwned(x, z, false);
                        }
                        if (!w.InRange(x, z)) w.Pending.Remove(slot);
                        else if (x < oldX || x >= oldX + w.LiveSlots || z < oldZ || z >= oldZ + w.LiveSlots)
                            w.Pending.Add(slot);
                    }
                Cylinder.RefreshWrapEdge(w, oldEast, oldNorth);
                w.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                FollowTile(w);
                yield return true;
            }
            finally { w.Transferring = oldTransfer; }
        }
        public static void Merge(Window from, Window to) => Merge(from, to, false);
        /// <summary>Self-test probe: the last merge's clock move, from <see cref="Mp.JoinTimeline"/>.</summary>
        internal static (int ticks, long abs) LastTimelineJoin;
        /// <summary>
        /// In multiplayer, the players with a group in one window see the other group arrive, so a merge reads as a meeting.
        /// With async time it says how far the arriving group's clock moved to join the other's.
        /// </summary>
        static void ArrivalNotice(Window from, Window to, int gap)
        {
            if (!Mp.Active || from.Group.Count == 0 || to.Group.Count == 0) return;
            string Names(Window w) => string.Join(", ", w.Group.Where(p => p.RaceProps.Humanlike).Take(3).Select(p => p.LabelShortCap)) +
                (from.Faction != to.Faction ? $" ({w.Faction.Name})" : "");
            string time = Math.Abs(gap) < GenDate.TicksPerHour ? "" : gap > 0
                ? $" They catch up {gap.ToStringTicksToPeriod()} to meet."
                : $" They step back {(-gap).ToStringTicksToPeriod()} to meet.";
            Messages.Message($"{Names(from)} meet up with {Names(to)}.{time}", new LookTargets(to.Group.First()), MessageTypeDefOf.PositiveEvent, false);
        }
        /// <summary>
        /// The arriving group joined the other window's timeline, <paramref name="gap"/> ticks away. Pawns would carry
        /// timers stamped on their old clock, so the group adapts. After a skip forward they live through the gap:
        /// biological age, and food from what they carry, then rest. After a step back their chronological age is kept;
        /// other stamps wait up to the gap longer.
        /// </summary>
        static void CatchUpTravellers(List<Pawn> travellers, int gap, long absGap)
        {
            foreach (var p in travellers)
            {
                if (p.Dead || p.ageTracker == null) continue;
                if (absGap < 0) { p.ageTracker.BirthAbsTicks += absGap; continue; }
                if (gap <= 0) continue;
                p.ageTracker.AgeTickMothballed(gap);
                if (p.needs?.food is Need_Food food)
                {
                    float wanted = food.FoodFallPerTick * gap, available = food.CurLevel;
                    foreach (var t in p.inventory?.innerContainer.ToList() ?? new List<Thing>())
                    {
                        if (available >= wanted + food.MaxLevel * .5f) break;
                        if (!t.IngestibleNow || !p.RaceProps.CanEverEat(t) || !p.WillEat(t) || FoodUtility.NutritionForEater(p, t) <= 0) continue;
                        while (!t.Destroyed && available < wanted + food.MaxLevel * .5f)
                        {
                            float eaten = t.Ingested(p, wanted + food.MaxLevel * .5f - available);
                            if (eaten <= 0) break;
                            available += eaten;
                        }
                    }
                    food.CurLevel = UnityEngine.Mathf.Clamp(available - wanted, 0, food.MaxLevel);
                }
                if (p.needs?.rest is Need_Rest rest) rest.CurLevel = UnityEngine.Mathf.Max(0, rest.CurLevel - rest.RestFallPerTick * p.GetStatValue(StatDefOf.RestFallRateFactor) * gap);
            }
        }
        static void Merge(Window from, Window to, bool automatic)
        {
            if (Loading.Busy || !Live(from) || !Live(to) || from == to || to.Fixed || from.Building || to.Building) return;
            Queue("merge", from, MergeSteps(from, to, automatic));
        }
        static IEnumerable<bool> MergeSteps(Window from, Window to, bool automatic)
        {
            if (!Live(from) || !Live(to)) yield break;
            if ((automatic && !CanMerge(from, to)) || from.Group.Concat(to.Group).Any(p => p.carryTracker?.CarriedThing is Pawn)) yield break;
            double shiftMs = 0, handoverMs = 0, pendingMs = 0, disposeMs = 0;
            var sw = Stopwatch.StartNew();
            if (Anchors(from).Any(a => !Interior(to, Chunk(from, a))))
            {
                if (!CombinedFit(from, to, out var combinedOrigin)) yield break;
                using (var s = ShiftWindowSteps(to, combinedOrigin.x, combinedOrigin.z).GetEnumerator())
                    while (s.MoveNext()) { shiftMs += sw.Elapsed.TotalMilliseconds; yield return s.Current; sw.Restart(); }
                shiftMs += sw.Elapsed.TotalMilliseconds; sw.Restart();
            }
            if (!Live(from) || !Live(to) || Anchors(from).Any(a => { var rc = to.ResolveChunk(Chunk(from, a)); return !to.InRange(rc.x, rc.z); }) ||
                from.Group.Concat(to.Group).Any(p => p.carryTracker?.CarriedThing is Pawn))
            {
                Perf.TestLog.Trace($"[OWTEST] mergeCancelled from={from.map.uniqueID} to={to.map.uniqueID} canMerge={CanMerge(from, to)} anchors=" +
                    string.Join(";", Anchors(from).Select(a => { var rc = to.ResolveChunk(Chunk(from, a)); return $"{a.ThingID} chunk={Chunk(from, a)} cell={a.Position} inRange={to.InRange(rc.x, rc.z)}"; })));
                yield break;
            }
            bool viewed = Mp.ViewedMap == from.map;
            var travellers = Travellers(from);
            var (gap, absGap) = Mp.JoinTimeline(from.map, to.map);
            if (gap != 0) { CatchUpTravellers(travellers, gap, absGap); Perf.TestLog.Trace($"[OWTEST] mp clock join from={from.map.uniqueID} to={to.map.uniqueID} gap={gap} absGap={absGap}"); LastTimelineJoin = (gap, absGap); }
            ArrivalNotice(from, to, gap);
            var pawns = travellers.Select(p => (pawn: p, cell: p.Position, drafted: p.Drafted, area: p.playerSettings?.AreaRestrictionInPawnCurrentMap)).ToList();
            var ropes = travellers.Where(p => p.roping?.RopedByPawn is Pawn r && travellers.Contains(r))
                .Select(p => (roper: p.roping.RopedByPawn, ropee: p)).ToList();
            var owned = Addresses(from).Where(c => from.Owns(c.x, c.z)).ToList();
            var toHandover = owned.Where(c => { var rc = to.ResolveChunk(c); return to.InRange(rc.x, rc.z) && !to.Owns(rc.x, rc.z); }).ToList();
            var otherHandovers = new Dictionary<Window, List<IntVec3>>();
            var toStore = new List<IntVec3>();
            foreach (var c in owned)
            {
                if (to.InRange(to.ResolveChunk(c).x, c.z)) continue;
                var other = All.FirstOrDefault(w => w != from && w != to && !w.Building && w.InRange(w.ResolveChunk(c).x, c.z) && !w.Owns(w.ResolveChunk(c).x, c.z));
                if (other != null)
                {
                    if (!otherHandovers.TryGetValue(other, out var list)) otherHandovers[other] = list = new List<IntVec3>();
                    list.Add(c);
                }
                else toStore.Add(c);
            }
            foreach (var kv in otherHandovers)
                using (var s = Handover.MoveBatchSteps(from, kv.Key, kv.Value).GetEnumerator())
                    while (s.MoveNext()) { handoverMs += sw.Elapsed.TotalMilliseconds; yield return s.Current; sw.Restart(); }
            List<Pawn> followed = null;
            using (var s = Handover.MoveBatchSteps(from, to, toHandover, closingFrom: true, extraStoreOnClose: toStore,
                beforeSwap: () => { followed = CameraSubjects(from, travellers); foreach (var p in pawns) Despawn(p.pawn); },
                afterSwap: () => { Spawn(pawns, to, from); foreach (var (roper, ropee) in ropes) if (roper.Spawned && ropee.Spawned) roper.roping?.RopePawn(ropee); }).GetEnumerator())
                while (s.MoveNext()) { handoverMs += sw.Elapsed.TotalMilliseconds; yield return s.Current; sw.Restart(); }
            if (viewed) { Current.Game.CurrentMap = to.map; if (pawns.Count > 0) CameraJumper.TryJump(pawns[0].pawn, CameraJumper.MovementMode.Cut); }
            FollowInto(to, followed);
            handoverMs += sw.Elapsed.TotalMilliseconds; yield return true; sw.Restart();
            var pendingTo = Addresses(to).Where(c => !to.Owns(c.x, c.z) && to.Pending.Contains(to.SlotIndex(c.x, c.z))).ToList();
            if (pendingTo.Count > 0)
                using (var s = FillSlotsBatchSteps(to, pendingTo).GetEnumerator())
                    while (s.MoveNext()) { pendingMs += sw.Elapsed.TotalMilliseconds; yield return s.Current; sw.Restart(); }
            pendingMs += sw.Elapsed.TotalMilliseconds; sw.Restart();
            using (var s = DisposeWindowSteps(from, to).GetEnumerator())
                while (s.MoveNext()) { disposeMs += sw.Elapsed.TotalMilliseconds; yield return s.Current; sw.Restart(); }
            disposeMs += sw.Elapsed.TotalMilliseconds;
            Perf.TestLog.Trace($"[OWTEST] perf mergePhases shift={shiftMs:F1} handover={handoverMs:F1} pending={pendingMs:F1} dispose={disposeMs:F1}");
        }
        public static void Close(Window w)
        {
            if (Loading.Busy || !Live(w) || w.Building) return;
            Queue("close", w, CloseSteps(w));
        }
        static IEnumerable<bool> CloseSteps(Window w)
        {
            if (!Live(w)) yield break;
            if (Anchors(w).Count > 0)
            {
                foreach (var step in FillSlotsBatchSteps(w, Addresses(w).Where(c => w.Pending.Contains(w.SlotIndex(c.x, c.z))).ToList())) yield return step;
                w.Building = false; yield break;
            }
            w.Building = true;
            bool oldTransfer = w.Transferring;
            w.Transferring = true;
            var owned = Addresses(w).Where(c => w.Owns(c.x, c.z)).ToList();
            var otherHandovers = new Dictionary<Window, List<IntVec3>>();
            var toStore = new List<IntVec3>();
            foreach (var c in owned)
            {
                var other = All.FirstOrDefault(o => o != w && !o.Building && o.InRange(o.ResolveChunk(c).x, c.z) && !o.Owns(o.ResolveChunk(c).x, c.z));
                if (other != null)
                {
                    if (!otherHandovers.TryGetValue(other, out var list)) otherHandovers[other] = list = new List<IntVec3>();
                    list.Add(c);
                }
                else toStore.Add(c);
            }
            foreach (var kv in otherHandovers)
                foreach (var step in Handover.MoveBatchSteps(w, kv.Key, kv.Value)) yield return step;
            if (toStore.Count > 0)
            {
                var snaps = new List<(IntVec3 c, ChunkSnapshot snap)>(toStore.Count);
                var timer = Stopwatch.StartNew();
                foreach (var c in toStore)
                {
                    var rect = w.SlotRect(c.x, c.z);
                    if (ChunkSnapshot.HasUnfoggedCell(w.map, rect)) FrozenChunks.Capture(w, c.x, c.z, rect);
                    snaps.Add((c, ChunkSnapshot.Capture(w.map, rect)));
                    if (LoadBudget.Over(timer, 6)) { yield return true; timer.Restart(); }
                }
                foreach (var _ in ChunkSnapshot.UnloadManySteps(w.map, snaps.Select(p => p.snap).ToList(), metadata: false, clearToVoid: false, closingMap: true))
                    yield return true;
                foreach (var (c, snap) in snaps) { ChunkStore.Current.Put(c.x, c.z, snap); w.SetOwned(c.x, c.z, false); }
            }
            w.Transferring = oldTransfer;
            var next = All.FirstOrDefault(other => other != w && !other.Building);
            foreach (var step in DisposeWindowSteps(w, next)) yield return step;
        }
        static IEnumerable<bool> DisposeWindowSteps(Window w, Window next)
        {
            if (!Live(w)) yield break;
            var sw = Stopwatch.StartNew();
            double rewriteMs = 0, releaseMs = 0, deinitMs = 0;
            if (next != null)
            { Perf.PerfProbe.Hitch("close"); ChunkSnapshot.RewriteStore(w.map, next.map); rewriteMs = sw.Elapsed.TotalMilliseconds; yield return true; sw.Restart(); }
            Perf.PerfProbe.Hitch("close"); var viewed = Mp.ViewedMap == w.map;
            if (viewed && next != null) Current.Game.CurrentMap = next.map;
            w.Building = true; // no rendering, ticking or background mesh work while releasing meshes
            using (var rel = WindowMeshes.Release(w.map).GetEnumerator())
                while (rel.MoveNext()) { releaseMs += sw.Elapsed.TotalMilliseconds; yield return rel.Current; sw.Restart(); }
            releaseMs += sw.Elapsed.TotalMilliseconds;
            yield return true;
            var timer = Stopwatch.StartNew();
            // Vanilla settlements can remain world objects without a map. Keep the player's start
            // settlement, but release its full map just like every other empty window.
            bool start = Start(w);
            var parent = w.map.Parent; Cylinder.Disable(w.map); Current.Game.DeinitAndRemoveMap(w.map, false);
            deinitMs = timer.Elapsed.TotalMilliseconds;
            Perf.TestLog.Trace($"[OWTEST] perf windowDispose phase=deinit ms={deinitMs:F1} rewrite={rewriteMs:F1} release={releaseMs:F1}");
            if (!start && !parent.Destroyed) parent.Destroy();
            WorldOverlay.Invalidate(); yield return true;
        }
        public static void Relocate(Window w, IntVec3 arrivalChunk, Destination destination = null)
        {
            if (Loading.Busy || !Live(w) || Travellers(w).Any(p => p.carryTracker?.CarriedThing is Pawn)) return;
            Queue("relocate", w, RelocateSteps(w, arrivalChunk, destination));
        }
        static IEnumerable<bool> RelocateSteps(Window from, IntVec3 arrivalChunk, Destination destination)
        {
            if (!Live(from)) yield break;
            Window to = null;
            foreach (var step in Create(arrivalChunk, w => to = w)) yield return step;
            to.AutoMove = from.AutoMove;
            foreach (var step in Build(to, arrivalChunk)) yield return step;
            if (!Live(to)) yield break;
            string refusal = !Live(from) ? "The travelling window no longer exists." : destination == null ? null : FastTravel.Refusal(from, destination, true);
            if (refusal != null || Travellers(from).Any(p => p.carryTracker?.CarriedThing is Pawn))
            {
                Messages.Message(refusal ?? "A traveller is carrying a pawn.", MessageTypeDefOf.RejectInput, false);
                foreach (var step in CloseSteps(to)) yield return step; yield break;
            }
            bool viewed = Mp.ViewedMap == from.map;
            var owner = All.FirstOrDefault(w => w != to && w.Owns(w.ResolveChunk(arrivalChunk).x, arrivalChunk.z));
            if (owner != null)
            {
                var oc = owner.ResolveChunk(arrivalChunk);
                if (Safe(owner, oc))
                    foreach (var step in Handover.MoveSteps(owner, to, new List<IntVec3> { oc })) yield return step;
            }
            if (!Addresses(to).Any(c => to.Owns(c.x, c.z)))
            {
                var neighbour = All.Where(w => w != to).SelectMany(w => Addresses(w).Where(c => w.Owns(c.x, c.z) && to.InRange(to.ResolveChunk(c).x, c.z) && Safe(w, c)).Select(c => (owner: w, chunk: c)))
                    .OrderBy(p => Distance(p.chunk, arrivalChunk)).FirstOrDefault();
                if (neighbour.owner == null) { foreach (var step in CloseSteps(to)) yield return step; yield break; }
                foreach (var step in Handover.MoveSteps(neighbour.owner, to, new List<IntVec3> { neighbour.chunk })) yield return step;
            }
            yield return true;
            List<IntVec3> cells = null;
            foreach (var step in ArrivalSteps(to, arrivalChunk, Math.Max(1, Travellers(from).Count), found => cells = found)) yield return step;
            if (!Live(from) || !Live(to)) yield break;
            refusal = destination == null ? null : FastTravel.Refusal(from, destination, true);
            if (refusal != null || Travellers(from).Any(p => p.carryTracker?.CarriedThing is Pawn))
            {
                Messages.Message(refusal ?? "A traveller is carrying a pawn.", MessageTypeDefOf.RejectInput, false);
                foreach (var step in CloseSteps(to)) yield return step; yield break;
            }
            // Reveal before warming: fog changes dirty the same sections the arrival camera will draw.
            if (cells.Count == 0) cells.Add(ClearArrival(to, arrivalChunk));
            foreach (var step in FogReveal.Steps(to.map, cells)) yield return step;
            foreach (var step in WindowMeshes.Warm(to.map, cells[0])) yield return step;
            if (!Live(from) || !Live(to)) yield break;
            refusal = destination == null ? null : FastTravel.Refusal(from, destination, true);
            if (refusal != null || Travellers(from).Any(p => p.carryTracker?.CarriedThing is Pawn))
            {
                Messages.Message(refusal ?? "A traveller is carrying a pawn.", MessageTypeDefOf.RejectInput, false);
                foreach (var step in CloseSteps(to)) yield return step; yield break;
            }
            var pawns = Travellers(from).Select(p => (pawn: p, cell: p.Position, drafted: p.Drafted, area: p.playerSettings?.AreaRestrictionInPawnCurrentMap)).ToList();
            // A window doesn't tick while it's built; its group arrives on the clock it left.
            Mp.JoinTimeline(to.map, from.map);
            cells = cells.Where(c => c.Standable(to.map) && c.GetEdifice(to.map) == null).ToList();
            if (cells.Count == 0) cells.Add(ClearArrival(to, arrivalChunk));
            LastArrivalBuilt = to.Pending.Count == 0;
            if (SelfTest.Enabled) SelfTest.Check(LastArrivalBuilt, "travel: destination fully built before swap");
            var followed = CameraSubjects(from, pawns.Select(p => p.pawn).ToList());
            foreach (var p in pawns) Despawn(p.pawn);
            for (int i = 0; i < pawns.Count; i++) { var p = pawns[i]; pawns[i] = (p.pawn, cells[i % cells.Count], p.drafted, p.area); }
            from.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); yield return true;
            foreach (var pawn in pawns) { Spawn(new List<(Pawn pawn, IntVec3 cell, bool drafted, Area area)> { pawn }, to); yield return true; }
            // Spawning dirties Things layers; warm those before making the destination visible.
            foreach (var step in WindowMeshes.Warm(to.map, cells[0])) yield return step;
            WindowCreation.Publish(to); Destinations.Current.DiscoverNearby(); WorldOverlay.Invalidate();
            if (viewed) { Current.Game.CurrentMap = to.map; if (pawns.Count > 0) CameraJumper.TryJump(pawns[0].pawn, CameraJumper.MovementMode.Cut); }
            FollowInto(to, followed);
            yield return true;
            if (Anchors(from).Count == 0) foreach (var step in CloseSteps(from)) yield return step;
            else PerformanceUi.ExtraWindow();
        }
        static IEnumerable<bool> ArrivalSteps(Window w, IntVec3 arrivalChunk, int count, Action<List<IntVec3>> found)
        {
            var center = w.SlotRect(arrivalChunk.x, arrivalChunk.z).CenterCell;
            var outdoors = new Dictionary<District, bool>();
            var candidates = new Dictionary<District, List<IntVec3>>();
            District nearest = null; int distance = int.MaxValue;
            bool Open(District d) => d != null && (outdoors.TryGetValue(d, out bool ok) ? ok : outdoors[d] = d.CellCount >= 100 && d.Room.PsychologicallyOutdoors);
            foreach (var chunk in Addresses(w))
            {
                if (!Live(w)) yield break;
                if (!w.Owns(chunk.x, chunk.z)) continue;
                foreach (var c in w.SlotRect(chunk.x, chunk.z).Cells)
                {
                    if (!c.Standable(w.map) || c.GetEdifice(w.map) != null) continue;
                    var district = c.GetDistrict(w.map); if (!Open(district)) continue;
                    int d = c.DistanceToSquared(center);
                    if (d < distance) { distance = d; nearest = district; }
                    if (!candidates.TryGetValue(district, out var list)) candidates[district] = list = new List<IntVec3>();
                    if (list.Count == count && d >= list[list.Count - 1].DistanceToSquared(center)) continue;
                    int at = list.FindIndex(p => p.DistanceToSquared(center) > d);
                    if (at < 0) list.Add(c); else list.Insert(at, c);
                    if (list.Count > count) list.RemoveAt(list.Count - 1);
                }
                yield return true;
            }
            found(nearest == null ? new List<IntVec3>() : candidates[nearest]);
        }
        /// <summary>
        /// Builds (or reuses) the window holding <paramref name="chunk"/> and reveals an outdoor landing area there,
        /// synchronously. Returns the window and the revealed cell nearest the chunk centre.
        /// </summary>
        public static (Window window, IntVec3 cell) PrepareLanding(IntVec3 chunk)
        {
            (Window, IntVec3) result = default;
            Queue("landing", null, LandingSteps(chunk, (w, c) => result = (w, c)));
            Loading.Flush();
            return result;
        }
        static IEnumerable<bool> LandingSteps(IntVec3 chunk, Action<Window, IntVec3> found)
        {
            var to = All.FirstOrDefault(w => !w.Building && w.Owns(w.ResolveChunk(chunk).x, chunk.z));
            if (to == null)
            {
                foreach (var step in Create(chunk, w => to = w)) yield return step;
                foreach (var step in Build(to, chunk)) yield return step;
                if (!Live(to)) yield break;
                WindowCreation.Publish(to);
                PerformanceUi.ExtraWindow();
            }
            var arrival = to.ResolveChunk(chunk);
            List<IntVec3> cells = null;
            foreach (var step in ArrivalSteps(to, arrival, 1, f => cells = f)) yield return step;
            if (cells.Count == 0) cells.Add(ClearArrival(to, arrival));
            foreach (var step in FogReveal.Steps(to.map, cells)) yield return step;
            found(to, cells[0]);
        }
        static IntVec3 ClearArrival(Window w, IntVec3 arrivalChunk)
        {
            var owned = Addresses(w).Where(c => w.Owns(c.x, c.z)).OrderBy(c => Distance(c, arrivalChunk)).First();
            var cell = w.SlotRect(owned.x, owned.z).CenterCell;
            var things = CellRect.CenteredOn(cell, 3).Cells.SelectMany(c => c.GetThingList(w.map)).Distinct().ToList();
            BatchRemoval.Run(w.map, things, () => { foreach (var t in things) t.Destroy(DestroyMode.Vanish); });
            foreach (var c in CellRect.CenteredOn(cell, 3)) { w.map.roofGrid.SetRoof(c, null); w.map.terrainGrid.SetTerrain(c, TerrainDefOf.Soil); }
            w.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); return cell;
        }
    }
}
