using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.Sound;

namespace OpenWorld
{
    public enum CaravanArrivalKind
    {
        None,
        Travel,
        VisitSettlement,
        Trade,
        OfferGifts,
        AttackSettlement,
        ReturnHome
    }

    [StaticConstructorOnStartup]
    public class OpenWorldCaravan : WorldObject, IIncidentTarget
    {
        public string Name;
        public List<Pawn> Members = new List<Pawn>();
        public PlanetTile DestinationTile = PlanetTile.Invalid;
        public IntVec3 TargetCell = IntVec3.Invalid;
        public CaravanArrivalKind ArrivalKind = CaravanArrivalKind.None;
        public Settlement TargetSettlement;
        bool paused;
        string pauseReason;
        public bool Paused
        {
            get => paused;
            set
            {
                paused = value;
                pauseReason = null;
            }
        }
        bool eventPaused;
        public bool EventPaused
        {
            get => eventPaused;
            set
            {
                eventPaused = value;
                if (value) StopMemberMarchJobs();
            }
        }
        public bool IgnoreNightRest;
        public List<PlanetTile> RouteTiles = new List<PlanetTile>();
        public int RouteIndex;
        public StoryState storyState;

        string travelWait;
        public string WaitReason => !HasOrder ? null
            : EventPaused ? "Encounter in progress"
            : Paused ? pauseReason ?? "Paused"
            : travelWait;

        int lastAdvanceDist = int.MaxValue;
        int stallTicks;
        // Arrival estimate: ticks spent on the current order (rests and meals included, pauses excluded) and the route length when it started.
        int orderTicks;
        float orderStartCells = -1;
        Material cachedMat;

        [ThreadStatic]
        internal static bool IssuingCaravanJob;

        static readonly Color PlayerCaravanColor = new Color(1f, 0.863f, 0.33f);
        static readonly Texture2D JumpToTex = ContentFinder<Texture2D>.Get("UI/Commands/JumpTo", false) ?? TexButton.CenterOnPointsTex;
        static readonly Texture2D TradeTex = ContentFinder<Texture2D>.Get("UI/Commands/Trade", false) ?? TexButton.ShowWorldFeatures;
        static readonly Texture2D AttackTex = ContentFinder<Texture2D>.Get("UI/Commands/AttackSettlement", false) ?? TexCommand.Attack;
        static readonly Texture2D DisbandTex = ContentFinder<Texture2D>.Get("UI/Commands/SplitCaravan", false) ?? TexButton.CloseXSmall;

        public static IEnumerable<OpenWorldCaravan> All =>
            Find.WorldObjects?.AllWorldObjects.OfType<OpenWorldCaravan>().Where(c => !c.Destroyed) ?? Enumerable.Empty<OpenWorldCaravan>();

        public static OpenWorldCaravan ForPawn(Pawn pawn)
        {
            if (pawn == null || Find.WorldObjects == null) return null;
            var all = Find.WorldObjects.AllWorldObjects;
            for (int i = 0; i < all.Count; i++)
                if (all[i] is OpenWorldCaravan c && !c.Destroyed && c.Members.Contains(pawn)) return c;
            return null;
        }

        public static bool IsMember(Pawn pawn) => ForPawn(pawn) != null;

        public bool HasOrder => TargetCell.IsValid;
        public bool MovingNow => HasOrder && !Paused && !EventPaused && WaitReason == null;
        public Window LiveWindow => Members.FirstOrDefault(p => p != null && p.Spawned && Windows.IsWindow(p.Map))?.Map?.GetComponent<Window>();

        public override string Label => string.IsNullOrEmpty(Name) ? base.Label : Name;
        public override bool HasName => !string.IsNullOrEmpty(Name);
        public override Material Material => cachedMat ??= MaterialPool.MatFrom(def.texture, ShaderDatabase.WorldOverlayTransparentLit, PlayerCaravanColor, 3600);
        public override Color ExpandingIconColor => PlayerCaravanColor;
        public override float DrawAltitude => 0.035f;

        public override Vector3 DrawPos
        {
            get
            {
                if (TryGetGlobalCenter(out float gx, out float gz) && Tile.Valid)
                    return GlobalGrid.Current.DirectionOfCell(gx + 0.5f, gz + 0.5f) * Tile.Layer.Radius;
                return base.DrawPos;
            }
        }

        // IIncidentTarget
        PlanetTile IIncidentTarget.Tile => Tile;
        public StoryState StoryState => storyState ??= new StoryState(this);
        public GameConditionManager GameConditionManager => LiveWindow?.map?.gameConditionManager ?? Find.World.gameConditionManager;
        public IEnumerable<Pawn> PlayerPawnsForStoryteller => Members.Where(p => p != null && !p.Dead && !p.Destroyed);
        public FloatRange IncidentPointsRandomFactorRange => StorytellerUtility.CaravanPointsRandomFactorRange;
        public int ConstantRandSeed => ID ^ 0x4123;
        public float PlayerWealthForStoryteller
        {
            get
            {
                float sum = 0f;
                foreach (var p in PlayerPawnsForStoryteller)
                {
                    sum += p.MarketValue;
                    if (p.inventory != null)
                        foreach (var item in p.inventory.innerContainer)
                            sum += item.MarketValue * item.stackCount;
                }
                return sum * 0.7f;
            }
        }

        public float Visibility => CaravanVisibilityCalculator.Visibility(PlayerPawnsForStoryteller.ToList(), MovingNow);

