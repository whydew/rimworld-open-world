using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace OpenWorld
{
    /// <summary>
    /// The player orders Open World adds. UI code calls these instead of the order itself: in a Multiplayer
    /// session, Multiplayer sends the call to every peer and runs it there in the same tick. Alone, it just runs.
    /// Arguments are ids and values every peer resolves the same way. A <see cref="Map"/> argument runs the order on that
    /// map's timeline.
    /// </summary>
    [StaticConstructorOnStartup]
    public static class MpSync
    {
        static MpSync() { if (MP.enabled) MP.RegisterAll(); }

        /// <summary>Walks drafted <paramref name="pawns"/> toward a global cell, past the window's edge.</summary>
        public static void Walk(Map map, List<Pawn> pawns, IntVec3 globalTarget) => WalkTo(map, pawns, globalTarget.x, globalTarget.z);

        // Multiplayer syncs an IntVec3 as three shorts; global cells are larger, so they go as ints.
        [SyncMethod, MethodImpl(MethodImplOptions.NoInlining)]
        static void WalkTo(Map map, List<Pawn> pawns, int globalX, int globalZ) =>
            map?.GetComponent<Window>()?.WalkToGlobal(pawns, new IntVec3(globalX, 0, globalZ));

        /// <summary>Fast travels a window's group to the destination at <paramref name="destination"/> in <see cref="Destinations"/>.</summary>
        [SyncMethod, MethodImpl(MethodImplOptions.NoInlining)]
        public static void FastTravel(Map map, int destination)
        {
            var w = map?.GetComponent<Window>();
            var entries = Destinations.Current.Entries;
            if (w == null || destination < 0 || destination >= entries.Count) return;
            var d = entries[destination];
            string refusal = OpenWorld.FastTravel.Refusal(w, d);
            if (refusal != null) { Messages.Message(refusal, MessageTypeDefOf.RejectInput, false); return; }
            Messages.Message("Preparing fast travel...", MessageTypeDefOf.TaskCompletion, false);
            Windows.Relocate(w, d.Arrival, d);
        }

        internal enum CaravanOp { ByTile, ToSettlement, ToTile, ToCell, Home, Pause, Resume, Disband }

        /// <summary>A caravan order from the UI, run on the map of the caravan's window.</summary>
        internal static void Caravan(OpenWorldCaravan c, CaravanOp op, PlanetTile tile = default, IntVec3 cell = default,
            CaravanArrivalKind kind = CaravanArrivalKind.Travel, Settlement settlement = null) =>
            CaravanOrder(c.LiveWindow?.map, c.ID, (int)op, tile, cell.x, cell.y, cell.z, (int)kind, settlement?.ID ?? -1);

        [SyncMethod, MethodImpl(MethodImplOptions.NoInlining)]
        static void CaravanOrder(Map map, int caravan, int op, PlanetTile tile, int cellX, int cellY, int cellZ, int kind, int settlement)
        {
            var cell = new IntVec3(cellX, cellY, cellZ); // a global cell: too large for Multiplayer's IntVec3 sync
            var c = OpenWorldCaravan.All.FirstOrDefault(x => x.ID == caravan);
            if (c == null || c.Destroyed) return;
            var s = settlement < 0 ? null : Find.WorldObjects.Settlements.FirstOrDefault(x => x.ID == settlement);
            switch ((CaravanOp)op)
            {
                case CaravanOp.ByTile: c.OrderByTile(tile); break;
                case CaravanOp.ToSettlement: c.OrderToSettlement(s, (CaravanArrivalKind)kind); break;
                case CaravanOp.ToTile: c.OrderToTile(tile); break;
                case CaravanOp.ToCell: c.OrderToCell(tile, cell, (CaravanArrivalKind)kind, s); break;
                case CaravanOp.Home: c.OrderHomeTo(tile, cell); break;
                case CaravanOp.Pause: c.PauseMarch("Paused by player"); break;
                case CaravanOp.Resume: c.Resume(); break;
                case CaravanOp.Disband: c.Disband(); break;
            }
        }

        /// <summary>
        /// Opens trade between a caravan member and a settlement. In multiplayer, a trade opened inside a synced call
        /// becomes Multiplayer's shared trade session.
        /// </summary>
        [SyncMethod, MethodImpl(MethodImplOptions.NoInlining)]
        public static void Trade(Pawn negotiator, Settlement settlement, bool giftsOnly)
        {
            if (negotiator == null || settlement == null || settlement.Destroyed || !settlement.CanTradeNow) return;
            Find.WindowStack.Add(new Dialog_Trade(negotiator, settlement, giftsOnly));
            if (!giftsOnly)
                PawnRelationUtility.Notify_PawnsSeenByPlayer_Letter_Send(settlement.Goods.OfType<Pawn>(),
                    "LetterRelatedPawnsTradingWithSettlement".Translate(Faction.OfPlayer.def.pawnsPlural), LetterDefOf.NeutralEvent);
        }

        /// <summary>A player's ping, shown to every player. It changes nothing in the game.</summary>
        [SyncMethod, MethodImpl(MethodImplOptions.NoInlining)]
        public static void Ping(int mapId, int globalX, int globalZ, string sender) =>
            MinimapPings.Add(mapId, globalX, globalZ, PingKind.Player, sender);

        /// <summary>Names the place at <paramref name="index"/>, or adds a new one when it is -1.</summary>
        [SyncMethod, MethodImpl(MethodImplOptions.NoInlining)]
        public static void NamePlace(int index, string name, int tileId, IntVec3 chunk, bool site) =>
            WorldMapUi.Current.SetPlaceName(index, name, tileId, chunk, site);

        [SyncMethod, MethodImpl(MethodImplOptions.NoInlining)]
        public static void RemovePlace(int index) => WorldMapUi.Current.RemovePlace(index);

        /// <summary>Marks the outpost at <paramref name="chunk"/> as abandoned or not, and as the primary home or not.</summary>
        [SyncMethod, MethodImpl(MethodImplOptions.NoInlining)]
        public static void SetOutpost(IntVec3 chunk, bool retired, bool home) => WorldMapUi.Current.SetOutpost(chunk, retired, home);
    }
}
