using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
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

        static Vector3? mouse;
        static Pawn vehicleProbe;
        static IntVec3? firstAim;

        internal static void Install(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(UI), nameof(UI.MouseMapPosition)),
                postfix: new HarmonyMethod(typeof(SelfTestPlayer), nameof(TestMouse)));
            if (ModsConfig.IsActive("ferny.perspectiveshift") && AccessTools.TypeByName("PerspectiveShift.VehicleControl") is Type vehicle)
                harmony.Patch(AccessTools.Method(vehicle, "TryFindStandableCell"),
                    prefix: new HarmonyMethod(typeof(SelfTestPlayer), nameof(CaptureAim)));
        }

        static void TestMouse(ref Vector3 __result)
        {
            if (mouse.HasValue) __result = mouse.Value;
        }

        // Stop at the Vehicle Framework boundary. Only the look-ahead calculation uses this test pawn.
        static bool CaptureAim(Pawn __0, IntVec3 __1)
        {
            if (__0 != vehicleProbe) return true;
            firstAim ??= __1;
            return false;
        }

        static void CheckControls(Pawn pawn, Window w, bool north, Func<int, int, IntVec3> cell)
        {
            pawn.Position = cell(-1, 0);
            pawn.Notify_Teleported();
            var across = cell(0, 0);
            var forward = north ? Vector3.forward : Vector3.right;
            var expected = north ? Rot4.North : Rot4.East;
            pawn.rotationTracker.FaceCell(across);
            SelfTest.Check(pawn.Rotation == expected, $"player: drafted pawn faces cell across edge {expected} (got {pawn.Rotation})");
            pawn.rotationTracker.Face(across.ToVector3Shifted());
            SelfTest.Check(pawn.Rotation == expected, $"player: drafted pawn faces position across edge {expected} (got {pawn.Rotation})");
            Traverse.Create(pawn.rotationTracker).Method("FaceAdjacentCell", across).GetValue();
            SelfTest.Check(pawn.Rotation == expected, $"player: walker faces next step across edge {expected} (got {pawn.Rotation})");
            var global = w.GlobalCell(across);
            CylinderRender.JumpCameraGlobal(w, global.x + .5, global.z + .5);
            CylinderRender.GetActiveBase(w, out int bx, out int bz);
            var outside = new Vector3(w.LiveX * GlobalGrid.ChunkSize - bx - .5f, 0, global.z - bz + .5f);
            try
            {
                mouse = outside;
                var options = FloatMenuMakerMap.GetOptions(new List<Pawn> { pawn }, CylinderRender.LocalMouseMapPosition(), out var context);
                SelfTest.Check(!UI.MouseCell().IsValid && options.Count == 0 && context == null,
                    "player: drafted orders skip unloaded terrain before building a menu");
                if (!ModsConfig.IsActive("ferny.perspectiveshift")) return;
                var type = AccessTools.TypeByName("PerspectiveShift.Avatar");
                var avatar = Activator.CreateInstance(type, pawn);
                bool Near(IntVec3 c) => (bool)AccessTools.Method(type, "IsTargetInRange").Invoke(avatar, new object[] { new LocalTargetInfo(c) });
                SelfTest.Check(Near(across) && Near(cell(-2, 0)) && !Near(cell(10, 0)), "player: Perspective Shift interaction range across edge");
                mouse = new Vector3(global.x - bx + .5f, 0, global.z - bz + .5f) + forward * 2;
                AccessTools.Method(type, "RotateTowardsMouse").Invoke(avatar, null);
                SelfTest.Check(pawn.Rotation == expected, $"player: Perspective Shift faces cursor {expected} (got {pawn.Rotation})");
                vehicleProbe = pawn;
                firstAim = null;
                AccessTools.Method(AccessTools.TypeByName("PerspectiveShift.VehicleControl"), "TryOrderAlong")
                    .Invoke(null, new object[] { pawn, forward });
                SelfTest.Check(firstAim == cell(14, 0), $"player: vehicle look-ahead crosses wrap edge (got {firstAim})");
                mouse = outside;
                pawn.drafter.Drafted = false;
                int errors = SelfTest.Errors;
                AccessTools.Method(type, "MouseOverJobTarget").Invoke(avatar, null);
                AccessTools.Method(type, "HandleLeftClick").Invoke(avatar, null);
                SelfTest.Check(errors == SelfTest.Errors, "player: Perspective Shift ignores unloaded hover and click");
            }
            finally
            {
                vehicleProbe = null;
                mouse = null;
                pawn.drafter.Drafted = true;
            }
        }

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
            if (SelfTest.Mode == "psvehicle")
            {
                Windows.AutoSplit = window.AutoMove = false;
                foreach (var wait in WalkSeams(pawn, window)) yield return wait;
                yield break;
            }
            SelfTest.Check(!FollowCam.Enabled, "player: follow camera starts off");
            SelfTest.Check(!pawn.GetGizmos().Any(Caravans.IsFormCommand) && !CaravanFormingUtility.GetGizmos(pawn).Any(),
                "player: selected colonist has no idle caravan-forming gizmos");
            SelfTest.Check(WorldGizmoUtility.TryGetCaravanGizmo(out var form) && form != null,
                "player: world Form/Send Caravan button present");
            var dialog = new Dialog_FormCaravan(map);
            Find.WindowStack.Add(dialog);
            // Vanilla opens the dialog straight into route planning, which takes it off the stack.
            SelfTest.Check(Find.WorldRoutePlanner.FormingCaravan, "player: Form Caravan dialog opens route planning on Open World window");
            Find.WorldRoutePlanner.Stop();
            CameraJumper.TryHideWorld(); // route planning switched to the world view; later checks render the map
            SelfTest.Check(!map.exitMapGrid.MapUsesExitGrid &&
                !map.exitMapGrid.IsExitCell(new IntVec3(0, 0, pawn.Position.z)) &&
                !map.exitMapGrid.IsExitCell(new IntVec3(pawn.Position.x, 0, 0)), "player: both map edges have no exit cells");
            var context = new FloatMenuContext(new List<Pawn> { pawn }, pawn.DrawPos, map);
            SelfTest.Check(!new FloatMenuOptionProvider_CarryPawnToExit().GetOptionsFor(pawn, context).Any(),
                "player: carry-to-exit float-menu provider returns no option");
            pawn.ExitMap(true, Rot4.East);
            SelfTest.Check(pawn.Spawned && pawn.Map == map, "player: direct exit-map job cannot despawn pawn");
            CaravanExitMapUtility.ExitMapAndJoinOrCreateCaravan(pawn, Rot4.East);
            SelfTest.Check(pawn.Spawned && pawn.Map == map && !pawn.IsCaravanMember(),
                "player: direct join/create exit leaves pawn on map");
            foreach (var wait in LordlessVisitorLeaves(window)) yield return wait;
            int vanillaCount = Find.WorldObjects.Caravans.Count;
            int owCount = OpenWorldCaravan.All.Count();
            var created = CaravanExitMapUtility.ExitMapAndCreateCaravan(new[] { pawn }, Faction.OfPlayer,
                map.Tile, map.Tile, PlanetTile.Invalid, false);
            var owCreated = OpenWorldCaravan.ForPawn(pawn);
            SelfTest.Check(created == null && owCreated != null && pawn.Spawned && pawn.Map == map &&
                Find.WorldObjects.Caravans.Count == vanillaCount && OpenWorldCaravan.All.Count() == owCount + 1,
                "player: caravan creation spawns an OpenWorldCaravan while keeping pawns on the live window");
            owCreated?.Disband(silent: true);
            var travel = new Caravan { def = WorldObjectDefOf.Caravan, autoJoinable = true };
            travel.SetFaction(Faction.OfPlayer);
            SelfTest.Check(!travel.pather.StartPath(map.Tile, null) && travel.autoJoinable,
                "player: legacy world-only caravan travel is rejected before path-start side effects");

            // These teleports separate one colonist from the rest. Keep the same window and
            // its terrain throughout the drafted movement and camera checks.
            bool split = Windows.AutoSplit, move = window.AutoMove;
            Windows.AutoSplit = window.AutoMove = false;
            try
            {
                foreach (var wait in WalkSeams(pawn, window)) yield return wait;
                foreach (var wait in DraftedClickMoveChecks(pawn, window)) yield return wait;
            }
            finally { Windows.AutoSplit = split; window.AutoMove = move; }
        }

        // A lordless non-player pawn runs vanilla JobGiver_ExitMapBest to the wrap edge; it must leave to the world.
        static IEnumerable<Func<bool>> LordlessVisitorLeaves(Window w)
        {
            var map = w.map;
            var faction = Find.FactionManager.AllFactionsVisible.FirstOrDefault(f =>
                !f.IsPlayer && f.def.humanlikeFaction && !f.HostileTo(Faction.OfPlayer));
            var edge = CellRect.WholeMap(map).EdgeCells.Where(c =>
            {
                int slot = c.z / 50 * w.Slots + c.x / 50;
                return (w.Owned.Count == 0 || w.Owned[slot]) && !w.Pending.Contains(slot) &&
                    c.Standable(map) && c.GetFirstPawn(map) == null;
            }).FirstOrFallback(IntVec3.Invalid);
            if (!SelfTest.Check(faction != null && edge.IsValid, "player: neutral faction and live wrap-edge cell for the exit check")) yield break;
            // A self-tamed roaming alpaca used to choose its current edge cell
            // repeatedly because ExitPawn prevents player animals leaving the map.
            var alpaca = PawnGenerator.GeneratePawn(DefDatabase<PawnKindDef>.GetNamed("Alpaca"));
            GenSpawn.Spawn(alpaca, edge, map);
            var exit = new JobGiver_ExitMapBest();
            SelfTest.Check(exit.TryIssueJobPackage(alpaca, default).Job?.exitMapOnArrival == true,
                "player: a wild alpaca can take an exit job");
            alpaca.SetFaction(Faction.OfPlayer);
            SelfTest.Check(exit.TryIssueJobPackage(alpaca, default).Job == null && alpaca.Spawned,
                "player: a tamed alpaca cannot start an impossible exit job");
            alpaca.Destroy();
            var visitor = PawnGenerator.GeneratePawn(PawnKindDefOf.Villager, faction);
            GenSpawn.Spawn(visitor, edge, map);
            var speed = Find.TickManager.CurTimeSpeed;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
            int until = Find.TickManager.TicksGame + 300;
            yield return () => !visitor.Spawned || Find.TickManager.TicksGame >= until;
            Find.TickManager.CurTimeSpeed = speed;
            SelfTest.Check(!visitor.Spawned && visitor.IsWorldPawn(),
                $"player: lordless visitor at the wrap edge {edge} leaves to the world (spawned={visitor.Spawned} job={visitor.CurJobDef?.defName})");
            if (visitor.Spawned) visitor.Destroy();
        }

        // With Perspective Shift loaded, drive the same movement routine that consumes WASD.
        static IEnumerable<Func<bool>> AvatarWalk(Pawn pawn, Window w, bool north, Func<int, int, IntVec3> cell)
        {
            var type = AccessTools.TypeByName("PerspectiveShift.Avatar");
            if (!SelfTest.Check(type != null, "player: Perspective Shift avatar loaded")) yield break;
            var avatar = Activator.CreateInstance(type, pawn);
            var move = (Action)AccessTools.Method(type, "ProcessMovement").CreateDelegate(typeof(Action), avatar);
            var camera = (Action)AccessTools.Method(type, "UpdateCamera").CreateDelegate(typeof(Action), avatar);
            var position = AccessTools.Field(type, "physicsPosition");
            var walkable = (Func<Vector3, bool>)AccessTools.Method(type, "IsWalkableWithMargin")
                .CreateDelegate(typeof(Func<Vector3, bool>), avatar);
            var direction = north ? Vector3.forward : Vector3.right;
            pawn.Position = cell(-1, 0);
            pawn.Notify_Teleported();
            var probe = pawn.Position.ToVector3Shifted() + direction * 0.45f;
            var wall = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.BlocksGranite), cell(0, 0), w.map);
            bool blocked = !walkable(probe);
            wall.Destroy(DestroyMode.Vanish);
            SelfTest.Check(blocked && walkable(probe), "player: Perspective Shift collision margin respects a wall across the wrap edge");
            foreach (int sign in new[] { 1, -1 })
            {
                pawn.Position = cell(sign > 0 ? -2 : 1, 0);
                pawn.Notify_Teleported();
                position.SetValue(avatar, pawn.Position.ToVector3Shifted());
                AccessTools.Field(type, "moveInput").SetValue(avatar, direction * sign);
                Find.CameraDriver.SetRootPosAndSize(pawn.Position.ToVector3Shifted(), 24f);
                var target = cell(sign > 0 ? 1 : -2, 0);
                int until = Find.TickManager.TicksGame + 180;
                Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
                float worst = 0;
                while (pawn.Position != target && Find.TickManager.TicksGame < until)
                {
                    yield return Frames(1);
                    move();
                    camera();
                    worst = Math.Max(worst, (float)Distance(Camera, pawn.Position.ToVector3Shifted(), w.map));
                }
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                var pos = (Vector3?)position.GetValue(avatar);
                SelfTest.Check(pawn.Position == target && pos.HasValue && pos.Value.ToIntVec3() == target && worst < 5,
                    $"player: Perspective Shift {(north ? "z" : "x")} direction={sign} pawn={pawn.Position} target={target} physics={pos} cameraMax={worst:F2}");
            }
        }

        // Every Vanilla Vehicles Expanded land vehicle, from the 1x1 Dirtbike to the 3x6 Wisent.
        static readonly string[] LandVehicles = ("Dirtbike Prowler Roadkill Mule Traveller Wagon BangBus Bunsen " +
            "Highwayman Scytheman Roadrunner Snatcher Bulldog Tango Wisent").Split(' ');

        // A vehicle def's first spawn queues its grid build on Vehicle Framework's worker thread. Until that build
        // ends, Vehicle Framework's reachability queries throw. Suspending the worker returns once its queue is empty.
        static void WaitForVehicleGrids(Map map)
        {
            var pathing = map.components.FirstOrDefault(c => c.GetType().FullName == "Vehicles.VehiclePathingSystem");
            if (Traverse.Create(pathing).Field("dedicatedThread").GetValue() is not object thread) return;
            Traverse.Create(thread).Method("Suspend").GetValue();
            Traverse.Create(thread).Method("Unsuspend").GetValue();
        }

        static IEnumerable<Func<bool>> Drive(Pawn pawn, Window w, bool north, Func<int, int, IntVec3> cell)
        {
            var control = AccessTools.TypeByName("PerspectiveShift.VehicleControl");
            var spawn = AccessTools.Method(AccessTools.TypeByName("Vehicles.VehicleSpawner"), "SpawnVehicleRandomized");
            var defs = LandVehicles.Select(n => DefDatabase<ThingDef>.GetNamedSilentFail("VVE_" + n)).ToList();
            if (!SelfTest.Check(control != null && spawn != null && defs.All(d => d != null), "psvehicle: driving mods loaded")) yield break;
            var drive = (Action<Pawn, Vector3>)AccessTools.Method(control, "Drive").CreateDelegate(typeof(Action<Pawn, Vector3>));
            var stop = (Action<Pawn>)AccessTools.Method(control, "StopDriving").CreateDelegate(typeof(Action<Pawn>));
            var map = w.map;
            pawn.Position = cell(-30, 3);
            pawn.Notify_Teleported();
            var seam = w.GlobalCell(cell(0, 0));
            CylinderRender.JumpCameraGlobal(w, seam.x + .5, seam.z + .5);
            string axis = north ? "z" : "x";
            foreach (var def in defs)
                foreach (int sign in new[] { 1, -1 })
                {
                    // The seam lies between across -1 and 0. Drive 20 cells, starting 9 cells before it.
                    var heading = (north ? Vector3.forward : Vector3.right) * sign;
                    var facing = Rot4.FromAngleFlat(heading.AngleFlat());
                    var target = cell(sign > 0 ? 11 : -12, 0);
                    var wallCell = cell(sign > 0 ? 0 : -1, 0);
                    int Along(IntVec3 c) => sign * (north ? w.GlobalCell(c).z - w.GlobalCell(wallCell).z : w.GlobalCell(c).x - w.GlobalCell(wallCell).x);
                    string name = $"{def.defName} {def.size.x}x{def.size.z} {(north ? (sign > 0 ? "N" : "S") : (sign > 0 ? "E" : "W"))}";
                    int errors = SelfTest.Errors;
                    var present = new HashSet<Pawn>(map.mapPawns.AllPawnsSpawned);
                    var start = cell(sign > 0 ? -9 : 8, 0);
                    // The spawner generates a random crew, which sometimes can't operate the vehicle.
                    Pawn v = null;
                    for (int tries = 1; tries <= 5 && v == null; tries++)
                    {
                        v = (Pawn)spawn.Invoke(null, new object[] { def, start, map, Faction.OfPlayer, facing, true });
                        if ((bool)Traverse.Create(v).Property("CanMoveFinal").GetValue()) break;
                        SelfTest.Info($"psvehicle: {name} crew can't drive, respawning");
                        v.Destroy(DestroyMode.Vanish);
                        foreach (var crew in map.mapPawns.AllPawnsSpawned.Where(p => !present.Contains(p)).ToList()) crew.Destroy(DestroyMode.Vanish);
                        v = null;
                    }
                    if (!SelfTest.Check(v != null, $"psvehicle: {name} has a crew that can drive")) continue;
                    WaitForVehicleGrids(map);
                    // Even-width vehicles facing west or south spawn one cell off the lane's center line,
                    // and Perspective Shift may steer a southbound one back by a cell even away from a seam.
                    int Lane(IntVec3 c) => north ? c.x : c.z;
                    int lane = Lane(v.Position);
                    var spawned = v.Position;
                    // A wall just past the seam blocks every footprint that straddles or crosses it.
                    var wall = GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.BlocksGranite), wallCell, map);
                    Find.TickManager.CurTimeSpeed = TimeSpeed.Fast;
                    int until = Find.TickManager.TicksGame + 240;
                    while (Find.TickManager.TicksGame < until)
                    {
                        drive(v, heading);
                        yield return Frames(1);
                    }
                    SelfTest.Check(v.Spawned && v.Position != spawned && !v.OccupiedRect().Contains(wallCell) && Along(v.Position) < 0,
                        $"psvehicle: {name} stops at {v.Position} before a wall past the {axis} seam");
                    wall.Destroy(DestroyMode.Vanish);
                    // A cross-edge step spans the whole footprint, so judge progress by the drawn position.
                    int begin = Find.TickManager.TicksGame, moved = begin;
                    var lastDraw = v.DrawPos;
                    double offset = 0, step = 0;
                    bool straight = true;
                    while (v.Spawned && Along(v.Position) < Along(target) && Find.TickManager.TicksGame - moved < 210)
                    {
                        drive(v, heading);
                        if (straight && (v.Rotation == facing.Opposite || Math.Abs(Lane(v.Position) - lane) > 1))
                        {
                            SelfTest.Info($"psvehicle: {name} turned {v.Rotation} at {v.Position} toward {v.CurJob?.targetA.Cell}");
                            straight = false;
                        }
                        offset = Math.Max(offset, Distance(v.DrawPos, v.Position.ToVector3Shifted(), map));
                        double frame = Distance(v.DrawPos, lastDraw, map);
                        if (frame > 0.01) moved = Find.TickManager.TicksGame;
                        step = Math.Max(step, frame);
                        lastDraw = v.DrawPos;
                        yield return Frames(1);
                    }
                    Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                    int length = Math.Max(def.size.x, def.size.z);
                    SelfTest.Check(v.Spawned && Along(v.Position) >= Along(target) && straight && offset < length + 2 && step < 2 && SelfTest.Errors == errors,
                        $"psvehicle: {name} crosses {axis} seam to {v.Position}, straight={straight}, draw offset={offset:F2}, " +
                        $"frame step={step:F2}, ticks={Find.TickManager.TicksGame - begin}, errors={SelfTest.Errors - errors}");
                    stop(v);
                    v.Destroy(DestroyMode.Vanish);
                    // Remove the generated crew, which the vehicle leaves behind.
                    foreach (var crew in map.mapPawns.AllPawnsSpawned.Where(p => !present.Contains(p)).ToList()) crew.Destroy(DestroyMode.Vanish);
                    yield return Frames(2);
                }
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
            if (SelfTest.Mode != "psvehicle") FollowCam.Toggle();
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
                if (SelfTest.Mode == "psvehicle")
                {
                    foreach (var wait in Drive(pawn, window, north, C)) yield return wait;
                    continue;
                }
                FollowCam.Toggle();
                CheckControls(pawn, window, north, C);
                if (ModsConfig.IsActive("ferny.perspectiveshift"))
                {
                    foreach (var wait in AvatarWalk(pawn, window, north, C)) yield return wait;
                }
                FollowCam.Toggle();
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
            if (SelfTest.Mode == "psvehicle") yield break;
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
        }

        static IEnumerable<Func<bool>> DraftedClickMoveChecks(Pawn pawn, Window window)
        {
            var map = window.map;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            FollowCam.Enabled = false;

            // 1. Drafted right-click resolution across the x=0/Size interior seam when raw camera coords exceed map bounds.
            if (window.EastEdge == window.Size - 1)
            {
                window.Recycle(-1, 0);
                yield return () => !Loading.Busy;
            }
            int seamX = GlobalGrid.FloorDiv((window.OriginX + window.Slots - 1) * 50, window.Size) * window.Size;
            int midZ = window.Center.z * 50 + 25;
            for (int dx = -6; dx <= 6; dx++)
                for (int dz = -3; dz <= 3; dz++)
                {
                    var c = window.LocalCell(new IntVec3(seamX + dx, 0, midZ + dz));
                    foreach (var t in c.GetThingList(map).Where(t => !(t is Pawn)).ToList()) t.Destroy(DestroyMode.Vanish);
                    map.terrainGrid.SetTerrain(c, TerrainDefOf.Soil);
                    map.roofGrid.SetRoof(c, null);
                    map.fogGrid.Unfog(c);
                }
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();

            pawn.drafter.Drafted = true;
            pawn.jobs.StopAll();
            pawn.Position = window.LocalCell(new IntVec3(seamX - 4, 0, midZ));
            pawn.Notify_Teleported();

            CylinderRender.JumpCameraGlobal(window, seamX - 4.5, midZ + 0.5);
            yield return Frames(3);
            CylinderRender.GetActiveBase(window, out int baseX, out int baseZ);
            var rawAcrossSeam = new Vector3((seamX + 2.5f) - baseX, 0f, (midZ + 0.5f) - baseZ);
            bool resolved = CylinderRender.TryResolveMouse(rawAcrossSeam, out _, out _, out _, out bool owned, out var localAcrossSeam);
            var options = FloatMenuMakerMap.GetOptions(new List<Pawn> { pawn }, localAcrossSeam, out var ctx);
            var expectedCell = window.LocalCell(new IntVec3(seamX + 2, 0, midZ));
            SelfTest.Check(!rawAcrossSeam.InBounds(map) && resolved && owned && localAcrossSeam.InBounds(map) &&
                ctx?.ClickedCell == expectedCell && options.Any(o => o.isGoto && !o.Disabled),
                $"player: drafted right-click resolves across x seam (raw={rawAcrossSeam.x:F1}, local={localAcrossSeam.x:F1})");

            // 2. MultiPawnGotoController interpolates across the seam instead of across the whole map.
            var crew = map.mapPawns.FreeColonistsSpawned.Take(2).ToList();
            if (crew.Count >= 2)
            {
                var p2 = crew[1];
                p2.drafter.Drafted = true;
                p2.jobs.StopAll();
                p2.Position = window.LocalCell(new IntVec3(seamX - 3, 0, midZ + 1));
                p2.Notify_Teleported();
                var mc = Find.Selector.gotoController;
                mc.StartInteraction(window.LocalCell(new IntVec3(seamX - 2, 0, midZ)));
                mc.AddPawn(pawn);
                mc.AddPawn(p2);
                HarmonyLib.Traverse.Create(mc).Field("end").SetValue(window.LocalCell(new IntVec3(seamX + 2, 0, midZ)));
                mc.RecomputeDestinations();
                var dests = HarmonyLib.Traverse.Create(mc).Field<List<IntVec3>>("dests").Value;
                int localSeamX = window.LocalCell(new IntVec3(seamX, 0, midZ)).x;
                SelfTest.Check(dests.Count == 2 && dests.All(d => d.IsValid && Math.Abs(Cylinder.DeltaX(localSeamX, d.x)) <= 10),
                    $"player: multi-pawn goto wraps across seam ({string.Join(",", dests)})");
                mc.Deactivate();
            }

            // 3. Click-move into a previously discovered (frozen) chunk vs undiscovered chunk.
            var group = window.Group.Where(p => p.IsColonistPlayerControlled).ToList();
            int oldWestCx = window.OriginX;
            var frozenTarget = new IntVec3(oldWestCx * 50 + 25, 0, window.Center.z * 50 + 25);
            for (int dx = -2; dx <= 2; dx++)
                for (int dz = -2; dz <= 2; dz++)
                {
                    var c = window.LocalCell(frozenTarget + new IntVec3(dx, 0, dz));
                    foreach (var t in c.GetThingList(map).Where(t => !(t is Pawn)).ToList()) t.Destroy(DestroyMode.Vanish);
                    map.terrainGrid.SetTerrain(c, TerrainDefOf.Soil);
                    map.roofGrid.SetRoof(c, null);
                    map.fogGrid.Unfog(c);
                }
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            int startCellX = (window.OriginX + 3) * 50 + 25;
            foreach (var p in group)
            {
                p.jobs.StopAll();
                p.drafter.Drafted = true;
                p.Position = window.LocalCell(new IntVec3(startCellX, 0, midZ));
                p.Notify_Teleported();
            }
            window.Recycle(1, 0);
            yield return () => !Loading.Busy;

            int frozenCx = window.OriginX - 1;
            int frozenCz = window.Center.z;
            int undiscCx = window.OriginX + window.Slots + 1;
            SelfTest.Check(!window.Owns(frozenCx, frozenCz) && FrozenChunks.IsDiscovered(window, frozenCx, frozenCz, out _) &&
                !window.Owns(undiscCx, frozenCz) && !FrozenChunks.IsDiscovered(window, undiscCx, frozenCz, out _),
                "player: frozen west chunk is discovered and east chunk beyond window is undiscovered");
            // Undrafting or taking an ordered Goto cancels an active discovered-area walk.
            SelfTest.Check(window.WalkToGlobal(new[] { pawn }, frozenTarget) && window.Walking && pawn.CurJobDef == JobDefOf.Goto,
                "player: WalkToGlobal orders drafted pawn toward previously discovered area");
            pawn.drafter.Drafted = false;
            SelfTest.Check(!window.Walking, "player: undrafting cancels discovered-area walk");
            pawn.drafter.Drafted = true;
            window.WalkToGlobal(new[] { pawn }, frozenTarget);
            var localStep = window.LocalCell(window.GlobalCell(pawn.Position) + new IntVec3(2, 0, 0));
            FloatMenuOptionProvider_DraftedMove.PawnGotoAction(localStep, pawn, localStep);
            SelfTest.Check(!window.Walking, "player: local ordered Goto cancels previous discovered-area walk");

            // Now walk the drafted group into the previously discovered chunk and verify the window recycles to include it.
            foreach (var p in group) p.drafter.Drafted = true;
            window.AutoMove = true;
            window.WalkToGlobal(group, frozenTarget);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
            var walkTimer = Stopwatch.StartNew();
            yield return () =>
            {
                if (Loading.Busy) return false;
                if (window.Owns(frozenCx, frozenCz) && !window.Walking && group.All(p => !p.pather.Moving)) return true;
                if (walkTimer.Elapsed.TotalSeconds > 60) return true;
                Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
                return false;
            };
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            yield return Frames(5);
            var arrivedDist = group.Min(p =>
            {
                var g = window.GlobalCell(p.Position);
                return Math.Abs(g.x - frozenTarget.x) + Math.Abs(g.z - frozenTarget.z);
            });
            SelfTest.Check(window.Owns(frozenCx, frozenCz) && !window.Walking && arrivedDist <= 20,
                $"player: drafted group walked into previously discovered chunk (owned={window.Owns(frozenCx, frozenCz)}, dist={arrivedDist})");
            SelfTest.Check(SelfTest.Errors == 0, $"player: zero errors ({SelfTest.Errors})");
        }
    }
}