        public static OpenWorldCaravan Create(IEnumerable<Pawn> pawns, Faction faction, PlanetTile destinationTile, string customName = null)
        {
            var list = pawns.Where(p => p != null && !p.Dead && !p.Destroyed).Distinct().ToList();
            if (list.Count == 0) return null;

            var caravan = (OpenWorldCaravan)WorldObjectMaker.MakeWorldObject(DefDatabase<WorldObjectDef>.GetNamed("OpenWorld_Caravan"));
            caravan.Members = list;
            caravan.SetFaction(faction);

            var tile = PlanetTile.Invalid;
            var lead = list.FirstOrDefault(p => p.Spawned && Windows.IsWindow(p.Map));
            if (lead != null)
            {
                var w = lead.Map.GetComponent<Window>();
                var g = w.GlobalCell(lead.Position);
                tile = new PlanetTile(GlobalGrid.Current.TileAtCell(g.x + 0.5f, g.z + 0.5f), Find.WorldGrid.Surface);
            }
            if (!tile.Valid || Find.World.Impassable(tile))
                tile = lead?.Map?.Tile ?? Find.WorldGrid.Surface.Tiles.First().tile;
            caravan.Tile = tile;
            caravan.Name = customName ?? GenerateName(list);
            Find.WorldObjects.Add(caravan);

            if (destinationTile.Valid)
                caravan.OrderByTile(destinationTile);
            return caravan;
        }

        static string GenerateName(List<Pawn> list)
        {
            var leader = list.FirstOrDefault(p => p.IsColonist) ?? list.FirstOrDefault();
            return leader != null ? $"{leader.LabelShortCap}'s caravan" : "Caravan";
        }

        internal static (float gx, float gz) TorusCentroid(IReadOnlyList<IntVec3> positions, int circ)
        {
            var first = positions[0];
            double sumX = 0, sumZ = 0;
            for (int i = 0; i < positions.Count; i++)
            {
                var g = positions[i];
                int ux = first.x + GlobalGrid.Mod(g.x - first.x + circ / 2, circ) - circ / 2;
                sumX += ux;
                sumZ += g.z;
            }
            return (Mathf.Repeat((float)(sumX / positions.Count), circ), (float)(sumZ / positions.Count));
        }

        public bool TryGetGlobalCenter(out float gx, out float gz)
        {
            gx = gz = 0f;
            var w = LiveWindow;
            if (w == null) return false;
            var spawned = Members.Where(p => p != null && p.Spawned && p.Map == w.map && !p.Dead).ToList();
            if (spawned.Count == 0) return false;
            var humans = spawned.Where(p => p.RaceProps.Humanlike).ToList();
            var group = humans.Count > 0 ? humans : spawned;
            var cells = new List<IntVec3>(group.Count);
            for (int i = 0; i < group.Count; i++) cells.Add(w.GlobalCell(group[i].Position));
            (gx, gz) = TorusCentroid(cells, GlobalGrid.Current.CircumferenceCells);
            return true;
        }

        public IntVec3 LeadGlobalCell(Window w)
        {
            var p = Members.FirstOrDefault(m => m != null && m.Spawned && m.Map == w.map && !m.Dead && !m.Downed && m.RaceProps.Humanlike)
                ?? Members.FirstOrDefault(m => m != null && m.Spawned && m.Map == w.map && !m.Dead);
            return p != null ? w.GlobalCell(p.Position) : w.GlobalCell(w.Center * 50 + new IntVec3(25, 0, 25));
        }

        public static IntVec3 CellOfTile(PlanetTile tile)
        {
            var grid = GlobalGrid.Current;
            var v = grid.CellOfTile(tile);
            int minZ = grid.SouthPoleRow * GlobalGrid.ChunkSize + 10;
            int maxZ = (grid.NorthPoleRow + 1) * GlobalGrid.ChunkSize - 10;
            int x = GlobalGrid.Mod(Mathf.RoundToInt(v.x), grid.CircumferenceCells);
            int z = Mathf.Clamp(Mathf.RoundToInt(v.y), minZ, maxZ);
            return new IntVec3(x, 0, z);
        }

        public void OrderByTile(PlanetTile tile)
        {
            if (!tile.Valid || tile.Layer != Find.WorldGrid.Surface) return;
            var settlement = Find.WorldObjects.SettlementAt(tile);
            if (settlement != null && settlement.Faction != Faction.OfPlayer)
            {
                var kind = settlement.Faction.HostileTo(Faction.OfPlayer)
                    ? CaravanArrivalKind.AttackSettlement
                    : (settlement.CanTradeNow && FindNegotiator(settlement) != null
                        ? CaravanArrivalKind.Trade
                        : CaravanArrivalKind.VisitSettlement);
                OrderToSettlement(settlement, kind);
                return;
            }
            OrderToTile(tile, CaravanArrivalKind.Travel, null);
        }

        public void OrderToSettlement(Settlement settlement, CaravanArrivalKind kind)
        {
            if (settlement == null || settlement.Destroyed) return;
            Destinations.Current.Ensure();
            var dest = Destinations.Current.Entries.FirstOrDefault(d => d.Settlement == settlement);
            var targetChunk = dest != null ? dest.Arrival : Destinations.Address(settlement.Tile);
            var cell = targetChunk * GlobalGrid.ChunkSize + new IntVec3(25, 0, 25);
            OrderToCell(settlement.Tile, cell, kind, settlement);
        }

        public void OrderToTile(PlanetTile tile, CaravanArrivalKind kind = CaravanArrivalKind.Travel, Settlement settlement = null)
        {
            if (!tile.Valid || tile.Layer != Find.WorldGrid.Surface) return;
            if (Find.World.Impassable(tile) && settlement == null)
            {
                Messages.Message("MessageCantAddWaypointBecauseImpassable".Translate(), MessageTypeDefOf.RejectInput, false);
                return;
            }
            OrderToCell(tile, CellOfTile(tile), kind, settlement);
        }

        public void OrderToCell(PlanetTile tile, IntVec3 globalCell, CaravanArrivalKind kind, Settlement settlement)
        {
            DestinationTile = tile;
            TargetCell = ClampToWalkablePolar(globalCell);
            ArrivalKind = kind;
            TargetSettlement = settlement;
            Paused = false;
            travelWait = null;
            lastAdvanceDist = int.MaxValue;
            stallTicks = 0;
            orderTicks = 0; orderStartCells = -1;
            RebuildRoute();
        }

