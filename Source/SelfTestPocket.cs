using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        // Workshop report (2026-12-20): pawns in a pocket map were abandoned once nobody stayed on the surface.
        // The whole group enters a vanilla portal; the window must stay open, survive save/load, let the group out,
        // and keep the pocket map when the group travels away and comes back.
        public static IEnumerable<Func<bool>> Pocket()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var w = Find.CurrentMap.GetComponent<Window>();
            var def = DefDatabase<ThingDef>.GetNamedSilentFail("PitGate") ?? DefDatabase<ThingDef>.GetNamedSilentFail("AncientHatch");
            if (!SelfTest.Check(def != null, "pocket: a vanilla map portal is loaded (Anomaly or Odyssey)")) yield break;
            var colonists = w.map.mapPawns.FreeColonistsSpawned.ToList();
            var at = colonists[0].Position + new IntVec3(8, 0, 0);
            ClearFixture(w.map, CellRect.CenteredOn(at, 3));
            var portal = (MapPortal)GenSpawn.Spawn(ThingMaker.MakeThing(def), at, w.map, WipeMode.Vanish);
            var portalChunk = Windows.Chunk(w, portal);
            var pocket = portal.GetOtherMap();
            var exit = pocket?.listerThings.ThingsInGroup(ThingRequestGroup.MapPortal).OfType<PocketMapExit>().FirstOrDefault();
            if (!SelfTest.Check(pocket is { IsPocketMap: true } && exit != null && pocket.PocketMapParent.sourceMap == w.map,
                $"pocket: {def.defName} made pocket map {pocket?.uniqueID} with an exit")) yield break;

            void Move(IEnumerable<Pawn> pawns, Map to, IntVec3 near)
            {
                foreach (var p in pawns.ToList())
                {
                    p.jobs.StopAll(); p.DeSpawn();
                    GenSpawn.Spawn(p, CellFinder.StandableCellNear(near, to, 6), to);
                }
            }
            Move(colonists, pocket, exit.Position);
            yield return WindowTicks(600);
            SelfTest.Check(Find.Maps.Contains(w.map) && Windows.All.Contains(w) && portal.Spawned && portal.Map == w.map,
                $"pocket: window {w.map.uniqueID} stays open while the whole group is below");
            SelfTest.Check(Find.Maps.Contains(pocket) && colonists.All(p => !p.Dead && p.Map == pocket),
                "pocket: colonists still alive in the pocket map");

            var game = Current.Game;
            GameDataSaveLoader.SaveGame("OpenWorld_pocket_selftest");
            GameDataSaveLoader.LoadGame("OpenWorld_pocket_selftest");
            yield return () => Current.Game != game && Current.ProgramState == ProgramState.Playing && Find.CurrentMap != null;
            yield return Frames(30);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            pocket = Find.World.pocketMaps.Select(p => p.Map).First(m => m.mapPawns.FreeColonistsSpawnedCount > 0);
            colonists = pocket.mapPawns.FreeColonistsSpawned.ToList();
            exit = pocket.listerThings.ThingsInGroup(ThingRequestGroup.MapPortal).OfType<PocketMapExit>().First();
            portal = exit.entrance;
            w = portal.Map?.GetComponent<Window>();
            yield return WindowTicks(300);
            if (!SelfTest.Check(w != null && Windows.All.Contains(w) && pocket.PocketMapParent.sourceMap == w.map,
                "pocket: after save/load the entrance's window is the pocket map's source and stays open")) yield break;

            if (!SelfTest.Check(exit.GetOtherMap() == w.map, "pocket: the exit leads back to the window")) yield break;
            Move(colonists, w.map, portal.Position);
            yield return WindowTicks(300);
            SelfTest.Check(colonists.All(p => p.Map == w.map) && w.Group.Count >= colonists.Count, "pocket: group back on the surface");

            // Travel away: the old window closes with the stored entrance, and must hand its pocket map on, not destroy it.
            Windows.Relocate(w, portalChunk + new IntVec3(10, 0, 0));
            yield return () => !Loading.Busy;
            yield return WindowTicks(300);
            SelfTest.Check(Find.Maps.Contains(pocket) && Windows.IsWindow(pocket.PocketMapParent.sourceMap) && Windows.All.Any(o => o.map == pocket.PocketMapParent.sourceMap),
                $"pocket: pocket map kept after its window closed (source={pocket.PocketMapParent.sourceMap?.uniqueID})");

            w = Windows.All.First(o => o.map.mapPawns.FreeColonistsSpawnedCount > 0);
            Windows.Relocate(w, portalChunk);
            yield return () => !Loading.Busy;
            yield return WindowTicks(300);
            SelfTest.Check(portal.Spawned && pocket.PocketMapParent.sourceMap == portal.Map && exit.GetOtherMap() == portal.Map,
                $"pocket: entrance reloaded on map {portal.MapHeld?.uniqueID}; pocket source follows it");
        }
    }
}
