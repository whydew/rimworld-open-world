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
        static IEnumerable<bool> Create(IntVec3 center, Action<Window> created, int slots = 0, bool fixedWindow = false)
        {
            if (slots == 0) slots = Window.RingSlots;
            var parent = (MapParent)WorldObjectMaker.MakeWorldObject(DefDatabase<WorldObjectDef>.GetNamed("OpenWorld_Window"));
            parent.Tile = FreeTile(GlobalGrid.Current.TileAtChunk(center.x, center.z)); parent.SetFaction(Faction.OfPlayer); Find.WorldObjects.Add(parent);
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
                if (ms > 75) Log.Message($"[OWTEST] perf fillPhase chunk={c} phase={phase} ms={ms:F1}");
                if (!more) break;
                count++; yield return true;
            }
            // Report every fill, including restored home chunks and outer-ring generation.
            Log.Message($"[OWTEST] perf fill chunk={c} steps={count} ms={total:F1} worstStepMs={worst:F1} worstPhase={worstPhase}");
        }
        static IEnumerable<string> FillSlotSteps(Window w, IntVec3 c, Window.RecycleInfo info)
        {
            if (!Live(w) || !w.InRange(c.x, c.z)) yield break;
            w.Generator ??= new ChunkGenerator(GlobalGrid.Current);
            int slot = w.SlotIndex(c.x, c.z); var rect = w.SlotRect(c.x, c.z);
            bool foreign = All.Any(other => other != w && other.Owns(c.x, c.z));
            if (foreign)
            {
                w.Pending.Remove(slot); w.SealEdge(new[] { slot });
                yield return "foreignSeal";
                w.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); yield return "foreignRegions"; yield break;
            }
            var timer = Stopwatch.StartNew();
            foreach (var step in Landmarks.EnsureSteps(c)) yield return "landmark:" + step;
            var snapshot = ChunkStore.Current.Take(c.x, c.z);
            bool settlement = snapshot == null && !GlobalGrid.Current.IsPolar(c.z) && Settlements.Clearing(c.x, c.z, rect).HasValue;
            bool transferring = w.Transferring;
            // Terrain and things become real over several frames. Suspend simulation and map updates
            // until ownership, the wrap edge and regions are complete; pending also blocks pawn entry.
            w.Transferring = true; w.Pending.Add(slot);
            try
            {
                var sealSlots = new List<int> { slot };
                if (snapshot != null)
                {
                    snapshot.Rebase(rect);
                    if (info != null) info.LoadMs += timer.Elapsed.TotalMilliseconds;
                    yield return "rebase";
                    // A restored building can extend into a neighboring sealed slot. Lift
                    // its walls before spawning the building, then stash it when resealing.
                    timer.Restart();
                    var lifted = w.LiftEdgeForRestore(snapshot);
                    sealSlots.AddRange(lifted);
                    if (info != null) info.EdgeRemoveMs += timer.Elapsed.TotalMilliseconds;
                    if (lifted.Count > 0) yield return "restoreEdgeLift";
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
                    if (info != null) { info.LoadMs += timer.Elapsed.TotalMilliseconds; info.ThingsMoved += snapshot.Things.Count; }
                    yield return "defend";
                    timer.Restart(); w.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                    if (info != null) info.RegionsMs += timer.Elapsed.TotalMilliseconds;
                    yield return "restoreRegions";
                    timer.Restart(); CatchUp.Apply(w.map, snapshot, Find.TickManager.TicksGame - snapshot.UnloadTick);
                    if (info != null) info.CatchUpMs += timer.Elapsed.TotalMilliseconds;
                    yield return "catchup";
                    // Exact round-trip checks run before sealing stashes any edge contents.
                    Restored?.Invoke(w, c);
                    yield return "restoredHook";
                }
                else
                {
                    timer.Restart(); w.map.fogGrid.Refog(rect); w.Generator.Generate(w.map, c.x, c.z, rect);
                    if (info != null) info.GenerateMs += timer.Elapsed.TotalMilliseconds;
                    yield return "generate";
                }
                w.SetOwned(c.x, c.z, true); w.Pending.Remove(slot);
                using (var seal = w.SealEdgeSteps(sealSlots).GetEnumerator())
                    while (true)
                    {
                        timer.Restart(); bool more = seal.MoveNext();
                        if (info != null) info.EdgePlaceMs += timer.Elapsed.TotalMilliseconds;
                        if (!more) break;
                        yield return seal.Current;
                    }
                if (settlement) w.Pending.Add(slot);
                timer.Restart(); w.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                if (info != null) info.RegionsMs += timer.Elapsed.TotalMilliseconds;
                yield return "regions";
            }
            finally { w.Transferring = transferring; }
            if (!settlement)
            {
                foreach (var step in RevealSlot(w, c, info)) yield return "fog";
                yield break;
            }
            using (var generation = Settlements.Steps(w.map, c.x, c.z, rect).GetEnumerator())
                while (Live(w))
                {
                    timer.Restart(); if (!generation.MoveNext()) break;
                    if (info != null) info.GenerateMs += timer.Elapsed.TotalMilliseconds;
                    yield return "settlement";
                }
            if (!Live(w)) yield break;
            w.Pending.Remove(slot);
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
        {
            foreach (var c in Addresses(w).OrderBy(c => Distance(c, center)).ToList())
            {
                if (!Live(w)) yield break;
                foreach (var step in FillSlot(w, c)) yield return step;
            }
        }
        public static void Split(Window from, List<Pawn> group) => Split(from, group.Cast<Thing>().ToList());
        static void Split(Window from, List<Thing> anchors, bool shrink = false)
        {
            if (Loading.Busy || !Live(from) || anchors.Count == 0 || (!shrink && anchors.Count == Anchors(from).Count) ||
                anchors.OfType<Pawn>().Any(p => p.carryTracker?.CarriedThing is Pawn)) return;
            Queue("split", from, SplitSteps(from, anchors, shrink));
        }
        static bool SplitValid(Window from, Window to, List<Thing> anchors, bool shrink)
        {
            if (!Live(from) || !Live(to) || (shrink && !LoaderOnly(from)) || anchors.Any(a => !a.Spawned || a.Map != from.map) ||
                anchors.OfType<Pawn>().Any(p => p.carryTracker?.CarriedThing is Pawn)) return false;
            var clusters = Clusters(from);
            if ((!shrink && clusters.Count < 2) || !clusters.Any(c => (c.Count == anchors.Count && c.All(anchors.Contains) || to.Fixed && c.All(a => !(a is Pawn)) && anchors.All(c.Contains)))) return false;
            var chunks = anchors.Select(a => Chunk(from, a)).Distinct().ToList();
            return chunks.All(c => to.InRange(c.x, c.z)) &&
                !from.Group.Except(anchors.OfType<Pawn>()).Any(p => chunks.Contains(Chunk(from, p))) &&
                anchors.All(a => { var cell = to.LocalCell(from.GlobalCell(a.Position)); return cell.x != to.EastEdge && cell.z != to.NorthEdge; });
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
            foreach (var step in Create(center, w => to = w, slots, fixedWindow)) yield return step;
            foreach (var step in Build(to, center)) yield return step;
            if (!SplitValid(from, to, anchors, shrink))
            { foreach (var step in CloseSteps(to)) yield return step; yield break; }
            var current = Find.CurrentMap;
            var pawns = anchors.OfType<Pawn>().Select(p => (pawn: p, cell: p.Position, drafted: p.Drafted, area: p.playerSettings?.AreaRestrictionInPawnCurrentMap)).ToList();
            var chunks = anchors.Select(a => Chunk(from, a)).Distinct().ToList();
            foreach (var step in Handover.MoveSteps(from, to, chunks,
                c => { foreach (var p in pawns.Where(p => from.SlotRect(c.x, c.z).Contains(p.cell))) Despawn(p.pawn); },
                c => Spawn(pawns.Where(p => from.SlotRect(c.x, c.z).Contains(p.cell)).ToList(), to, from))) yield return step;
            WindowCreation.Publish(to); Current.Game.CurrentMap = current; yield return true;
            foreach (var step in RebalanceSteps(to)) yield return step;
        }
        public static void Rebalance()
        {
            if (Loading.Busy || All.Count < 2) return;
            var moves = RebalanceMoves();
            if (moves.Count > 0) Queue("handover", null, RebalanceSteps(null, moves));
        }
        static List<(Window from, Window to, IntVec3 chunk)> RebalanceMoves()
        {
            var windows = All.Where(w => !w.Building).ToList();
            var moves = new List<(Window from, Window to, IntVec3 chunk)>();
            foreach (var owner in windows)
                foreach (var c in Addresses(owner).Where(c => owner.Owns(c.x, c.z)))
                {
                    var target = windows.Where(w => w != owner && w.InRange(c.x, c.z)).OrderBy(w => Near(w, c)).FirstOrDefault();
                    if (target != null && Safe(owner, c) && Near(target, c) + Hysteresis <= Near(owner, c)) moves.Add((owner, target, c));
                }
            return moves;
        }
        static IEnumerable<bool> RebalanceSteps(Window preferred, List<(Window from, Window to, IntVec3 chunk)> planned = null)
        {
            var moves = planned ?? RebalanceMoves();
            foreach (var m in moves.OrderBy(m => preferred == null ? Near(m.to, m.chunk) : Distance(m.chunk, preferred.Center)))
            {
                if (!Live(m.from) || !Live(m.to) || !m.from.Owns(m.chunk.x, m.chunk.z) || !m.to.InRange(m.chunk.x, m.chunk.z) ||
                    m.to.Owns(m.chunk.x, m.chunk.z) || !Safe(m.from, m.chunk) || Near(m.to, m.chunk) + Hysteresis > Near(m.from, m.chunk)) continue;
                foreach (var step in Handover.MoveSteps(m.from, m.to, new List<IntVec3> { m.chunk })) yield return step;
            }
        }
        static IEnumerable<bool> EvacuateOne(Window from, IntVec3 c, Window preferred = null)
        {
            var receiver = All.Where(w => w != from && !w.Building && w.InRange(c.x, c.z)).OrderBy(w => w != preferred).FirstOrDefault();
            if (receiver != null) { foreach (var step in Handover.MoveSteps(from, receiver, new List<IntVec3> { c })) yield return step; yield break; }
            bool transferring = from.Transferring;
            from.Transferring = true;
            try
            {
                var timer = Stopwatch.StartNew();
                void Slow(string phase) { if (timer.Elapsed.TotalMilliseconds > 75) Log.Message($"[OWTEST] perf evacuateStep chunk={c} phase={phase} ms={timer.Elapsed.TotalMilliseconds:F1}"); }
                var lifted = from.LiftEdge(new[] { from.SlotIndex(c.x, c.z) }); Slow("lift"); yield return true;
                timer.Restart(); var snapshot = ChunkSnapshot.Capture(from.map, from.SlotRect(c.x, c.z).Cells); Slow("capture");
                timer.Restart(); var phases = (double[])ChunkSnapshot.UnloadPhaseMs.Clone(); ChunkSnapshot.UnloadMany(from.map, new[] { snapshot }); ChunkStore.Current.Put(c.x, c.z, snapshot);
                Slow($"unload meta={ChunkSnapshot.UnloadPhaseMs[0] - phases[0]:F0} jobs={ChunkSnapshot.UnloadPhaseMs[1] - phases[1]:F0} despawn={ChunkSnapshot.UnloadPhaseMs[2] - phases[2]:F0} clear={ChunkSnapshot.UnloadPhaseMs[3] - phases[3]:F0} things={snapshot.Things.Count}");
                timer.Restart(); from.MakeForeign(c.x, c.z); from.Pending.Add(from.SlotIndex(c.x, c.z)); Slow("foreign"); yield return true;
                timer.Restart(); from.SealEdge(lifted); Slow("seal"); yield return true;
                timer.Restart(); from.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); Slow("regions"); yield return true;
            }
            finally { from.Transferring = transferring; }
        }
        public static void Merge(Window from, Window to) => Merge(from, to, false);
        static void Merge(Window from, Window to, bool automatic)
        {
            if (Loading.Busy || !Live(from) || !Live(to) || from == to || to.Fixed || from.Building || to.Building) return;
            Queue("merge", from, MergeSteps(from, to, automatic));
        }
        static IEnumerable<bool> MergeSteps(Window from, Window to, bool automatic)
        {
            if (!Live(from) || !Live(to)) yield break;
            foreach (var c in Addresses(from).OrderByDescending(c => Near(from, c)).ToList())
            {
                if (!Live(from) || !Live(to)) yield break;
                if (from.Owns(c.x, c.z) && !Anchors(from).Any(a => Chunk(from, a) == c) && Safe(from, c))
                { foreach (var step in EvacuateOne(from, c, to)) yield return step; }
            }
            if (!Live(from) || !Live(to) || (automatic && !CanMerge(from, to)) ||
                Anchors(from).Any(a => !Interior(to, Chunk(from, a)) || to.LocalCell(from.GlobalCell(a.Position)).x == to.EastEdge || to.LocalCell(from.GlobalCell(a.Position)).z == to.NorthEdge) ||
                from.Group.Concat(to.Group).Any(p => p.carryTracker?.CarriedThing is Pawn))
            {
                Log.Message($"[OWTEST] mergeCancelled from={from.map.uniqueID} to={to.map.uniqueID} canMerge={CanMerge(from, to)} anchors=" +
                    string.Join(";", Anchors(from).Select(a => $"{a.ThingID} chunk={Chunk(from, a)} cell={a.Position} inRange={to.InRange(Chunk(from, a).x, Chunk(from, a).z)}")));
                foreach (var c in Addresses(from).Where(c => from.Pending.Contains(from.SlotIndex(c.x, c.z))).ToList())
                    foreach (var step in FillSlot(from, c)) yield return step;
                yield break;
            }
            bool viewed = Find.CurrentMap == from.map;
            var pawns = from.Group.Select(p => (pawn: p, cell: p.Position, drafted: p.Drafted, area: p.playerSettings?.AreaRestrictionInPawnCurrentMap)).ToList();
            var remaining = Addresses(from).Where(c => from.Owns(c.x, c.z)).ToList();
            foreach (var c in remaining.Where(c => !to.InRange(c.x, c.z)))
                foreach (var step in EvacuateOne(from, c)) yield return step;
            foreach (var step in Handover.MoveSteps(from, to, remaining.Where(c => to.InRange(c.x, c.z)).ToList(),
                c => { foreach (var p in pawns.Where(p => from.SlotRect(c.x, c.z).Contains(p.cell))) Despawn(p.pawn); },
                c => Spawn(pawns.Where(p => from.SlotRect(c.x, c.z).Contains(p.cell)).ToList(), to, from))) yield return step;
            if (viewed) { Current.Game.CurrentMap = to.map; if (pawns.Count > 0) CameraJumper.TryJump(pawns[0].pawn, CameraJumper.MovementMode.Cut); }
            yield return true;
            foreach (var step in CloseSteps(from)) yield return step;
        }
        public static void Close(Window w)
        {
            if (Loading.Busy || !Live(w) || w.Building) return;
            Queue("close", w, CloseSteps(w));
        }
        static IEnumerable<bool> CloseSteps(Window w)
        {
            if (!Live(w)) yield break;
            foreach (var c in Addresses(w).ToList())
            {
                if (!Live(w)) yield break;
                if (w.Owns(c.x, c.z) && !Anchors(w).Any(a => Chunk(w, a) == c) && Safe(w, c))
                { Perf.PerfProbe.Hitch("close"); foreach (var step in EvacuateOne(w, c)) yield return step; }
            }
            if (!Live(w)) yield break;
            if (Anchors(w).Count > 0 || Addresses(w).Any(c => w.Owns(c.x, c.z)))
            {
                foreach (var c in Addresses(w).Where(c => w.Pending.Contains(w.SlotIndex(c.x, c.z))).ToList())
                    foreach (var step in FillSlot(w, c)) yield return step;
                w.Building = false; yield break;
            }
            // Foreign slots can still have wrap walls; remove these in bounded batches before disposal.
            foreach (int slot in w.EdgeSlots.ToList()) { Perf.PerfProbe.Hitch("close"); w.LiftEdge(new[] { slot }); w.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); yield return true; }
            var next = All.FirstOrDefault(other => other != w && !other.Building);
            if (next != null)
            { Perf.PerfProbe.Hitch("close"); ChunkSnapshot.RewriteStore(w.map, next.map); yield return true; }
            if (!Live(w) || Anchors(w).Count > 0) yield break;
            Perf.PerfProbe.Hitch("close"); var viewed = Find.CurrentMap == w.map;
            if (viewed && next != null) Current.Game.CurrentMap = next.map;
            w.Building = true; // no rendering, ticking or background mesh work while releasing meshes
            foreach (var step in WindowMeshes.Release(w.map)) yield return step;
            var timer = Stopwatch.StartNew();
            // Vanilla settlements can remain world objects without a map. Keep the player's start
            // settlement, but release its full map just like every other empty window.
            bool start = Start(w);
            var parent = w.map.Parent; Cylinder.Disable(w.map); Current.Game.DeinitAndRemoveMap(w.map, false);
            Log.Message($"[OWTEST] perf windowDispose phase=deinit ms={timer.Elapsed.TotalMilliseconds:F1}");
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
            bool viewed = Find.CurrentMap == from.map;
            var owner = All.FirstOrDefault(w => w != to && w.Owns(arrivalChunk.x, arrivalChunk.z));
            if (owner != null && Safe(owner, arrivalChunk))
                foreach (var step in Handover.MoveSteps(owner, to, new List<IntVec3> { arrivalChunk })) yield return step;
            if (!Addresses(to).Any(c => to.Owns(c.x, c.z)))
            {
                var neighbour = All.Where(w => w != to).SelectMany(w => Addresses(w).Where(c => w.Owns(c.x, c.z) && to.InRange(c.x, c.z) && Safe(w, c)).Select(c => (owner: w, chunk: c)))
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
            var lifted = new List<int>();
            foreach (var slot in from.EdgeSlots.Where((slot, i) => from.EdgeStashes[i].Things.OfType<Pawn>().Any(p => p.Faction == Faction.OfPlayer || p.IsPrisonerOfColony)).ToList())
            { lifted.AddRange(from.LiftEdge(new[] { slot })); yield return true; }
            var pawns = Travellers(from).Select(p => (pawn: p, cell: p.Position, drafted: p.Drafted, area: p.playerSettings?.AreaRestrictionInPawnCurrentMap)).ToList();
            cells = cells.Where(c => c.Standable(to.map) && c.GetEdifice(to.map) == null).ToList();
            if (cells.Count == 0) cells.Add(ClearArrival(to, arrivalChunk));
            LastArrivalBuilt = to.Pending.Count == 0;
            if (SelfTest.Enabled) SelfTest.Check(LastArrivalBuilt, "travel: destination fully built before swap");
            foreach (var p in pawns) Despawn(p.pawn);
            for (int i = 0; i < pawns.Count; i++) { var p = pawns[i]; pawns[i] = (p.pawn, cells[i % cells.Count], p.drafted, p.area); }
            foreach (var slot in lifted) { from.SealEdge(new[] { slot }); yield return true; }
            from.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); yield return true;
            foreach (var pawn in pawns) { Spawn(new List<(Pawn pawn, IntVec3 cell, bool drafted, Area area)> { pawn }, to); yield return true; }
            // Spawning dirties Things layers; warm those before making the destination visible.
            foreach (var step in WindowMeshes.Warm(to.map, cells[0])) yield return step;
            WindowCreation.Publish(to); Destinations.Current.DiscoverNearby(); WorldOverlay.Invalidate();
            if (viewed) { Current.Game.CurrentMap = to.map; if (pawns.Count > 0) CameraJumper.TryJump(pawns[0].pawn, CameraJumper.MovementMode.Cut); }
            yield return true;
            if (Anchors(from).Count == 0) foreach (var step in CloseSteps(from)) yield return step;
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