        void OrderHome()
        {
            var ui = WorldMapUi.Current;
            ui.Refresh(true);
            var home = ui.Base?.Target() ?? Destinations.Current.Entries.FirstOrDefault(d => d.Landing);
            if (home == null)
            {
                Messages.Message("No player base or landing site to return to.", MessageTypeDefOf.RejectInput, false);
                return;
            }

            var chunk = home.Arrival;
            var grid = GlobalGrid.Current;
            var tile = new PlanetTile(grid.TileAtChunk(chunk.x, chunk.z), Find.WorldGrid.Surface);
            StopMemberMarchJobs();
            OrderToCell(tile, chunk * GlobalGrid.ChunkSize + new IntVec3(25, 0, 25), CaravanArrivalKind.ReturnHome, null);
        }

        internal static IntVec3 ClampToWalkablePolar(IntVec3 globalCell, int circCells, int southPoleRow, int northPoleRow)
        {
            int minZ = southPoleRow * GlobalGrid.ChunkSize + 10;
            int maxZ = (northPoleRow + 1) * GlobalGrid.ChunkSize - 10;
            return new IntVec3(GlobalGrid.Mod(globalCell.x, circCells), 0, Mathf.Clamp(globalCell.z, minZ, maxZ));
        }

        static IntVec3 ClampToWalkablePolar(IntVec3 globalCell)
        {
            var grid = GlobalGrid.Current;
            return ClampToWalkablePolar(globalCell, grid.CircumferenceCells, grid.SouthPoleRow, grid.NorthPoleRow);
        }

        public void ClearOrder()
        {
            DestinationTile = PlanetTile.Invalid;
            TargetCell = IntVec3.Invalid;
            ArrivalKind = CaravanArrivalKind.None;
            TargetSettlement = null;
            RouteTiles.Clear();
            RouteIndex = 0;
            travelWait = null;
            lastAdvanceDist = int.MaxValue;
            stallTicks = 0;
            orderTicks = 0; orderStartCells = -1;
        }

        static float Distance(IntVec3 a, IntVec3 b)
        {
            int circ = GlobalGrid.Current.CircumferenceCells;
            int dx = GlobalGrid.Mod(b.x - a.x + circ / 2, circ) - circ / 2, dz = b.z - a.z;
            return Mathf.Sqrt((float)dx * dx + (float)dz * dz);
        }

        static float RouteCells(IntVec3 from, IEnumerable<PlanetTile> route, IntVec3 goal)
        {
            float cells = 0; var prev = from;
            foreach (var tile in route) { var c = CellOfTile(tile); cells += Distance(prev, c); prev = c; }
            return cells + Distance(prev, goal);
        }

        IntVec3 Here => LiveWindow is Window w ? LeadGlobalCell(w) : CellOfTile(Tile);

        internal static float ArriveStopCells(bool settlement) => settlement ? 24f : 18f;
        internal static float RemainingArrivalCells(float routeCells, bool settlement)
            => Mathf.Max(1f, routeCells - ArriveStopCells(settlement));

        public float RemainingCells => HasOrder
            ? RemainingArrivalCells(RouteCells(Here, RouteTiles.Skip(RouteIndex), TargetCell), TargetSettlement != null)
            : 0;

        /// <summary>Game ticks to walk this many cells: the order's measured pace once it has one, else the slowest walker's speed.</summary>
        public int EstimateTicks(float cells)
        {
            float progress = orderStartCells - RemainingCells;
            if (orderStartCells >= 0 && orderTicks >= 2 * GenDate.TicksPerHour && progress >= 20) return Mathf.RoundToInt(cells * orderTicks / progress);
            var walkers = Members.Where(p => p != null && !p.Dead).ToList();
            if (walkers.Count == 0) return 0;
            // Detours around obstacles cost about a third more; vanilla caravans rest from 22:00 to 06:00.
            float ticksPerCell = walkers.Max(p => p.TicksPerMoveCardinal) * 1.3f;
            float awake = IgnoreNightRest ? 1f : (CaravanNightRestUtility.RestStartHour - CaravanNightRestUtility.WakeUpHour) / 24f;
            return Mathf.RoundToInt(cells * ticksPerCell / awake);
        }

        internal string EstimateTo(PlanetTile tile)
        {
            if (!Tile.Valid || tile == Tile) return null;
            using var path = Tile.Layer.Pather.FindPath(Tile, tile, null);
            if (!path.Found) return null;
            var route = Enumerable.Range(0, path.NodesLeftCount).Select(i => path.Peek(i)).ToList();
            float stop = ArriveStopCells(Find.WorldObjects.SettlementAt(tile) != null);
            return "about " + EstimateTicks(Mathf.Max(1f, RouteCells(Here, route, CellOfTile(tile)) - stop)).ToStringTicksToPeriod();
        }

        // Count food the people can eat, including supplies carried by pack animals.
        // Split shared stacks in proportion to consumption so they are only counted once.
        internal float? CarriedFoodDays()
        {
            var eaters = Members.Where(p => p != null && !p.Dead && !p.Destroyed && p.RaceProps.Humanlike && p.needs?.food != null)
                .Select(p => (Pawn: p, PerDay: p.needs.food.FoodFallPerTickAssumingCategory(HungerCategory.Fed) * GenDate.TicksPerDay))
                .Where(e => e.PerDay > 0f).ToList();
            if (eaters.Count == 0) return null;

            var days = new float[eaters.Count];
            var nutrition = new float[eaters.Count];
            foreach (var member in Members)
            {
                if (member == null || member.Dead || member.Destroyed || member.inventory == null) continue;
                foreach (var food in member.inventory.innerContainer)
                {
                    if (!food.def.IsNutritionGivingIngestible) continue;
                    float demand = 0f;
                    for (int i = 0; i < eaters.Count; i++)
                    {
                        var pawn = eaters[i].Pawn;
                        nutrition[i] = FoodUtility.WillEat(pawn, food)
                            ? Mathf.Min(FoodUtility.NutritionForEater(pawn, food), pawn.needs.food.NutritionBetweenHungryAndFed)
                            : 0f;
                        if (nutrition[i] > 0f) demand += eaters[i].PerDay / nutrition[i];
                    }
                    if (demand == 0f) continue;
                    for (int i = 0; i < eaters.Count; i++)
                        if (nutrition[i] > 0f) days[i] += food.stackCount / demand;
                }
            }
            return days.Min();
        }

