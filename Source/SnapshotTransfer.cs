using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI.Group;

namespace OpenWorld
{
    // A sleeping group may span several snapshots. Keep its original Lord identity
    // (referenced by quest parts and wake triggers) outside the ticking map managers.
    public sealed class SnapshotTransfer : GameComponent
    {
        List<Lord> sleeping = new();
        HashSet<int> pendingWake = new();
        internal static SnapshotTransfer Current => Verse.Current.Game.GetComponent<SnapshotTransfer>();
        public SnapshotTransfer(Game game) { }

        public override void ExposeData()
        {
            Scribe_Collections.Look(ref sleeping, "sleepingGroups", LookMode.Deep);
            sleeping ??= new();
            Scribe_Collections.Look(ref pendingWake, "pendingWake", LookMode.Value);
            pendingWake ??= new();
            // Lord reconstructs its graph during PostLoadInit and can query Map.CanEverExit.
            if (Scribe.mode == LoadSaveMode.ResolvingCrossRefs)
                foreach (var lord in sleeping) lord.lordManager = Find.Maps.First().lordManager;
        }

        public override void LoadedGame()
        {
            foreach (var lord in sleeping)
            {
                lord.lordManager = null;
                foreach (var p in lord.ownedPawns) p.lord = null;
            }
        }

        static void StorePawn(Pawn pawn)
        {
            var lord = pawn.GetLord();
            if (lord == null) return;
            if (lord.LordJob is not (LordJob_SleepThenAssaultColony or LordJob_SleepThenMechanoidsDefend))
            {
                lord.Notify_PawnLost(pawn, PawnLostCondition.ExitedMap);
                return;
            }
            lord.lordManager.lords.Remove(lord);
            Find.SignalManager.DeregisterReceiver(lord);
            lord.lordManager = null;
            foreach (var member in lord.ownedPawns) member.lord = null;
            Current.sleeping.Add(lord);
        }

        internal void Restore(Map map)
        {
            for (int i = sleeping.Count - 1; i >= 0; i--)
            {
                var lord = sleeping[i];
                lord.ownedPawns.RemoveAll(p => p.DestroyedOrNull() || p.Dead || p.lord != null);
                if (lord.ownedPawns.Any(p => !p.Spawned || p.Map != map)) continue;
                sleeping.RemoveAt(i);
                bool wake = pendingWake.Remove(lord.loadID);
                if (lord.ownedPawns.Count == 0) continue;
                map.lordManager.AddLord(lord);
                foreach (var p in lord.ownedPawns) p.lord = lord;
                lord.CurLordToil?.UpdateAllDuties();
                if (wake) lord.Notify_DormancyWakeup();
            }
        }

        // A signal can arrive while another chunk still owns part of this group.
        [HarmonyPatch(typeof(Lord), nameof(Lord.Notify_DormancyWakeup))]
        static class DeferWake
        {
            static bool Prefix(Lord __instance)
            {
                if (__instance.lordManager != null || !Current.sleeping.Contains(__instance)) return true;
                Current.pendingWake.Add(__instance.loadID);
                return false;
            }
        }

        [HarmonyPatch(typeof(SignalAction_DormancyWakeUp), nameof(SignalAction_DormancyWakeUp.ShouldRemoveNow), MethodType.Getter)]
        static class KeepPendingTrigger
        {
            static bool Prefix(SignalAction_DormancyWakeUp __instance, ref bool __result)
            {
                if (__instance.lord == null || !Current.sleeping.Contains(__instance.lord)) return true;
                __result = false;
                return false;
            }
        }

        internal static void Remove(Thing t)
        {
            if (t is Pawn p) StorePawn(p);
            // Defeated groups no longer have a manager. Their spent triggers
            // must not serialize dangling references after the party leaves.
            if (t is SignalAction_DormancyWakeUp wake && wake.lord != null &&
                !Current.sleeping.Contains(wake.lord) && !t.Map.lordManager.lords.Contains(wake.lord))
                wake.lord = null;
            if (t is SignalAction_Incident incident && incident.incidentParms?.target == t.Map)
                incident.incidentParms.target = null;
            bool retain = t is Building_Bookcase or Building_GibbetCage or Building_Enterable ||
                t is Building building && building.GetComp<CompGenepackContainer>() != null;
            t.DeSpawn(retain ? DestroyMode.WillReplace : DestroyMode.Vanish);
        }

        // WillReplace prevents ejection but also skips power deregistration.
        [HarmonyPatch(typeof(CompPower), nameof(CompPower.PostDeSpawn))]
        static class Disconnect
        {
            static void Prefix(ref DestroyMode mode)
            {
                if (SnapshotScope.Active && mode == DestroyMode.WillReplace) mode = DestroyMode.Vanish;
            }
        }

        [HarmonyPatch(typeof(Building_SubcoreScanner), "KillOccupant")]
        static class PreserveScannerOccupant
        {
            static bool Prefix() => !SnapshotScope.Active;
        }
    }
}
