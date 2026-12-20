using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        static bool FirstGameLetter(Letter l) => l.Label.ToString() == "OpenWorld_FirstGameLetterLabel".Translate().ToString();
        static FloatMenuOption MarkerTravel(Window w) => WorldMapUi.MarkerOptions(w.map.mapPawns.FreeColonistsSpawned.ToList())
            .FirstOrDefault(o => o.Label.StartsWith("Fast travel"));

        // Feed camera-space positions through the normal mouse, drag preview and placement paths.
        static UnityEngine.Vector3? areaMouse;
        internal static void AreaMousePostfix(ref UnityEngine.Vector3 __result)
        {
            if (areaMouse.HasValue) __result = areaMouse.Value;
        }

        static void CheckAreaDrag(Window w, int gx, int gz)
        {
            CylinderRender.GetActiveBase(w, out int bx, out int bz);
            var manager = Find.DesignatorManager;
            var dragger = manager.Dragger;
            var expected = new HashSet<IntVec3>();
            for (int z = gz - 2; z <= gz + 2; z++)
                for (int x = gx - 2; x <= gx + 2; x++)
                    expected.Add(w.LocalCell(new IntVec3(x, 0, z)));
            var home = w.map.areaManager.Home;
            var saved = expected.Where(c => home[c]).ToList();
            try
            {
                foreach (var c in expected) home[c] = false;
                var expand = new Designator_AreaHomeExpand();
                manager.Select(expand);
                areaMouse = new UnityEngine.Vector3(gx - bx - 1.5f, 0, gz - bz - 1.5f);
                dragger.StartDrag();
                areaMouse = new UnityEngine.Vector3(w.OriginX * GlobalGrid.ChunkSize - bx - 1, 0, gz - bz);
                dragger.DraggerUpdate();
                var preview = Traverse.Create(dragger).Field<List<IntVec3>>("tmpHighlightCells").Value;
                SelfTest.Check(dragger.CellBuffer.Count <= 1 && preview.Count == 0,
                    "ui: dragging into unloaded terrain produces no Home preview or oversized rectangle");
                areaMouse = new UnityEngine.Vector3(gx - bx + 2.5f, 0, gz - bz + 2.5f);
                dragger.DraggerUpdate();
                var cells = dragger.DragCells;
                SelfTest.Check(preview.Count == expected.Count && expected.SetEquals(preview.Select(c =>
                    w.LocalCell(new IntVec3(c.x + bx, 0, c.z + bz)))),
                    $"ui: Home preview spans wrap edge ({preview.Count}/25)");
                if (SelfTest.Check(cells.Count == expected.Count && expected.SetEquals(cells),
                    $"ui: Home drag selects exactly 5x5 across wrap edge ({cells.Count}/25)"))
                {
                    expand.DesignateMultiCell(cells);
                    SelfTest.Check(expected.All(c => home[c]), "ui: Home painted on both sides of wrap edge");
                }
            }
            finally
            {
                areaMouse = null;
                manager.Deselect();
                foreach (var c in expected) home[c] = false;
                foreach (var c in saved) home[c] = true;
            }
        }

        public static IEnumerable<Func<bool>> Ui()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            Windows.AutoSplit = Windows.AutoMerge = false; CatchUp.Enabled = false;
            var w = Find.CurrentMap.GetComponent<Window>(); w.AutoMove = false;
            var group = w.map.mapPawns.FreeColonistsSpawned.ToList();
            if (!SelfTest.Check(group.Count >= 2, "ui: start group has colonists")) yield break;
            var grid = GlobalGrid.Current;
            var preview = StartSitePreview.DescribeTile(w.map.Tile, grid.CircumferenceCells, grid.LatitudeCells);
            SelfTest.Check(preview.Contains("cells") && (preview.Contains("On foot") || preview.Contains("No reachable settlements")),
                "ui: landing site distances and travel estimate " + preview.Replace('\n', ' '));
            var welcome = Find.LetterStack.LettersListForReading.Where(FirstGameLetter).ToList();
            SelfTest.Check(welcome.Count == 1 && welcome[0].def == LetterDefOf.PositiveEvent, "ui: new game shows one positive first-game letter");
            string guidance = (welcome.FirstOrDefault() as ChoiceLetter)?.Text.ToString() ?? "";
            SelfTest.Check(guidance.Contains($"{w.Size}x{w.Size} cells") && guidance.Contains($"{Windows.LinkDistance + 1} or more chunks can split")
                && guidance.Contains("positions matter near chunk borders") && guidance.Contains("chunk loaders in between"),
                "ui: letter explains window size, possible splits, border positions and intermediate anchors");
            SelfTest.Check(OpenWorldMod.Presets.Length == 3 && OpenWorldMod.Presets.All(p => p.Slots >= Window.MinRingSlots && p.Slots <= Window.MaxRingSlots)
                && OpenWorldMod.Presets.Any(p => p.Slots == Window.DefaultRingSlots), "ui: render distance presets are in range and include the default");
            var settings = new Dialog_ModSettings(LoadedModManager.GetMod<OpenWorldMod>());
            Find.WindowStack.Add(settings);
            foreach (var wait in Screenshot("ui_settings", group[0].Position, 40)) yield return wait;
            SelfTest.Check(LoadedModManager.GetMod<OpenWorldMod>().SettingsHeight > 400,
                "ui: settings use a continuous scrolling column through the final controls");
            // A changed slider shows that this colony keeps its size.
            int savedSlots = Window.SettingSlots; Window.SettingSlots = savedSlots == Window.MinRingSlots ? savedSlots + 2 : Window.MinRingSlots;
            SelfTest.Check(Window.LiveRingSlots() == w.Slots && Window.RingSlots == w.Slots, $"ui: running colony keeps {w.Slots} chunks after the setting changed");
            foreach (var wait in Screenshot("ui_settings_changed", group[0].Position, 40)) yield return wait;
            Window.SettingSlots = savedSlots;
            settings.Close(false);
            var (activeWindows, loadedChunks, storedChunks) = PerformanceUi.ReadCounts();
            SelfTest.Check(activeWindows == 1 && loadedChunks == w.Slots * w.Slots && storedChunks == 0,
                $"ui: diagnostics report one start window, {w.Slots * w.Slots} loaded chunks and no snapshots ({activeWindows}/{loadedChunks}/{storedChunks})");
            bool savedDiagnostics = PerformanceUi.ShowDiagnostics;
            PerformanceUi.ShowDiagnostics = true;
            try
            {
                foreach (var wait in Screenshot("ui_chunk_diagnostics", group[0].Position, 40)) yield return wait;
            }
            finally { PerformanceUi.ShowDiagnostics = savedDiagnostics; }
            Destinations.Current.Ensure();
            var home = Destinations.Current.Entries.Single(d => d.Landing);
            var places = Places.Options();
            SelfTest.Check(places.Count == Destinations.Current.Entries.Count(d => d.Discovered) && places[0].Label == home.Name + "  (0 chunks away)",
                $"ui: discovered places list starts with the landing site beside the group ({places.Count} places, first '{places[0].Label}')");
            bool savedFastTravel = FastTravel.Enabled;
            SelfTest.Check(!FastTravel.Enabled && MarkerTravel(w) == null && FastTravel.GroupOptions(home).All(o => o.Disabled),
                "ui: fast travel disabled by default in marker and destination menus");
            FastTravel.Enabled = true;
            try
            {
            SelfTest.Check(group.All(p => !p.GetGizmos().OfType<Command>().Any(g => g.defaultLabel == "Fast travel")), "ui: colonists have no fast travel gizmo");
            SelfTest.Check(MarkerTravel(w) != null, "ui: start group's colonist marker offers fast travel");
            SelfTest.Check(WorldMapUi.HiddenParent(w.map.Parent) && !w.map.Parent.SelectableNow && ExpandableWorldObjectsUtility.HiddenByRules(w.map.Parent),
                "ui: start window's colony settlement is hidden and unselectable on the world map");
            SelfTest.Check(FastTravel.GroupOptions(home).Any(o => o.Disabled && o.Label.Contains(FastTravel.Refusal(w, home))),
                "ui: destination menu explains why the nearby group cannot travel");

            var chunk = w.SlotRect(home.Chunk.x, home.Chunk.z);
            var center = chunk.CenterCell;
            // Span several minimap samples and keep the base clear of the starting pawns' markers.
            var rect = CellRect.CenteredOn(center + new IntVec3(17, 0, -17), 13);
            ClearFixture(w.map, rect);
            foreach (var c in rect)
            {
                w.map.terrainGrid.SetTerrain(c, TerrainDefOf.Concrete);
                w.map.fogGrid.Unfog(c);
            }
            var walls = rect.EdgeCells.Where(c => c.x == rect.minX || c.z == rect.maxZ)
                .Select(c => Place(ThingDefOf.Wall, ThingDefOf.BlocksGranite, c)).ToList();
            var bed = Place(ThingDefOf.Bed, ThingDefOf.WoodLog, rect.CenterCell);
            var steel = ThingMaker.MakeThing(ThingDefOf.Steel); steel.stackCount = 25;
            GenSpawn.Spawn(steel, rect.CenterCell + IntVec3.East, w.map);
            Thing Place(ThingDef def, ThingDef material, IntVec3 c)
            {
                var b = ThingMaker.MakeThing(def, material);
                b.SetFaction(Faction.OfPlayer);
                return GenSpawn.Spawn(b, c, w.map);
            }
            w.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            var ui = WorldMapUi.Current; ui.Refresh(true);
            SelfTest.Check(ui.Colonists.Count == group.Count && ui.Colonists.All(m =>
                group.Contains(m.Pawn) && m.Cell == w.GlobalCell(m.Pawn.Position) &&
                UnityEngine.Vector3.Dot(m.Point.normalized, GlobalGrid.Current.DirectionOfCell(m.Cell.x + .5f, m.Cell.z + .5f)) > .999999f),
                "ui: marker positions match each colonist's exact global cell");
            float expectedWealth = walls.Sum(t => t.MarketValue) + bed.MarketValue + steel.MarketValue * steel.stackCount;
            if (!SelfTest.Check(ui.Base?.Loaded == w && ui.Base.State == WorldBase.SimulationState.Active && ui.Base.Buildings >= walls.Count + 1 && ui.Base.Chunks >= 1
                && ui.Base.Colonists > 0 && ui.Base.Wealth >= expectedWealth - .01f,
                $"ui: loaded base has fixture buildings, colonists and plausible wealth ({ui.Base?.Wealth:F2} >= {expectedWealth:F2})")) yield break;
            float wealth = ui.Base.Wealth; var baseChunk = ui.Base.Arrival;
            void RightClick()
            {
                Find.WorldSelector.ClearSelection();
                var click = new UnityEngine.Event { type = UnityEngine.EventType.MouseDown, button = 1 };
                ui.Click(click, home.Tile);
                SelfTest.Check(click.type == UnityEngine.EventType.Used, "ui: right click consumed by places menu");
            }
            void Choose(string label)
            {
                var menu = Find.WindowStack.Windows.OfType<FloatMenu>().Last();
                var options = Traverse.Create(menu).Field("options").GetValue<List<FloatMenuOption>>();
                var option = options.SingleOrDefault(o => o.Label.StartsWith(label, StringComparison.Ordinal))
                    ?? throw new InvalidOperationException($"Missing {label} among {string.Join(", ", options.Select(o => o.Label))}");
                if (option.Disabled) throw new InvalidOperationException("Menu disabled: " + label);
                option.Chosen(false, menu);
                menu.Close(false);
            }
            void Manage(string action)
            {
                RightClick();
                Choose("Manage home");
                Choose((ui.places.SingleOrDefault(p => p.Site)?.Name ?? "Outpost") + " (");
                Choose(action);
            }
            OpenWorld(home.Tile);
            yield return Frames(20);
            Manage("Make primary home");
            var primary = ui.Primary;
            Manage("Rename...");
            Find.WindowStack.Windows.OfType<WorldMapUi.NamePlace>().Last().Submit("Greenfield");
            RightClick();
            Choose("Add map marker");
            Find.WindowStack.Windows.OfType<WorldMapUi.NamePlace>().Last().Submit("Prospect");
            RightClick();
            Choose("Rename Prospect");
            Find.WindowStack.Windows.OfType<WorldMapUi.NamePlace>().Last().Submit("Ore");
            Find.World.renderer.wantedMode = WorldRenderMode.None;
            yield return Frames(20);
            ui.Refresh(true);
            SelfTest.Check(ui.Base.Name == "Greenfield" && Departure.Risk(w, null) != null, "ui: named home has departure warning");
            bool continued = false;
            var away = new Destination { Name = "Test outpost", Chunk = w.Center + new IntVec3(30, 0, 0), Discovered = true };
            FastTravel.GroupOptions(away).Single(o => !o.Disabled).Chosen(false, null);
            SelfTest.Check(!Loading.Busy, "ui: fast travel waits for a departure decision");
            var warning = Find.WindowStack.WindowOfType<Dialog_MessageBox>();
            if (SelfTest.Check(warning?.buttonBText == "Stay", "ui: can cancel a departure"))
            {
                warning.buttonBAction(); warning.Close();
                SelfTest.Check(!Loading.Busy && !continued && !Departure.Confirm(w, null, () => continued = true), "ui: Stay cancels without suppressing the next trip");
                warning = Find.WindowStack.WindowOfType<Dialog_MessageBox>();
                warning.buttonAAction(); warning.Close();
                SelfTest.Check(continued, "ui: Continue resumes travel");
            }
            SelfTest.Check(Diagnostics.Report().Contains("matt.openworld"), "ui: diagnostics include active mod list");

            Minimap.Enabled = true;
            var minimap = MinimapImage.Build(w);
            MinimapImage.Texture(w);
            SelfTest.Check(minimap.width == w.Size && minimap.height == w.Size && MinimapImage.StepMilliseconds < MinimapImage.FrameBudgetMs * 2 + 1,
                $"ui: minimap {minimap.width}x{minimap.height} at one pixel per cell, full build {MinimapImage.BuildMilliseconds:F1} ms, per-frame repaint {MinimapImage.StepMilliseconds:F2} ms");
            UnityEngine.Color PixelAt(IntVec3 cell) => minimap.GetPixel(cell.x, cell.z);
            var wallPixel = PixelAt(walls[0].Position);
            var bedPixel = PixelAt(bed.Position);
            var floorPixel = PixelAt(rect.CenterCell + new IntVec3(4, 0, -4));
            SelfTest.Check(wallPixel.grayscale > bedPixel.grayscale && bedPixel.grayscale > floorPixel.grayscale,
                $"ui: minimap distinguishes walls ({wallPixel.grayscale:F2}), furniture ({bedPixel.grayscale:F2}) and floor ({floorPixel.grayscale:F2})");
            SelfTest.Check(group.All(p =>
            {
                var offset = Minimap.Offset(w, p.Position);
                var global = w.GlobalCell(p.Position);
                return offset.x == global.x - w.OriginX * 50 && offset.z == global.z - w.OriginZ * 50
                    && Minimap.Local(w, offset.x, offset.z) == p.Position;
            }), "ui: minimap positions and camera clicks round-trip in window coordinates");
            {
                var reporter = group[0]; var offset = Minimap.Offset(w, reporter.Position); var at = Windows.Chunk(w, reporter);
                string report = Minimap.LocationReport(w, offset.x, offset.z), saved = UnityEngine.GUIUtility.systemCopyBuffer;
                Minimap.CopyLocation(w, offset.x, offset.z); string copied = UnityEngine.GUIUtility.systemCopyBuffer; UnityEngine.GUIUtility.systemCopyBuffer = saved;
                SelfTest.Check(report.Contains($"chunk=({GlobalGrid.Mod(at.x, GlobalGrid.Current.CircumferenceChunks)},{at.z})") && report.Contains("local=" + reporter.Position) && report.Contains("owned=True") && copied == report,
                    "ui: right-click location report names the colonist's chunk and reaches the clipboard: " + report);
            }
            {
                // A visible hostile gets a pulsing threat halo on the minimap.
                var enemy = Find.FactionManager.RandomEnemyFaction();
                var raider = PawnGenerator.GeneratePawn(new PawnGenerationRequest(enemy.RandomPawnKind(), enemy));
                var near = CellFinder.RandomClosewalkCellNear(group[0].Position + new IntVec3(8, 0, 0), w.map, 4);
                GenSpawn.Spawn(raider, near, w.map);
                Minimap.Collect(w);
                SelfTest.Check(MinimapMarkers.ThreatMarkers == 1, $"ui: minimap marks the visible raider as an active threat ({MinimapMarkers.ThreatMarkers})");
                foreach (var wait in Screenshot("ui_minimap_threat", center, 40)) yield return wait;
                raider.Destroy(); Minimap.Collect(w);
                SelfTest.Check(MinimapMarkers.ThreatMarkers == 0, "ui: threat halo clears when the raider is gone");
            }
            var baseThings = w.SlotRect(baseChunk.x, baseChunk.z).Cells.SelectMany(c => c.GetThingList(w.map)).Where(t => t.def.category is ThingCategory.Item or ThingCategory.Building).Distinct().ToDictionary(t => t.thingIDNumber, t => $"{t.def.defName}x{t.stackCount}");
            foreach (var wait in MinimapFeatures(w, group, walls, center)) yield return wait;
            var afterThings = w.SlotRect(baseChunk.x, baseChunk.z).Cells.SelectMany(c => c.GetThingList(w.map)).Where(t => t.def.category is ThingCategory.Item or ThingCategory.Building).Distinct().ToDictionary(t => t.thingIDNumber, t => $"{t.def.defName}x{t.stackCount}");
            var changedThings = afterThings.Where(t => !baseThings.TryGetValue(t.Key, out var v) || v != t.Value).Select(t => "+" + t.Value)
                .Concat(baseThings.Keys.Except(afterThings.Keys).Select(k => "-" + baseThings[k])).ToList();
            SelfTest.Check(changedThings.Count == 0, "ui: minimap checks leave the base chunk as they found it: " + string.Join(", ", changedThings.Take(20)));
            var image = new UnityEngine.Rect(500, 100, 190, 190);
            bool Hidden(float x, float y) => Minimap.CameraBox(image, new UnityEngine.Rect(x, y, 80, 50)).width == 0;
            SelfTest.Check(Hidden(10, 150) && Hidden(800, 150) && Hidden(550, 0) && Hidden(550, 340)
                && Hidden(420, 150), "ui: camera outside or touching the minimap never draws an inverted outline");
            var clipped = Minimap.CameraBox(image, new UnityEngine.Rect(480, 270, 80, 50));
            SelfTest.Check(clipped == new UnityEngine.Rect(500, 270, 60, 20)
                && Minimap.CameraBox(image, new UnityEngine.Rect(0, 0, 900, 900)) == image,
                "ui: partial and oversized camera outlines stay inside the minimap");
            void OpenWorld(PlanetTile tile)
            {
                PlanetLayer.Selected = Find.WorldGrid.Surface;
                Find.World.renderer.wantedMode = WorldRenderMode.Planet;
                Find.WorldCameraDriver.JumpTo(tile);
            }
            OpenWorld(home.Tile);
            Find.WorldSelector.ClearSelection();
            ui.ShowBaseForTest = true;
            foreach (var wait in Screenshot("ui_world", center, 40)) yield return wait;
            ui.ShowBaseForTest = false;
            Find.World.renderer.wantedMode = WorldRenderMode.None;
            Messages.Clear();
            foreach (var wait in Screenshot("ui_minimap", center, 40)) yield return wait;
            // A tall vanilla alert/letter stack moves the minimap left of the 154 px alert column instead of under it.
            SelfTest.Check(Minimap.Panel(float.MaxValue).xMax == UI.screenWidth - 12, "ui: minimap sits in the top-right corner with a short alert stack");
            for (int i = 0; i < 20; i++) Find.LetterStack.ReceiveLetter("OW test letter " + i, "Self-test letter.", LetterDefOf.NeutralEvent, playSound: false);
            foreach (var wait in Screenshot("ui_minimap_letters", center, 40)) yield return wait;
            var crowded = Minimap.Panel(Minimap.RightStackTop);
            SelfTest.Check(Minimap.RightStackTop < Minimap.Panel(float.MaxValue).yMax && crowded.xMax <= UI.screenWidth - 154,
                $"ui: minimap steps beside a tall letter stack (stack top {Minimap.RightStackTop:F0}, panel x {crowded.x:F0}-{crowded.xMax:F0})");
            foreach (var letter in Find.LetterStack.LettersListForReading.ToList()) Find.LetterStack.RemoveLetter(letter);
            Find.Selector.ClearSelection();
            FollowCam.Enabled = false;
            Minimap.ToggleFollow(w);
            SelfTest.Check(FollowCam.Enabled && Find.Selector.SingleSelectedThing == group[0], "ui: follow picks a colonist without a selection");
            Minimap.NextColonist(w);
            SelfTest.Check(FollowCam.Enabled && Find.Selector.SingleSelectedThing == group[1], "ui: next cycles the followed colonist");
            Minimap.ToggleFollow(w);
            SelfTest.Check(!FollowCam.Enabled, "ui: stop releases follow");
            // Hotkeys go through the same handler as a real key press.
            bool Press(KeyBindingDef key)
            {
                var saved = UnityEngine.Event.current;
                UnityEngine.Event.current = new UnityEngine.Event { type = UnityEngine.EventType.KeyDown, keyCode = key.MainKey };
                try { Minimap.HandleKeys(w); return UnityEngine.Event.current.type == UnityEngine.EventType.Used; }
                finally { UnityEngine.Event.current = saved; }
            }
            SelfTest.Check(OpenWorldKeys.OpenWorld_ToggleFollowCam.MainKey == UnityEngine.KeyCode.Backslash && OpenWorldKeys.OpenWorld_ToggleMinimap.MainKey == UnityEngine.KeyCode.Equals,
                "ui: follow and minimap hotkeys bound to \\ and =");
            bool followUsed = Press(OpenWorldKeys.OpenWorld_ToggleFollowCam);
            SelfTest.Check(followUsed && FollowCam.Enabled, "ui: follow hotkey starts following");
            Press(OpenWorldKeys.OpenWorld_ToggleFollowCam);
            SelfTest.Check(!FollowCam.Enabled, "ui: follow hotkey stops following");
            bool minimapUsed = Press(OpenWorldKeys.OpenWorld_ToggleMinimap);
            SelfTest.Check(minimapUsed && !Minimap.Enabled, "ui: minimap hotkey hides the minimap");
            Press(OpenWorldKeys.OpenWorld_ToggleMinimap);
            SelfTest.Check(Minimap.Enabled, "ui: minimap hotkey shows it again");
            Find.Selector.ClearSelection();
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;

            int StorageWarnings() => Find.Archive.ArchivablesListForReading.OfType<Message>()
                .Count(m => m.text == WorldBase.StoredWarning);
            int warningsBefore = StorageWarnings();
            Windows.Relocate(w, w.Center + new IntVec3(30, 0, 0));
            yield return () => !Loading.Busy;
            yield return Frames(2);
            w = group[0].Map.GetComponent<Window>();
            var snapshot = ChunkStore.Current.Snapshots.FirstOrDefault(s => s.X == baseChunk.x && s.Z == baseChunk.z);
            ui.Refresh(true);
            if (!SelfTest.Check(snapshot != null && ui.Base?.Arrival == baseChunk && ui.Base.Loaded == null &&
                ui.Base.State == WorldBase.SimulationState.Stored && ui.Base.SimulationDetails.Contains("on return")
                && ui.Base.Colonists == 0 && Math.Abs(ui.Base.Wealth - wealth) < .1f && ui.Base.Details.Contains("last seen"),
                $"ui: stored base retains its buildings and wealth ({ui.Base?.Wealth:F2}/{wealth:F2}) and displays last seen")) yield break;
            SelfTest.Check(FastTravel.GroupOptions(ui.Base.Target()).Any(o => !o.Disabled), "ui: stored base offers fast travel to the active group");
            SelfTest.Check(StorageWarnings() == warningsBefore + 1, "ui: actual transition to storage sends one warning");
            TravelInvariant("away", "ui");

            // Reproduce scrolling west to a stored chunk while the minimap shows the live window.
            MinimapSettings.Size = 330;
            CylinderRender.JumpCameraGlobal(w, (baseChunk.x + .5) * GlobalGrid.ChunkSize, (baseChunk.z + .5) * GlobalGrid.ChunkSize);
            yield return Seconds(1.5f);
            CylinderRender.GetGlobalViewCenter(w, out float cameraX, out _);
            SelfTest.Check(cameraX + Find.CameraDriver.CurrentViewRect.Width * .5f < w.OriginX * GlobalGrid.ChunkSize,
                "ui: camera is fully west of the expanded minimap");
            ScreenshotTaker.TakeNonSteamShot("owtest_ui_minimap_away");
            yield return Frames(20);
            MinimapSettings.Size = MinimapSettings.DefaultSize;
            Find.CameraDriver.JumpToCurrentMapLoc(group[0].Position);

            ulong hash = snapshot.ContentHash();
            var game = Current.Game;
            int welcomeSaved = Find.LetterStack.LettersListForReading.Count(FirstGameLetter);
            GameDataSaveLoader.SaveGame("OpenWorld_ui_selftest"); GameDataSaveLoader.LoadGame("OpenWorld_ui_selftest");
            yield return () => Current.Game != game && Current.ProgramState == ProgramState.Playing && Find.CurrentMap?.GetComponent<Window>().Initialized == true;
            SelfTest.Check(Find.LetterStack.LettersListForReading.Count(FirstGameLetter) == welcomeSaved, $"ui: reload adds no first-game letter ({welcomeSaved} saved)");
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            w = Find.CurrentMap.GetComponent<Window>(); w.AutoMove = false;
            group = w.map.mapPawns.FreeColonistsSpawned.ToList();
            snapshot = ChunkStore.Current.Snapshots.FirstOrDefault(s => s.X == baseChunk.x && s.Z == baseChunk.z);
            SelfTest.Check(snapshot?.ContentHash() == hash, "ui: base snapshot survives save/load");
            ui = WorldMapUi.Current;
            SelfTest.Check(ui.Primary == primary && primary.IsValid && ui.places.Any(p => p.Name == "Ore") && Places.Options().Any(o => o.Label.StartsWith("Ore  (")) && w.map.IsPlayerHome,
                $"ui: primary home, map marker and a live quest home survive travel and reload (home={ui.Primary}, expected={primary}, markers={ui.places.Count}, questHome={w.map.IsPlayerHome})");
            OpenWorld(home.Tile);
            yield return Frames(20);
            Manage("Abandon designation");
            ui.Refresh(true);
            SelfTest.Check(ui.Base?.Arrival != baseChunk && snapshot.ContentHash() == hash,
                "ui: abandoning excludes the outpost without deleting its contents");
            Manage("Reclaim outpost");
            Find.World.renderer.wantedMode = WorldRenderMode.None;
            yield return Frames(20);
            ui.Refresh(true);
            SelfTest.Check(ui.Base?.Arrival == baseChunk, "ui: reclaim restores the named destination");
            home = Destinations.Current.Entries.Single(d => d.Landing);
            var landingEntry = Places.Options().Single(o => o.Label.StartsWith(home.Name + "  ("));
            SelfTest.Check(landingEntry.Label.EndsWith(" away)") && landingEntry.Label.Contains("(0 chunks") == false,
                "ui: places list measures the landing site from the travelling group: " + landingEntry.Label);
            SelfTest.Check(FastTravel.GroupOptions(home).Any(o => !o.Disabled), "ui: destination menu offers travel for the group away from home");
            OpenWorld(w.map.Tile);
            yield return Frames(5);
            var command = MarkerTravel(w);
            if (!SelfTest.Check(w.map.Parent.def.defName == "OpenWorld_Window" && !w.map.Parent.SelectableNow && command != null,
                "ui: travelling group's camp is hidden and its colonist marker offers fast travel")) yield break;
            command.action();
            var targeter = Find.WorldTargeter;
            if (!SelfTest.Check(targeter.IsTargeting, "ui: world command starts tile targeting")) yield break;
            var target = new GlobalTargetInfo(new PlanetTile(home.Tile, Find.WorldGrid.Surface));
            var selector = Traverse.Create(targeter).Field<Func<GlobalTargetInfo, bool>>("canSelectTarget").Value;
            var action = Traverse.Create(targeter).Field<Func<GlobalTargetInfo, bool>>("action").Value;
            SelfTest.Check(!selector(GlobalTargetInfo.Invalid) && selector(target), "ui: world targeter accepts the discovered tile and refuses an invalid target");
            bool started = action(target);
            targeter.StopTargeting();
            Find.World.renderer.wantedMode = WorldRenderMode.None;
            if (!SelfTest.Check(started, "ui: world targeter action queues fast travel")) yield break;
            yield return () => !Loading.Busy;
            w = group[0].Map.GetComponent<Window>();
            SelfTest.Check(group.All(p => p.Map == w.map && Windows.Distance(Windows.Chunk(w, p), home.Chunk) <= 1), "ui: world travel brings the entire group home");
            TravelInvariant("returned", "ui");
            SelfTest.Check(group.All(p => p.CanReach(group[0], PathEndMode.Touch, Danger.Deadly)), "ui: returned colonists can path to one another");
            ui = WorldMapUi.Current; ui.Refresh(true);
            SelfTest.Check(ui.Base?.Loaded == w && ui.Base.Arrival == baseChunk && Math.Abs(ui.Base.Wealth - wealth) < .1f, "ui: returned base retains its wealth");

            // Overlay toggles across an interior ring-buffer wrap seam.
            if (w.OriginZ % w.Slots == 0)
            {
                w.Recycle(0, 1);
                yield return () => !Loading.Busy;
            }
            int seamZ = GlobalGrid.FloorDiv((w.OriginZ + w.Slots - 1) * 50, w.Size) * w.Size;
            int seamGx = (w.OriginX + w.Slots / 2) * 50 + 25;
            if (!SelfTest.Check(seamZ > w.OriginZ * 50 && seamZ < (w.OriginZ + w.Slots) * 50,
                $"ui: interior wrap seam z={seamZ} inside window [{w.OriginZ * 50},{(w.OriginZ + w.Slots) * 50})")) yield break;
            for (int dz = -2; dz <= 2; dz++)
                for (int dx = -2; dx <= 2; dx++)
                {
                    var c = w.LocalCell(new IntVec3(seamGx + dx, 0, seamZ + dz));
                    w.map.fogGrid.Unfog(c);
                    if (c.GetEdifice(w.map) != null) c.GetEdifice(w.map).Destroy(DestroyMode.Vanish);
                    w.map.terrainGrid.SetTerrain(c, TerrainDefOf.SoilRich);
                }
            var mudTerrain = TerrainDef.Named("Mud");
            var roofSouth = w.LocalCell(new IntVec3(seamGx - 4, 0, seamZ - 2));
            var roofNorth = w.LocalCell(new IntVec3(seamGx - 4, 0, seamZ + 2));
            foreach (var c in new[] { roofSouth, roofNorth })
            {
                w.map.fogGrid.Unfog(c);
                if (c.GetEdifice(w.map) != null) c.GetEdifice(w.map).Destroy(DestroyMode.Vanish);
                w.map.roofGrid.SetRoof(c, RoofDefOf.RoofConstructed);
                w.map.terrainGrid.SetTerrain(c, mudTerrain);
            }
            w.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();

            Traverse.Create(Find.CameraDriver).Field("rootSize").SetValue(45f);
            CylinderRender.JumpCameraGlobal(w, seamGx, seamZ);
            Find.PlaySettings.showFertilityOverlay = true;
            yield return Frames(2);
            int slotsBefore = OverlayRender.LastCellBoolSlotsDrawn;
            int nonZeroBefore = OverlayRender.LastCellBoolNonZeroSlotsDrawn;
            yield return Frames(3);
            int slotsDrawn = OverlayRender.LastCellBoolSlotsDrawn - slotsBefore;
            int nonZeroDrawn = OverlayRender.LastCellBoolNonZeroSlotsDrawn - nonZeroBefore;
            SelfTest.Check(slotsDrawn > 0 && nonZeroDrawn > 0 && slotsDrawn > nonZeroDrawn,
                $"ui: fertility overlay draws both zero-pass and wrapped-pass chunks across seam (slots={slotsDrawn}, nonZero={nonZeroDrawn})");
            yield return Seconds(1.0f);
            ScreenshotTaker.TakeNonSteamShot("owtest_ui_overlay_seam");
            SelfTest.Info($"screenshot owtest_ui_overlay_seam.png at global=({seamGx},{seamZ})");
            yield return Frames(5);
            Find.PlaySettings.showFertilityOverlay = false;
            CheckAreaDrag(w, seamGx, seamZ);

            foreach (var (label, set) in new (string, Action<bool>)[]
            {
                ("roof", v => Find.PlaySettings.showRoofOverlay = v),
                ("terrainAffordance", v => Find.PlaySettings.showTerrainAffordanceOverlay = v),
                ("temperature", v => Find.PlaySettings.showTemperatureOverlay = v),
            })
            {
                set(true);
                yield return Frames(2);
                int b = OverlayRender.LastCellBoolNonZeroSlotsDrawn;
                yield return Frames(2);
                int d = OverlayRender.LastCellBoolNonZeroSlotsDrawn - b;
                SelfTest.Check(d > 0, $"ui: {label} overlay toggle draws across wrapped seam ({d})");
                set(false);
            }

            var southCell = w.LocalCell(new IntVec3(seamGx, 0, seamZ - 1));
            var northCell = w.LocalCell(new IntVec3(seamGx, 0, seamZ));
            BeautyUtility.FillBeautyRelevantCells(southCell, w.map);
            bool beautyCrosses = BeautyUtility.beautyRelevantCells.Contains(northCell);
            var southUi = GenMapUI.LabelDrawPosFor(southCell);
            var northUi = GenMapUI.LabelDrawPosFor(northCell);
            bool bothOnScreen = southUi.x >= 0 && southUi.x <= UI.screenWidth && southUi.y >= 0 && southUi.y <= UI.screenHeight
                && northUi.x >= 0 && northUi.x <= UI.screenWidth && northUi.y >= 0 && northUi.y <= UI.screenHeight
                && UnityEngine.Vector2.Distance(southUi, northUi) < 120f;
            SelfTest.Check(beautyCrosses && bothOnScreen,
                $"ui: beauty overlay crosses wrap seam on screen (crosses={beautyCrosses}, south={southUi}, north={northUi})");

            var seamZone = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, w.map.zoneManager);
            w.map.zoneManager.RegisterZone(seamZone);
            seamZone.AddCell(southCell);
            seamZone.AddCell(northCell);
            Find.Selector.ClearSelection();
            Find.Selector.Select(seamZone, playSound: false);
            yield return Frames(2);
            Find.Selector.ClearSelection();
            seamZone.Delete();
            SelfTest.Check(SelfTest.Errors == 0, $"ui: field edges across wrap seam draw without errors ({SelfTest.Errors})");

            CatchUp.Enabled = true;
            }
            finally { FastTravel.Enabled = savedFastTravel; }
        }
    }
}