        void RebuildRoute()
        {
            RouteTiles.Clear();
            RouteIndex = 0;
            if (!Tile.Valid || !DestinationTile.Valid || Tile == DestinationTile) return;
            using var path = Tile.Layer.Pather.FindPath(Tile, DestinationTile, null);
            if (!path.Found || path.NodesLeftCount == 0) return;
            for (int i = 0; i < path.NodesLeftCount; i++)
                RouteTiles.Add(path.Peek(i));
            if (RouteTiles.Count > 0 && RouteTiles[0] == Tile) RouteIndex = 1;
        }

        public Pawn FindNegotiator(Settlement settlement = null)
        {
            var pawns = Members.Where(p => p != null && p.Spawned && !p.Dead && !p.Downed && CaravanUtility.IsOwner(p, Faction.OfPlayer)).ToList();
            Pawn best = null;
            float bestStat = -1f;
            foreach (var p in pawns)
            {
                if (p.skills?.GetSkill(SkillDefOf.Social)?.TotallyDisabled == true) continue;
                if (settlement?.TraderKind?.permitRequiredForTrading != null &&
                    p.royalty?.HasPermit(settlement.TraderKind.permitRequiredForTrading, settlement.Faction) != true) continue;
                float val = p.GetStatValue(StatDefOf.TradePriceImprovement);
                if (val > bestStat) { bestStat = val; best = p; }
            }
            return best;
        }

        public Settlement NearbySettlement()
        {
            var w = LiveWindow;
            if (w == null) return null;
            Destinations.Current.Ensure();
            var leadChunk = Windows.Chunk(w, Members.FirstOrDefault(p => p != null && p.Spawned && p.Map == w.map) ?? w.Group.FirstOrDefault());
            foreach (var d in Destinations.Current.Entries)
            {
                if (d.Settlement == null || d.Settlement.Destroyed || d.Settlement.Faction == Faction.OfPlayer) continue;
                if (Windows.Distance(leadChunk, d.Chunk) <= 2) return d.Settlement;
            }
            return null;
        }

        public bool AwayFromHome()
        {
            var w = LiveWindow;
            if (w == null) return false;
            return !w.Group.Any(p => !Members.Contains(p));
        }

        public bool HasActiveThreat()
        {
            var w = LiveWindow;
            if (w == null) return false;
            foreach (var target in w.map.attackTargetsCache.TargetsHostileToFaction(Faction.OfPlayer))
            {
                if (!GenHostility.IsActiveThreatToPlayer(target)) continue;
                var pos = target.Thing.Position;
                if (Members.Any(m => m != null && m.Spawned && m.Map == w.map && m.Position.DistanceToSquared(pos) <= 65 * 65))
                    return true;
            }
            return false;
        }

        public bool CanFireCaravanIncident =>
            !Destroyed && LiveWindow != null && !LiveWindow.Building && !LiveWindow.Transferring &&
            HasOrder && !Paused && !EventPaused && AwayFromHome() && !HasActiveThreat() &&
            Members.Any(p => p != null && p.Spawned && !p.Dead && CaravanUtility.IsOwner(p, Faction.OfPlayer));

        public void Disband(bool silent = false)
        {
            StopMemberMarchJobs();
            ClearOrder();
            if (!silent) Messages.Message($"{LabelCap} disbanded.", MessageTypeDefOf.TaskCompletion, false);
            if (!Destroyed) Destroy();
        }

        void StopMemberMarchJobs(Pawn except = null)
        {
            foreach (var p in Members)
                if (p != except && p != null && p.Spawned && !p.Dead && p.CurJobDef == JobDefOf.Goto && !p.Drafted)
                    p.jobs?.EndCurrentJob(JobCondition.InterruptForced);
        }

        internal void PauseMarch(string reason, Pawn manualOrderPawn = null)
        {
            paused = true;
            pauseReason = reason;
            travelWait = null;
            StopMemberMarchJobs(manualOrderPawn);
        }

