using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;

namespace OpenWorld
{
    public static class SelfTestPlayer
    {
        static Func<bool> Frames(int count)
        {
            int until = Time.frameCount + count;
            return () => Time.frameCount >= until;
        }

        static double Distance(Vector3 a, Vector3 b, Map map)
        {
            float dx = Mathf.Repeat(b.x - a.x + map.Size.x / 2f, map.Size.x) - map.Size.x / 2f;
            float dz = Mathf.Repeat(b.z - a.z + map.Size.z / 2f, map.Size.z) - map.Size.z / 2f;
            return Math.Sqrt(dx * dx + dz * dz);
        }

        static Vector3 Camera => Find.Camera.transform.position;

        public static IEnumerable<Func<bool>> Run()
        {
            yield return () => Current.ProgramState == ProgramState.Playing && Find.CurrentMap != null &&
                Find.CurrentMap.mapPawns.FreeColonistsSpawned.Count > 0;
            yield return Frames(30);
            var map = Find.CurrentMap;
            var window = map.GetComponent<Window>();
            if (!SelfTest.Check(map.Size.x == SelfTest.Size && map.Size.z == SelfTest.Size && window.Initialized && Cylinder.On(map),
                $"player: normal {SelfTest.Size}x{SelfTest.Size} torus start window")) yield break;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var pawn = map.mapPawns.FreeColonistsSpawned.First();
            Find.Selector.ClearSelection();
            Find.Selector.Select(pawn, false);
            SelfTest.Check(!FollowCam.Enabled, "player: follow camera starts off");
            SelfTest.Check(!pawn.GetGizmos().Any(Caravans.IsFormCommand) && !CaravanFormingUtility.GetGizmos(pawn).Any(),
                "player: selected colonist has no caravan-forming gizmos");
            SelfTest.Check(!WorldGizmoUtility.TryGetCaravanGizmo(out var form) && form == null,
                "player: world Form/Send Caravan button absent");
            foreach (var settlement in Find.WorldObjects.Settlements)
                SelfTest.Check(!settlement.GetGizmos().Any(Caravans.IsFormCommand),
                    $"player: settlement {settlement.ID} has no Form Caravan button");
            var comp = map.Parent.GetComponent<FormCaravanComp>();
            SelfTest.Check(comp != null && !comp.CanFormOrReformCaravanNow && !comp.CanReformNow() && !comp.GetGizmos().Any(),
                "player: form/reform component has no buttons or permission");
            var dialog = new Dialog_FormCaravan(map);
            Find.WindowStack.Add(dialog);
            SelfTest.Check(!Find.WindowStack.Windows.Contains(dialog), "player: direct Form Caravan dialog entry blocked");
            var reform = new Dialog_FormCaravan(map, reform: true);
            Find.WindowStack.Add(reform);
            SelfTest.Check(!Find.WindowStack.Windows.Contains(reform), "player: direct Reform Caravan dialog entry blocked");
            SelfTest.Check(!map.exitMapGrid.MapUsesExitGrid &&
                !map.exitMapGrid.IsExitCell(new IntVec3(0, 0, pawn.Position.z)) &&
                !map.exitMapGrid.IsExitCell(new IntVec3(pawn.Position.x, 0, 0)), "player: both map edges have no exit cells");
            var context = new FloatMenuContext(new List<Pawn> { pawn }, pawn.DrawPos, map);
            SelfTest.Check(!new FloatMenuOptionProvider_CarryPawnToExit().GetOptionsFor(pawn, context).Any(),
                "player: carry-to-exit float-menu provider returns no option");
            var item = ThingMaker.MakeThing(ThingDefOf.Steel);
            SelfTest.Check(!new FloatMenuOptionProvider_LoadCaravan().GetOptionsFor(item, context).Any(),
                "player: load-caravan float-menu provider returns no option");
            pawn.ExitMap(true, Rot4.East);
            SelfTest.Check(pawn.Spawned && pawn.Map == map, "player: direct exit-map job cannot despawn pawn");
            CaravanExitMapUtility.ExitMapAndJoinOrCreateCaravan(pawn, Rot4.East);
            SelfTest.Check(pawn.Spawned && pawn.Map == map && !pawn.IsCaravanMember(),
                "player: direct join/create exit leaves pawn on map");
            int caravanCount = Find.WorldObjects.Caravans.Count;
            var created = CaravanExitMapUtility.ExitMapAndCreateCaravan(new[] { pawn }, Faction.OfPlayer,
                map.Tile, map.Tile, PlanetTile.Invalid, false);
            SelfTest.Check(created == null && pawn.Spawned && Find.WorldObjects.Caravans.Count == caravanCount,
                "player: direct caravan creation has no world or pawn side effects");
            var travel = new Caravan { def = WorldObjectDefOf.Caravan, autoJoinable = true };
            travel.SetFaction(Faction.OfPlayer);
            SelfTest.Check(!travel.pather.StartPath(map.Tile, null) && travel.autoJoinable,
                "player: world travel is rejected before path-start side effects");
            int lords = map.lordManager.lords.Count;
            CaravanFormingUtility.StartFormingCaravan(new List<Pawn> { pawn }, new List<Pawn>(), Faction.OfPlayer,
                new List<TransferableOneWay>(), pawn.Position, pawn.Position, map.Tile, PlanetTile.Invalid);
            SelfTest.Check(map.lordManager.lords.Count == lords && !pawn.IsFormingCaravan(),
                "player: direct form-caravan order creates no lord");

            // These teleports separate one colonist from the rest. Keep the same window and
            // its terrain throughout the drafted movement and camera checks.
            bool split = Windows.AutoSplit, move = window.AutoMove;
            Windows.AutoSplit = window.AutoMove = false;
            try { foreach (var wait in WalkSeams(pawn, window)) yield return wait; }
            finally { Windows.AutoSplit = split; window.AutoMove = move; }
        }

