using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RimWorld;
using Verse;
using Vector2 = UnityEngine.Vector2;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        /// <summary>Minimap features from the Dubs Mint Minimap parity work: markers, zoom, anchor, finder, settings, signal and pings.</summary>
        static IEnumerable<Func<bool>> MinimapFeatures(Window w, List<Pawn> group, List<Thing> walls, IntVec3 center)
        {
            string saved = Path.Combine(Path.GetTempPath(), "OpenWorld_minimap_selftest_saved.xml");
            SaveMinimapSettings(saved);
            MinimapSettings.Reset();
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var fixtures = new List<Thing>();
            IntVec3 Near(int dx, int dz)
            {
                var c = CellFinder.RandomClosewalkCellNear(group[0].Position + new IntVec3(dx, 0, dz), w.map, 2);
                w.map.fogGrid.Unfog(c);
                return c;
            }
            Pawn Spawn(PawnKindDef kind, Faction faction, int dx, int dz)
            {
                var p = PawnGenerator.GeneratePawn(new PawnGenerationRequest(kind, faction));
                // Prisoners and downed pawns drop their gear, which would change the base the later checks compare.
                p.equipment?.DestroyAllEquipment(); p.inventory?.DestroyAll();
                GenSpawn.Spawn(p, Near(dx, dz), w.map); fixtures.Add(p);
                return p;
            }
            var enemy = Find.FactionManager.RandomEnemyFaction();
            var prisoner = Spawn(enemy.RandomPawnKind(), enemy, -6, 6);
            prisoner.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Prisoner);
            var animals = DefDatabase<PawnKindDef>.AllDefsListForReading.Where(k => k.RaceProps?.Animal == true && !k.RaceProps.Dryad && !k.RaceProps.Insect).ToList();
            var prey = DefDatabase<PawnKindDef>.GetNamedSilentFail("Hare") ?? animals.First(k => !k.RaceProps.predator);
            var predator = DefDatabase<PawnKindDef>.GetNamedSilentFail("Wolf_Timber") ?? animals.First(k => k.RaceProps.predator);
            Spawn(prey, null, -3, 7);
            Spawn(predator, null, 3, 7);
            Spawn(prey, Faction.OfPlayer, 6, 6);
            var friend = Find.FactionManager.AllFactionsVisible.FirstOrDefault(f => !f.IsPlayer && !f.HostileTo(Faction.OfPlayer) && f.def.humanlikeFaction);
            if (friend != null) Spawn(friend.RandomPawnKind(), friend, 9, 3);
            var fireCell = Near(10, -6);
            var fire = (Fire)ThingMaker.MakeThing(ThingDefOf.Fire);
            fire.fireSize = .5f;
            fixtures.Add(GenSpawn.Spawn(fire, fireCell, w.map));
            var pod = new ActiveTransporterInfo();
            pod.innerContainer.TryAdd(ThingMaker.MakeThing(ThingDefOf.Steel));
            DropPodUtility.MakeDropPodAt(Near(-10, -6), w.map, pod);
            fixtures.AddRange(w.map.listerThings.ThingsOfDef(ThingDefOf.DropPodIncoming));
            Spawn(enemy.RandomPawnKind(), enemy, 0, 10);
            foreach (var (def, dx) in new[] { ("Bullet_Revolver", 12), ("Bullet_Shell_HighExplosive", -12) })
            {
                var projectile = (Projectile)GenSpawn.Spawn(ThingDef.Named(def), group[0].Position, w.map);
                var target = new LocalTargetInfo(Near(dx, 0));
                projectile.Launch(group[0], target, target, ProjectileHitFlags.None);
                fixtures.Add(projectile);
            }
            var downed = Spawn(PawnKindDefOf.Colonist, Faction.OfPlayer, 0, -8);
            HealthUtility.DamageUntilDowned(downed, allowBleedingWounds: false);

            MinimapSettings.Style(MarkerKind.Wildlife).Show = true;
            Minimap.Collect(w); MinimapMarkers.CollectProjectiles(w.map);
            var kinds = Enum.GetValues(typeof(MarkerKind)).Cast<MarkerKind>().Where(k => k != MarkerKind.Friendly || friend != null).ToList();
            var counts = kinds.ToDictionary(k => k, MinimapMarkers.Count);
            SelfTest.Check(kinds.All(k => counts[k] > 0),
                "ui: minimap collects every marker kind: " + string.Join(", ", counts.Select(c => $"{c.Key}={c.Value}")) + (friend == null ? " (no friendly faction)" : ""));
            var downedAt = new Vector2(downed.Position.x + .5f, downed.Position.z + .5f);
            SelfTest.Check(downed.Downed && MinimapMarkers.Markers.Any(m => m.Kind == MarkerKind.Colonist && m.Pulse && m.At == downedAt)
                && MinimapMarkers.Markers.Count(m => m.Kind == MarkerKind.Colonist && m.Pulse) == 1, "ui: downed colonist's marker pulses and healthy ones don't");
            Find.Selector.ClearSelection(); Find.Selector.Select(group[0], false);
            Minimap.Collect(w);
            SelfTest.Check(MinimapMarkers.Markers.Count(m => m.Selected) == 1, "ui: selected colonist is highlighted on the minimap");
            var off = kinds.Where(k =>
            {
                MinimapSettings.Style(k).Show = false;
                Minimap.Collect(w); MinimapMarkers.CollectProjectiles(w.map);
                bool gone = MinimapMarkers.Count(k) == 0;
                MinimapSettings.Style(k).Show = true;
                return gone;
            }).Count();
            SelfTest.Check(off == kinds.Count, $"ui: each marker kind can be switched off ({off}/{kinds.Count})");

            // Zoom: the image covers a smaller square around the camera, and clicks still land on the right cell.
            CylinderRender.JumpCameraGlobal(w, w.GlobalCell(group[0].Position).x + .5, w.GlobalCell(group[0].Position).z + .5);
            MinimapSettings.ZoomIndex = 3;
            var view = Minimap.View(w);
            var zoomed = MinimapImage.Texture(w);
            var image = new UnityEngine.Rect(100, 100, 300, 300);
            var offset = Minimap.Offset(w, group[0].Position);
            var point = Minimap.PointAt(view, image, new Vector2(offset.x + .5f, offset.z + .5f));
            var clicked = Minimap.CellAt(w, view, image, point);
            SelfTest.Check(UnityEngine.Mathf.Approximately(view.Span, w.Size / 2.5f) && zoomed.width == w.Size
                && image.Contains(point) && Minimap.Local(w, clicked.x, clicked.z) == group[0].Position,
                $"ui: zoom 2.5x covers {view.Span:F0} cells around the camera from the same image, and clicks round-trip");
            Minimap.Collect(w);
            foreach (var wait in Screenshot("ui_minimap_zoom", group[0].Position, 30)) yield return wait;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            foreach (var t in fixtures) if (!t.Destroyed) t.Destroy();
            fixtures.Clear();
            MinimapSettings.Style(MarkerKind.Wildlife).Show = false;

            // World view: the planet around the camera, one pixel per chunk; clicks inside this window move the camera.
            MinimapSettings.WorldView = true;
            MinimapWorld.ZoomIndex = 2;
            MinimapWorld.Invalidate();
            var world = MinimapWorld.Build(w);
            var worldView = MinimapWorld.View(w);
            var colonistGlobal = w.GlobalCell(group[0].Position);
            var (ox, oz) = MinimapWorld.Origin;
            var worldPoint = Minimap.PointAt(worldView, image, new Vector2((colonistGlobal.x + .5f) / GlobalGrid.ChunkSize - ox, (colonistGlobal.z + .5f) / GlobalGrid.ChunkSize - oz));
            var worldCell = MinimapWorld.CellAt(worldView, image, worldPoint);
            bool jumps = MinimapWorld.LocalOf(w, worldCell, out var worldLocal);
            int far = MinimapWorld.Chunks / 2 + w.Slots;
            bool outside = !MinimapWorld.LocalOf(w, new IntVec3((w.OriginX - far) * GlobalGrid.ChunkSize, 0, w.OriginZ * GlobalGrid.ChunkSize), out _);
            var pixels = world.GetPixels32();
            int distinct = pixels.Distinct().Count();
            SelfTest.Check(world.width == MinimapWorld.Chunks * 2 && distinct > 1 && image.Contains(worldPoint) && jumps
                && worldLocal.DistanceTo(group[0].Position) <= worldView.Span * GlobalGrid.ChunkSize / image.width * 1.5f + 2 && outside,
                $"ui: world view paints {MinimapWorld.Chunks}x{MinimapWorld.Chunks} chunks ({distinct} colours, {MinimapWorld.RiverSegments} river and {MinimapWorld.RoadSegments} road links, {MinimapWorld.BuildMilliseconds:F1} ms), " +
                $"a click on the colonist lands near it ({worldLocal} vs {group[0].Position}), and a click outside the window does nothing");
            SelfTest.Info($"ui: world view {MinimapWorld.Describe(colonistGlobal)}");
            MinimapSettings.Size = 420;
            foreach (var wait in Screenshot("ui_minimap_world", group[0].Position, 30)) yield return wait;
            MinimapSettings.Size = MinimapSettings.DefaultSize;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            MinimapSettings.WorldView = false;
            MinimapWorld.ZoomIndex = 1;

            // Anchor freezes the view; Return brings the camera back.
            Minimap.ToggleAnchor(w);
            CylinderRender.GetGlobalViewCenter(w, out float ax, out float az);
            var anchored = Minimap.View(w);
            CylinderRender.JumpCameraGlobal(w, ax + 60, az + 20);
            bool frozen = Minimap.View(w) == anchored;
            Minimap.ReturnToAnchor(w);
            CylinderRender.GetGlobalViewCenter(w, out float rx, out float rz);
            SelfTest.Check(frozen && Math.Abs(rx - ax) < .5f && Math.Abs(rz - az) < .5f, $"ui: anchor freezes the minimap view and Return restores the camera ({rx:F1},{rz:F1} vs {ax:F1},{az:F1})");
            Minimap.ToggleAnchor(w);
            SelfTest.Check(Minimap.Anchor == null, "ui: anchor releases");
            MinimapSettings.ZoomIndex = 0;

            // Finder marks every wall like the selected one.
            Find.Selector.ClearSelection(); Find.Selector.Select(walls[0], false);
            MinimapMarkers.ToggleFinder(w.map);
            var wallSpots = walls.Select(t => new Vector2(t.Position.x + .5f, t.Position.z + .5f)).ToList();
            SelfTest.Check(MinimapMarkers.FinderDef == walls[0].def && wallSpots.All(MinimapMarkers.Found.Contains), $"ui: finder marks all {walls.Count} walls ({MinimapMarkers.Found.Count} found)");
            foreach (var wait in Screenshot("ui_minimap_finder", center, 40)) yield return wait;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            MinimapMarkers.ToggleFinder(w.map);
            SelfTest.Check(MinimapMarkers.FinderDef == null && MinimapMarkers.Found.Count == 0, "ui: finder clears");
            Find.Selector.ClearSelection();

            // Pings: player pings through the single entry point, attack pings from hostile damage, both expire.
            MinimapPings.Active.Clear();
            MinimapPings.PingLocal(w, group[1].Position, PingKind.Player);
            var ping = MinimapPings.Active.SingleOrDefault();
            SelfTest.Check(ping.Kind == PingKind.Player && ping.MapId == w.map.uniqueID && ping.Global == w.GlobalCell(group[1].Position)
                && Minimap.Current(w, ping.Global, out var pinged) && pinged == group[1].Position, "ui: ping stores the global cell and maps back to the pinged cell");
            var attacker = PawnGenerator.GeneratePawn(new PawnGenerationRequest(enemy.RandomPawnKind(), enemy));
            walls[0].TakeDamage(new DamageInfo(DamageDefOf.Blunt, 1, instigator: attacker));
            walls[0].TakeDamage(new DamageInfo(DamageDefOf.Blunt, 1, instigator: attacker));
            group[0].TakeDamage(new DamageInfo(DamageDefOf.Blunt, 0, instigator: group[1]));
            SelfTest.Check(MinimapPings.Active.Count(p => p.Kind == PingKind.Attack) == 1,
                $"ui: hostile damage to a wall raises one attack ping, friendly damage none ({MinimapPings.Active.Count(p => p.Kind == PingKind.Attack)})");
            attacker.Destroy();
            foreach (var wait in Screenshot("ui_minimap_ping", group[1].Position, 30)) yield return wait;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            yield return Seconds(MinimapPings.Seconds + .3f);
            MinimapPings.Expire();
            SelfTest.Check(MinimapPings.Active.Count == 0, "ui: pings expire");

            // Comms mode: no signal without a powered console, signal with one.
            MinimapSettings.Mode = MinimapMode.CommsConsole;
            bool before = Minimap.HasSignal(w.map, force: true);
            var console = (Building_CommsConsole)ThingMaker.MakeThing(ThingDefOf.CommsConsole);
            console.SetFaction(Faction.OfPlayer);
            var consoleCell = CellFinder.RandomClosewalkCellNear(center + new IntVec3(0, 0, 14), w.map, 6, c => GenConstruct.CanPlaceBlueprintAt(ThingDefOf.CommsConsole, c, Rot4.North, w.map).Accepted);
            GenSpawn.Spawn(console, consoleCell, w.map);
            fixtures.Add(console);
            console.GetComp<CompPowerTrader>().PowerOn = false;
            bool unpowered = Minimap.HasSignal(w.map, force: true);
            foreach (var wait in Screenshot("ui_minimap_nosignal", center, 40)) yield return wait;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            console.GetComp<CompPowerTrader>().PowerOn = true;
            bool powered = Minimap.HasSignal(w.map, force: true);
            SelfTest.Check(!before && !unpowered && powered, $"ui: comms mode has no signal without a powered console ({before}/{unpowered}) and signal with one ({powered})");
            MinimapSettings.Mode = MinimapMode.Free;

            // Undocked panel stays on screen; docking returns it to the corner.
            MinimapSettings.Docked = false; MinimapSettings.FloatX = 99999; MinimapSettings.FloatY = -50; MinimapSettings.Size = MinimapSettings.MaxSize;
            var floating = Minimap.Panel(float.MaxValue);
            SelfTest.Check(floating.xMin >= 0 && floating.yMin >= 0 && floating.xMax <= UI.screenWidth && floating.yMax <= UI.screenHeight,
                $"ui: dragged and resized minimap stays on screen ({floating})");
            MinimapSettings.Docked = true; MinimapSettings.Size = MinimapSettings.DefaultSize;
            SelfTest.Check(Minimap.Panel(float.MaxValue).xMax == UI.screenWidth - 12, "ui: docked minimap returns to the corner");

            // Settings round-trip through the same Scribe calls the mod settings file uses.
            string file = Path.Combine(Path.GetTempPath(), "OpenWorld_minimap_selftest.xml");
            MinimapSettings.Mode = MinimapMode.CommsConsole; MinimapSettings.Size = 321; MinimapSettings.PingButton = 3; MinimapSettings.ZoomIndex = 2;
            MinimapSettings.Style(MarkerKind.Prisoner).Shape = MarkerShape.Triangle; MinimapSettings.Style(MarkerKind.Prisoner).Show = false;
            MinimapSettings.Style(MarkerKind.Prisoner).Color = new UnityEngine.Color(.1f, .2f, .9f);
            MinimapSettings.Palette[(int)PaletteSlot.Water] = new UnityEngine.Color(.9f, .1f, .1f);
            SaveMinimapSettings(file);
            // Settings files from 0.2.x still carry the removed "Real plant colour" option; they must load cleanly.
            File.WriteAllText(file, File.ReadAllText(file).Replace("</MinimapSelfTest>", "  <minimapRealPlants>True</minimapRealPlants>\n</MinimapSelfTest>"));
            MinimapSettings.Reset();
            LoadMinimapSettings(file);
            var prisonerStyle = MinimapSettings.Style(MarkerKind.Prisoner);
            SelfTest.Check(MinimapSettings.Mode == MinimapMode.CommsConsole && MinimapSettings.Size == 321 && MinimapSettings.PingButton == 3 && MinimapSettings.ZoomIndex == 2
                && prisonerStyle.Shape == MarkerShape.Triangle && !prisonerStyle.Show && Math.Abs(prisonerStyle.Color.b - .9f) < .01f
                && Math.Abs(MinimapSettings.Colour(PaletteSlot.Water).r - .9f) < .01f, "ui: minimap settings survive a save and load");
            File.Delete(file);
            MinimapSettings.Reset();
            Minimap.SettingsOpen = true;
            foreach (var wait in Screenshot("ui_minimap_settings", center, 40)) yield return wait;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            Minimap.SettingsOpen = false;
            var dialog = new Dialog_MinimapSettings();
            Find.WindowStack.Add(dialog);
            foreach (var wait in Screenshot("ui_minimap_settings_dialog", center, 40)) yield return wait;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            dialog.Close(false);

            foreach (var t in fixtures) if (!t.Destroyed) t.Destroy();
            LoadMinimapSettings(saved);
            File.Delete(saved);
            Minimap.Invalidate();
        }

        static void SaveMinimapSettings(string file)
        {
            Scribe.saver.InitSaving(file, "MinimapSelfTest");
            MinimapSettings.ExposeData();
            Scribe.saver.FinalizeSaving();
        }

        static void LoadMinimapSettings(string file)
        {
            Scribe.loader.InitLoading(file);
            MinimapSettings.ExposeData();
            Scribe.loader.FinalizeLoading();
        }
    }
}