        protected override void TickInterval(int delta)
        {
            base.TickInterval(delta);
            var lost = Members.FirstOrDefault(p => p != null && (p.Destroyed || p.Dead));
            Members.RemoveAll(p => p == null || p.Destroyed || p.Dead);
            if (lost != null && HasOrder && Members.Count > 0)
            {
                PauseMarch($"{lost.LabelShortCap} lost. Check dropped cargo and food, then resume");
                Messages.Message($"{LabelCap} stopped after losing {lost.LabelShortCap}. Check supplies before resuming.", this, MessageTypeDefOf.CautionInput, false);
            }
            if (!Members.Any(p => CaravanUtility.IsOwner(p, Faction.OfPlayer)))
            {
                Destroy();
                return;
            }

            var w = LiveWindow;
            if (w == null || w.Building || w.Transferring || Loading.ForWindow(w))
            {
                travelWait = w == null ? "Waiting for caravan members to return to the map" : "Waiting for terrain to load";
                return;
            }

            if (TryGetGlobalCenter(out float gx, out float gz))
            {
                var nextTile = new PlanetTile(GlobalGrid.Current.TileAtCell(gx + 0.5f, gz + 0.5f), Find.WorldGrid.Surface);
                if (nextTile.Valid && nextTile != Tile) Tile = nextTile;
            }

            if (!HasOrder)
            {
                // If an idle caravan rejoined home base with non-caravan colonists, disband cleanly.
                if (!EventPaused && w.Group.Any(p => !Members.Contains(p)))
                    Disband(silent: true);
                return;
            }

            if (TargetSettlement != null && TargetSettlement.Destroyed &&
                (ArrivalKind == CaravanArrivalKind.Trade || ArrivalKind == CaravanArrivalKind.OfferGifts ||
                 ArrivalKind == CaravanArrivalKind.VisitSettlement || ArrivalKind == CaravanArrivalKind.AttackSettlement))
            {
                Messages.Message("MessageCaravanArrivalActionNoLongerValid".Translate(Label).CapitalizeFirst(), this, MessageTypeDefOf.NegativeEvent);
                StopMemberMarchJobs();
                ClearOrder();
                return;
            }

            if (Paused || EventPaused) return;

            if (Members.Any(p => p.Spawned && p.Drafted))
            {
                PauseMarch("Member drafted");
                return;
            }

            if (HasActiveThreat())
            {
                PauseMarch("Hostiles nearby");
                Messages.Message($"{LabelCap} paused: hostiles nearby.", this, MessageTypeDefOf.ThreatSmall, false);
                return;
            }

            if (Members.Any(p => p.Spawned && p.Downed))
            {
                WaitFor("Member downed");
                return;
            }

            if (Members.Any(p => p.Spawned && p.InMentalState))
            {
                WaitFor("Member having a mental break");
                return;
            }

            if (orderStartCells < 0) orderStartCells = RemainingCells;
            orderTicks += delta;
            var leadGlobal = LeadGlobalCell(w);
            int distToGoal = GlobalDistance(leadGlobal, TargetCell);

            // Check arrival first (allow night rest override during final approach <= 50 cells).
            if (HasArrived(w, leadGlobal, distToGoal))
            {
                Arrive(w);
                return;
            }

            if (!IgnoreNightRest && distToGoal > 50 && Members.Any(p => p.needs?.rest != null) && CaravanNightRestUtility.RestingNowAt(Tile))
            {
                WaitFor("Resting for the night");
                return;
            }

            var needs = WaitForNeeds(w);
            if (needs != null)
            {
                WaitFor(needs);
                return;
            }

            travelWait = null;
            StepMarch(w, leadGlobal, distToGoal);
        }

        void WaitFor(string reason)
        {
            travelWait = reason;
            StopMemberMarchJobs();
        }

        static int GlobalDistance(IntVec3 a, IntVec3 b)
        {
            int circ = GlobalGrid.Current.CircumferenceCells;
            int dx = GlobalGrid.Mod(b.x - a.x + circ / 2, circ) - circ / 2;
            int dz = b.z - a.z;
            return Math.Abs(dx) + Math.Abs(dz);
        }

        bool HasArrived(Window w, IntVec3 leadGlobal, int distToGoal)
        {
            if (TargetSettlement != null)
            {
                var leadChunk = new IntVec3(GlobalGrid.FloorDiv(leadGlobal.x, 50), 0, GlobalGrid.FloorDiv(leadGlobal.z, 50));
                var targetChunk = new IntVec3(GlobalGrid.FloorDiv(TargetCell.x, 50), 0, GlobalGrid.FloorDiv(TargetCell.z, 50));
                if (Windows.Distance(leadChunk, targetChunk) == 0 && distToGoal <= 24) return true;
                var settleChunk = Destinations.Address(TargetSettlement.Tile);
                if (Windows.Distance(leadChunk, settleChunk) <= 1 && distToGoal <= 30) return true;
                return false;
            }
            return distToGoal <= 18;
        }

        void Arrive(Window w)
        {
            var settlement = TargetSettlement;
            var kind = ArrivalKind;
            var destination = DestinationLabel;
            StopMemberMarchJobs();
            ClearOrder();

            if (settlement != null && !settlement.Destroyed)
            {
                switch (kind)
                {
                    case CaravanArrivalKind.Trade:
                    case CaravanArrivalKind.OfferGifts:
                    {
                        bool giftsOnly = kind == CaravanArrivalKind.OfferGifts;
                        var negotiator = FindNegotiator(settlement);
                        if (negotiator != null && settlement.CanTradeNow)
                        {
                            Messages.Message($"{LabelCap} arrived at {destination}.", negotiator, MessageTypeDefOf.TaskCompletion);
                            ExpeditionMetrics.Active?.Mark("tradeArrival");
                            // Selecting the world object opens the planet renderer behind the trade dialog.
                            CameraJumper.TryJumpAndSelect(negotiator);
                            Find.WindowStack.Add(new Dialog_Trade(negotiator, settlement, giftsOnly));
                            if (!giftsOnly)
                                PawnRelationUtility.Notify_PawnsSeenByPlayer_Letter_Send(settlement.Goods.OfType<Pawn>(), "LetterRelatedPawnsTradingWithSettlement".Translate(Faction.OfPlayer.def.pawnsPlural), LetterDefOf.NeutralEvent);
                        }
                        else
                        {
                            Messages.Message($"{LabelCap} arrived at {settlement.Label}, but cannot trade.", this, MessageTypeDefOf.NeutralEvent);
                        }
                        return;
                    }
                    case CaravanArrivalKind.VisitSettlement:
                        Find.LetterStack.ReceiveLetter("LetterLabelCaravanEnteredMap".Translate(settlement), "LetterCaravanEnteredMap".Translate(Label, settlement).CapitalizeFirst(), LetterDefOf.NeutralEvent, Members.Where(p => p.Spawned).ToList());
                        return;
                    case CaravanArrivalKind.AttackSettlement:
                    {
                        TaggedString text = "LetterCaravanEnteredEnemyBase".Translate(Label, settlement.Label.ApplyTag(TagType.Settlement, settlement.Faction.GetUniqueLoadID())).CapitalizeFirst();
                        SettlementUtility.AffectRelationsOnAttacked(settlement, ref text);
                        Find.LetterStack.ReceiveLetter("LetterLabelCaravanEnteredEnemyBase".Translate(), text, LetterDefOf.NeutralEvent, Members.Where(p => p.Spawned).ToList(), settlement.Faction);
                        foreach (var p in Members)
                            if (p.Spawned && p.IsColonist && p.drafter != null && !p.InMentalState)
                                p.drafter.Drafted = true;
                        return;
                    }
                }
            }

            var leader = Members.FirstOrDefault(p => p.Spawned && p.IsColonist) ?? Members.FirstOrDefault(p => p.Spawned);
            if (kind == CaravanArrivalKind.ReturnHome)
            {
                Messages.Message($"{LabelCap} returned home.", leader, MessageTypeDefOf.TaskCompletion);
                Disband(silent: true);
            }
            else
            {
                Messages.Message($"{LabelCap} arrived at {destination}.", leader, MessageTypeDefOf.TaskCompletion);
                if (w.Group.Any(p => !Members.Contains(p))) Disband(silent: true);
            }
        }