        static IEnumerable<Func<bool>> WalkSeams(Pawn pawn, Window window)
        {
            var map = window.map;
            // If a physical seam is the current wrap edge, shift that edge one chunk inward.
            if (window.EastEdge == window.Size - 1)
            {
                if (!SelfTest.Check(window.Recycle(-1, 0) != null, "player: shift wrap edge away from x seam")) yield break;
                yield return () => !Loading.Busy;
            }
            if (window.NorthEdge == window.Size - 1)
            {
                if (!SelfTest.Check(window.Recycle(0, -1) != null, "player: shift wrap edge away from z seam")) yield break;
                yield return () => !Loading.Busy;
            }
            pawn.drafter.Drafted = true;
            FollowCam.Toggle();
            foreach (bool north in new[] { false, true })
            {
                // A narrow, flat test lane across each physical map seam. Leave the rest of the window intact.
                int along = north ? pawn.Position.x : pawn.Position.z;
                along = along / GlobalGrid.ChunkSize * GlobalGrid.ChunkSize + GlobalGrid.ChunkSize / 2;
                IntVec3 C(int across, int side) => Cylinder.Wrap(north
                    ? new IntVec3(along + side, 0, across) : new IntVec3(across, 0, along + side));
                for (int across = -35; across <= 35; across++)
                    for (int side = -3; side <= 3; side++)
                    {
                        var c = C(across, side);
                        foreach (var t in c.GetThingList(map).Where(t => !(t is Pawn)).ToList()) t.Destroy(DestroyMode.Vanish);
                        map.terrainGrid.SetTerrain(c, TerrainDefOf.Soil);
                        map.roofGrid.SetRoof(c, null);
                        map.fogGrid.Unfog(c);
                    }
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                pawn.jobs.StopAll();
                pawn.Position = C(-30, 0);
                pawn.Notify_Teleported();
                Find.CameraDriver.SetRootPosAndSize(pawn.DrawPos, 24f);
                yield return Frames(3);
                var target = C(30, 0);
                FloatMenuOptionProvider_DraftedMove.PawnGotoAction(target, pawn, target);
                SelfTest.Check(pawn.CurJobDef == JobDefOf.Goto && !pawn.CurJob.exitMapOnArrival,
                    $"player: {(north ? "z" : "x")} drafted move creates a walking job without an exit flag");
                // Vanilla draws a selected pawn's path only with the dev-mode "draw paths" view on.
                Find.Selector.Select(pawn, false); DebugViewSettings.drawPaths = true;
                Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
                yield return () => pawn.pather.curPath != null;
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused; Cylinder.LongestPathLine = 0;
                yield return Frames(3);
                SelfTest.Check(Cylinder.LongestPathLine > 0 && Cylinder.LongestPathLine < 2,
                    $"player: {(north ? "z" : "x")} seam path drawn as short steps (longest {Cylinder.LongestPathLine:F2} cells)");
                if (!north)
                {
                    FollowCam.Toggle();
                    Find.CameraDriver.SetRootPosAndSize(C(0, 0).ToVector3Shifted(), 30f);
                    yield return Frames(60);
                    ScreenshotTaker.TakeNonSteamShot("owtest_seampath"); SelfTest.Info("screenshot owtest_seampath.png");
                    yield return Frames(20);
                    FollowCam.Toggle();
                }
                DebugViewSettings.drawPaths = false;
                Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
                var timer = Stopwatch.StartNew();
                bool crossed = false;
                double maxCameraStep = 0;
                var previous = Camera;
                var previousCell = pawn.Position;
                yield return () =>
                {
                    var now = Camera;
                    maxCameraStep = Math.Max(maxCameraStep, Distance(previous, now, map));
                    previous = now;
                    int before = north ? previousCell.z : previousCell.x;
                    int after = north ? pawn.Position.z : pawn.Position.x;
                    crossed |= before > map.Size.x - 50 && after < 50;
                    previousCell = pawn.Position;
                    if (pawn.Position == target || pawn.Dead || timer.Elapsed.TotalSeconds > 60) return true;
                    Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
                    return false;
                };
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                yield return Frames(5);
                if (!SelfTest.Check(pawn.Spawned && pawn.Map == map, "player: seam walker remains on the test window")) yield break;
                SelfTest.Check(pawn.Position == target && crossed, $"player: drafted 60-cell {(north ? "z" : "x")} seam walk arrived and crossed seam");
                SelfTest.Check(Distance(Camera, pawn.DrawPos, map) <= 3 && maxCameraStep < 30,
                    $"player: {(north ? "z" : "x")} follow camera distance={Distance(Camera, pawn.DrawPos, map):F2}, max torus step={maxCameraStep:F2}");
            }
            yield return Frames(10);
            ScreenshotTaker.TakeNonSteamShot("owtest_followcam");
            SelfTest.Info("screenshot owtest_followcam.png");
            yield return Frames(20);

            // Losing the selection holds the view; disabling follow allows the pawn to walk away.
            Find.Selector.ClearSelection();
            var held = Camera;
            yield return Frames(5);
            SelfTest.Check(Distance(held, Camera, map) < 0.1, "player: no selection keeps camera still");
            Find.Selector.Select(pawn, false);
            FollowCam.Toggle();
            held = Camera;
            var offTarget = Cylinder.Wrap(pawn.Position + new IntVec3(0, 0, -20));
            pawn.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Goto, offTarget), JobCondition.InterruptForced);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
            var offTimer = Stopwatch.StartNew();
            yield return () => pawn.Position == offTarget || pawn.Dead || offTimer.Elapsed.TotalSeconds > 60;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            yield return Frames(5);
            SelfTest.Check(pawn.Position == offTarget && Distance(held, Camera, map) < 0.1 && Distance(Camera, pawn.DrawPos, map) > 10,
                "player: follow disabled keeps camera still while selected pawn walks");

            // Panning past the border must NOT wrap around the window; it enters the AoE2 fog of war.
            CylinderRender.JumpCameraGlobal(window, (window.OriginX + window.Slots) * 50 + 40, (window.OriginZ + window.Slots / 2) * 50 + 25);
            yield return Frames(5);
            CylinderRender.GetGlobalViewCenter(window, out float gx, out float gz);
            SelfTest.Check(gx > (window.OriginX + window.Slots) * 50 + 10 && BorderFogDrawer.LastOpaqueQuads > 0,
                $"player: camera pans past border into opaque grey fog without wrapping (gx={gx:F1}, opaqueQuads={BorderFogDrawer.LastOpaqueQuads})");
            SelfTest.Check(SelfTest.Errors == 0, $"player: zero errors ({SelfTest.Errors})");
        }
    }
}