        string WaitForNeeds(Window w)
        {
            // Share pack-animal food with hungry colonists who lack food in personal inventory.
            foreach (var p in Members)
            {
                if (!p.Spawned || p.Map != w.map || !p.RaceProps.Humanlike || p.needs?.food == null) continue;
                if (p.needs.food.CurLevelPercentage >= 0.30f) continue;
                if (HasEdibleInInventory(p, p)) continue;
                var taken = TakeEdibleFor(p);
                if (taken != null) p.inventory?.innerContainer?.TryAddOrTransfer(taken, 1);
            }

            foreach (var p in Members)
            {
                if (!p.Spawned || p.Map != w.map) continue;
                if (p.CurJobDef == JobDefOf.Ingest) return "Eating";
                if (p.CurJobDef == JobDefOf.TendPatient) return "Tending injuries";
                if (p.CurJobDef == JobDefOf.LayDown && p.needs?.rest != null && p.needs.rest.CurLevelPercentage < 0.85f) return "Resting";
                if (p.needs?.rest != null && p.needs.rest.CurLevelPercentage < 0.22f) return "Member exhausted";
                if (p.RaceProps.Humanlike && p.needs?.food != null && p.needs.food.CurLevelPercentage < 0.26f && HasAnyCaravanFoodFor(p))
                    return "Waiting for a member to eat";
            }
            return null;
        }

        bool HasAnyCaravanFoodFor(Pawn eater) => Members.Any(m => m != null && m.Spawned && HasEdibleInInventory(m, eater));

        static bool HasEdibleInInventory(Pawn holder, Pawn eater)
        {
            if (holder.inventory == null) return false;
            foreach (var t in holder.inventory.innerContainer)
                if (t.def.IsNutritionGivingIngestible && FoodUtility.WillEat(eater, t)) return true;
            return false;
        }

        Thing TakeEdibleFor(Pawn eater)
        {
            foreach (var m in Members)
            {
                if (m == null || m == eater || !m.Spawned || m.inventory == null) continue;
                foreach (var t in m.inventory.innerContainer.ToList())
                {
                    if (t.def.IsNutritionGivingIngestible && FoodUtility.WillEat(eater, t))
                        return t.SplitOff(1);
                }
            }
            return null;
        }

        void StepMarch(Window w, IntVec3 leadGlobal, int distToGoal)
        {
            // Advance WorldPath waypoints as we pass them.
            while (RouteIndex < RouteTiles.Count)
            {
                var wpCell = CellOfTile(RouteTiles[RouteIndex]);
                if (GlobalDistance(leadGlobal, wpCell) <= 35 || Tile == RouteTiles[RouteIndex])
                    RouteIndex++;
                else
                    break;
            }

            var waypoint = RouteIndex < RouteTiles.Count ? CellOfTile(RouteTiles[RouteIndex]) : TargetCell;
            int circ = GlobalGrid.Current.CircumferenceCells;
            int dx = GlobalGrid.Mod(waypoint.x - leadGlobal.x + circ / 2, circ) - circ / 2;
            int dz = waypoint.z - leadGlobal.z;
            float len = Mathf.Sqrt((float)dx * dx + (float)dz * dz);
            if (len < 1f) return;

            float ux = dx / len, uz = dz / len;
            float px = -uz, pz = ux;
            var reference = Members.FirstOrDefault(p => p != null && p.Spawned && p.Map == w.map && !p.Downed && !p.InMentalState);
            if (reference == null) return;

            IntVec3 stepLocal = IntVec3.Invalid;
            foreach (int step in new[] { 35, 25, 15, 8, 3 })
            {
                int clamped = Math.Min(step, Mathf.CeilToInt(len));
                foreach (int side in new[] { 0, 10, -10, 20, -20, 30, -30, 45, -45 })
                {
                    var g = new IntVec3(
                        GlobalGrid.Mod(leadGlobal.x + Mathf.RoundToInt(ux * clamped + px * side), circ),
                        0,
                        leadGlobal.z + Mathf.RoundToInt(uz * clamped + pz * side));
                    int gcx = GlobalGrid.FloorDiv(g.x, 50), gcz = GlobalGrid.FloorDiv(g.z, 50);
                    int wx = w.OriginX + GlobalGrid.Mod(gcx - w.OriginX, GlobalGrid.Current.CircumferenceChunks);
                    if (!w.Owns(wx, gcz) || w.Pending.Contains(w.SlotIndex(wx, gcz))) continue;
                    var c = w.LocalCell(new IntVec3(wx * 50 + GlobalGrid.Mod(g.x, 50), 0, g.z));
                    if (c.InBounds(w.map) && c.Standable(w.map) && reference.CanReach(c, PathEndMode.OnCell, Danger.Deadly))
                    {
                        stepLocal = c;
                        break;
                    }
                }
                if (stepLocal.IsValid) break;
            }

            if (!stepLocal.IsValid)
            {
                if (Loading.ForWindow(w) || w.Transferring) return;
                stallTicks = distToGoal < lastAdvanceDist ? 0 : stallTicks + 1;
                lastAdvanceDist = distToGoal;
                travelWait = "Looking for a walkable path";
                if (stallTicks > 8)
                {
                    PauseMarch("Path blocked");
                    Messages.Message($"{LabelCap} paused: path blocked.", this, MessageTypeDefOf.RejectInput, false);
                }
                return;
            }

            if (distToGoal < lastAdvanceDist)
            {
                lastAdvanceDist = distToGoal;
                stallTicks = 0;
            }

            var used = new HashSet<IntVec3>();
            foreach (var p in Members)
            {
                if (p == null || !p.Spawned || p.Map != w.map || p.Dead || p.Downed || p.InMentalState || p.Drafted) continue;
                if (p.pather.Moving && p.CurJobDef == JobDefOf.Goto) continue;

                // Keep stragglers catching up toward the group if spread out.
                var target = stepLocal;
                if (GlobalDistance(w.GlobalCell(p.Position), leadGlobal) > 20 && reference.Position.Standable(w.map) && p.CanReach(reference.Position, PathEndMode.OnCell, Danger.Deadly))
                    target = reference.Position;

                var dest = RCellFinder.BestOrderedGotoDestNear(target, p, c =>
                    !used.Contains(c) && (!ModsConfig.BiotechActive || !p.IsColonyMech || MechanitorUtility.InMechanitorCommandRange(p, c)));
                if (!dest.IsValid || !p.CanReach(dest, PathEndMode.OnCell, Danger.Deadly)) continue;
                used.Add(dest);

                var job = JobMaker.MakeJob(JobDefOf.Goto, dest);
                job.locomotionUrgency = LocomotionUrgency.Jog;
                IssuingCaravanJob = true;
                try { p.jobs.TryTakeOrderedJob(job, JobTag.Misc); }
                finally { IssuingCaravanJob = false; }
            }
        }

        public override void DrawExtraSelectionOverlays()
        {
            base.DrawExtraSelectionOverlays();
            if (!HasOrder || !Tile.Valid) return;
            var grid = Find.WorldGrid;
            const float lift = 0.08f;
            var prev = DrawPos;
            prev += prev.normalized * lift;
            for (int i = RouteIndex; i < RouteTiles.Count; i++)
            {
                var next = grid.GetTileCenter(RouteTiles[i]);
                next += next.normalized * lift;
                GenDraw.DrawWorldLineBetween(prev, next);
                prev = next;
            }
            var goal = GlobalGrid.Current.DirectionOfCell(TargetCell.x + 0.5f, TargetCell.z + 0.5f) * Tile.Layer.Radius;
            goal += goal.normalized * lift;
            if ((prev - goal).sqrMagnitude > 0.005f)
                GenDraw.DrawWorldLineBetween(prev, goal);
        }

        internal string RecoveryHint()
        {
            if (EventPaused) return "Resolve the encounter to continue.";
            var patient = Members.FirstOrDefault(p => p.Spawned && p.Downed);
            if (patient != null) return $"Tend {patient.LabelShortCap}. Wait until they can walk.";
            var distressed = Members.FirstOrDefault(p => p.Spawned && p.InMentalState);
            if (distressed != null) return $"Wait for {distressed.LabelShortCap} to recover.";
            return WaitReason switch
            {
                "Path blocked" => "Right-click a reachable waypoint or choose Return home.",
                "Member drafted" => "Undraft the group, then resume.",
                "Hostiles nearby" => "Deal with nearby enemies, then resume.",
                _ => null
            };
        }

        string DestinationLabel => ArrivalKind == CaravanArrivalKind.ReturnHome ? "home"
            : TargetSettlement?.Label ?? (DestinationTile.Valid ? Find.WorldGrid[DestinationTile].PrimaryBiome.LabelCap.ToString() : "the destination");

        public override string GetInspectString()
        {
            var sb = new StringBuilder();
            string baseStr = base.GetInspectString();
            if (!string.IsNullOrEmpty(baseStr)) sb.AppendLine(baseStr);

            if (HasOrder)
            {
                sb.AppendLine(WaitReason is string reason ? $"Stopped en route to {DestinationLabel} ({reason})" : $"Travelling to {DestinationLabel}");
                if (WaitReason != null && RecoveryHint() is string hint) sb.AppendLine(hint);
                int etaTicks = EstimateTicks(RemainingCells);
                sb.AppendLine((Paused || EventPaused ? "Travel after resuming: about " : "Arrives in about ") + etaTicks.ToStringTicksToPeriod());
                if (CarriedFoodDays() is float foodDays)
                {
                    string shortage = foodDays * GenDate.TicksPerDay < etaTicks ? " (short of journey)" : "";
                    sb.AppendLine($"Carried food for people: {foodDays:0.0} days{shortage}");
                }
            }
            else
            {
                var nearby = NearbySettlement();
                sb.AppendLine(nearby != null ? $"Waiting near {nearby.Label}" : "Waiting for orders");
            }

            int colonists = Members.Count(p => p != null && !p.Dead && p.RaceProps.Humanlike);
            int animals = Members.Count(p => p != null && !p.Dead && p.IsAnimal);
            sb.Append($"Members: {colonists} {(colonists == 1 ? "person" : "people")}");
            if (animals > 0) sb.Append($", {animals} {(animals == 1 ? "animal" : "animals")}");
            float mass = MassUsage, cap = MassCapacity;
            sb.AppendLine();
            sb.Append($"Cargo: {mass:F0} / {cap:F0} kg");
            return sb.ToString().TrimEnd();
        }

        public float MassUsage => CollectionsMassCalculator.MassUsage(Members.Where(p => p != null && !p.Dead).ToList(), IgnorePawnsInventoryMode.IgnoreIfAssignedToUnload);
        public float MassCapacity => CollectionsMassCalculator.Capacity(Members.Where(p => p != null && !p.Dead).ToList());

        public override IEnumerable<Gizmo> GetGizmos()
        {
            foreach (var g in base.GetGizmos()) yield return g;

            yield return new Command_Action
            {
                defaultLabel = "Jump to caravan",
                defaultDesc = "Zoom the camera to this caravan on the map.",
                icon = JumpToTex,
                action = () =>
                {
                    var p = Members.FirstOrDefault(m => m != null && m.Spawned);
                    if (p != null) CameraJumper.TryJumpAndSelect(p);
                }
            };

            if (HasOrder)
            {
                yield return new Command_Toggle
                {
                    defaultLabel = "CommandPauseCaravan".Translate(),
                    defaultDesc = "Pause or resume this caravan's movement.",
                    icon = TexCommand.PauseCaravan,
                    hotKey = KeyBindingDefOf.Misc1,
                    isActive = () => Paused,
                    toggleAction = () =>
                    {
                        if (Paused)
                        {
                            Paused = false;
                            lastAdvanceDist = int.MaxValue;
                            stallTicks = 0;
                        }
                        else PauseMarch("Paused by player");
                    }
                };
            }

            yield return new Command_Action
            {
                defaultLabel = "Set destination",
                defaultDesc = "Choose a destination tile or settlement on the world map.",
                icon = TexButton.ShowWorldFeatures,
                action = () =>
                {
                    // The label is drawn every frame: path once per hovered tile.
                    var etaTile = PlanetTile.Invalid; string eta = null;
                    string Eta(PlanetTile tile)
                    {
                        if (tile != etaTile) { etaTile = tile; eta = EstimateTo(tile); }
                        return eta == null ? "" : " (" + eta + ")";
                    }
                    Find.WorldTargeter.BeginTargeting(
                        target =>
                        {
                            if (target.WorldObject is Settlement s && s.Faction != Faction.OfPlayer)
                            {
                                OrderByTile(s.Tile);
                                return true;
                            }
                            if (target.Tile.Valid && target.Tile.Layer == Find.WorldGrid.Surface && !Find.World.Impassable(target.Tile))
                            {
                                OrderByTile(target.Tile);
                                return true;
                            }
                            return false;
                        },
                        true, TexButton.ShowWorldFeatures,
                        extraLabelGetter: target =>
                        {
                            if (target.WorldObject is Settlement s && s.Faction != Faction.OfPlayer) return "Travel to " + s.Label + Eta(s.Tile);
                            if (!target.Tile.Valid || Find.World.Impassable(target.Tile)) return "Impassable";
                            return "Travel here" + Eta(target.Tile);
                        },
                        canSelectTarget: target => target.Tile.Valid && (!Find.World.Impassable(target.Tile) || target.WorldObject is Settlement),
                        showCancelButton: true);
                }
            };

            yield return new Command_Action
            {
                defaultLabel = "Return home",
                defaultDesc = "Walk back to the player base, or to the landing site if no base has been built.",
                icon = TexButton.AutoHomeArea,
                action = OrderHome
            };

            var nearby = NearbySettlement();
            if (nearby != null)
            {
                if (!nearby.Faction.HostileTo(Faction.OfPlayer) && nearby.CanTradeNow)
                {
                    var neg = FindNegotiator(nearby);
                    var cmd = new Command_Action
                    {
                        defaultLabel = "CommandTrade".Translate(),
                        defaultDesc = "CommandTradeDesc".Translate(),
                        icon = TradeTex,
                        action = () =>
                        {
                            if (neg != null)
                            {
                                Find.WindowStack.Add(new Dialog_Trade(neg, nearby));
                                PawnRelationUtility.Notify_PawnsSeenByPlayer_Letter_Send(nearby.Goods.OfType<Pawn>(), "LetterRelatedPawnsTradingWithSettlement".Translate(Faction.OfPlayer.def.pawnsPlural), LetterDefOf.NeutralEvent);
                            }
                        }
                    };
                    if (neg == null) cmd.Disable("CommandTradeFailNoNegotiator".Translate());
                    yield return cmd;
                }
                else if (nearby.Faction.HostileTo(Faction.OfPlayer) && !nearby.Faction.def.permanentEnemy && nearby.CanTradeNow)
                {
                    var neg = FindNegotiator(nearby);
                    if (neg != null)
                    {
                        yield return new Command_Action
                        {
                            defaultLabel = "OfferGifts".Translate(),
                            defaultDesc = "Offer gifts to improve relations.",
                            icon = TradeTex,
                            action = () => Find.WindowStack.Add(new Dialog_Trade(neg, nearby, giftsOnly: true))
                        };
                    }
                }
            }

            yield return new Command_Action
            {
                defaultLabel = "Disband caravan",
                defaultDesc = "Disband this caravan, leaving its members on the map under manual control.",
                icon = DisbandTex,
                action = () => Disband()
            };
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref Name, "name");
            Scribe_Collections.Look(ref Members, "members", LookMode.Reference);
            Scribe_Values.Look(ref DestinationTile, "destinationTile", PlanetTile.Invalid);
            Scribe_Values.Look(ref TargetCell, "targetCell", IntVec3.Invalid);
            Scribe_Values.Look(ref ArrivalKind, "arrivalKind", CaravanArrivalKind.None);
            Scribe_References.Look(ref TargetSettlement, "targetSettlement");
            Scribe_Values.Look(ref paused, "paused");
            Scribe_Values.Look(ref pauseReason, "pauseReason");
            Scribe_Values.Look(ref eventPaused, "eventPaused");
            Scribe_Values.Look(ref IgnoreNightRest, "ignoreNightRest");
            Scribe_Collections.Look(ref RouteTiles, "routeTiles", LookMode.Value);
            Scribe_Values.Look(ref RouteIndex, "routeIndex");
            Scribe_Deep.Look(ref storyState, "storyState", this);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                Members ??= new List<Pawn>();
                Members.RemoveAll(p => p == null || p.Destroyed || p.Dead);
                RouteTiles ??= new List<PlanetTile>();
            }
        }
    }
}
