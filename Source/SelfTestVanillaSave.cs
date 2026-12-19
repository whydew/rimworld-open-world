using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Verse;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        public static IEnumerable<Func<bool>> LegacySave()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            const string name = "OpenWorld_legacy_selftest";
            var previous = Current.Game;
            var store = ChunkStore.Current;
            SelfTest.Check(store.SaveVersion == ChunkStore.CurrentSaveVersion, "legacysave: new game has the current format");
            // Scribe omits default values. Keep the component and omit only its format marker.
            store.SaveVersion = 0;
            try { GameDataSaveLoader.SaveGame(name); }
            finally { store.SaveVersion = ChunkStore.CurrentSaveVersion; }
            string save = GenFilePaths.FilePathForSavedGame(name);
            SelfTest.Check(!File.ReadLines(save).Any(line => line.Contains("<saveVersion")), "legacysave: fixture has no saveVersion element");
            GameDataSaveLoader.LoadGame(name);
            yield return () => Current.Game != previous && Current.ProgramState == ProgramState.Playing && Find.CurrentMap != null;
            yield return Frames(30);
            SelfTest.Check(ChunkStore.Current.LoadedFromSave && ChunkStore.Current.SaveVersion == 0, "legacysave: unversioned ChunkStore loaded");
            SelfTest.Check(Log.Messages.Any(m => m.type == LogMessageType.Warning && m.text.Contains("[OpenWorld] This Open World save has no format marker")),
                "legacysave: unsupported format warning logged");
            SelfTest.Check(Windows.IsWindow(Find.CurrentMap) && Find.WindowStack.WindowOfType<Dialog_MessageBox>() == null,
                "legacysave: window playable without the new-game dialog");
            GameDataSaveLoader.SaveGame("OpenWorld_migrated");
            SelfTest.Check(File.ReadLines(GenFilePaths.FilePathForSavedGame("OpenWorld_migrated"))
                .Any(line => line.Contains($"<saveVersion>{ChunkStore.CurrentSaveVersion}</saveVersion>")),
                "legacysave: re-saving migrates the old colony to the current format");
        }

        // Loads a colony saved with Open World disabled (-FixtureSave): the mod must refuse it with a message and leave the file alone.
        public static IEnumerable<Func<bool>> VanillaSave()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            const string name = "OpenWorldFixture";
            var file = GenFilePaths.FilePathForSavedGame(name);
            string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
            var previous = Current.Game;
            GameDataSaveLoader.LoadGame(name);
            yield return () => Current.Game != previous && Current.ProgramState == ProgramState.Playing && Find.WindowStack.WindowOfType<Dialog_MessageBox>() != null;
            var dialog = Find.WindowStack.WindowOfType<Dialog_MessageBox>();
            SelfTest.Check(dialog.title == "Open World needs a new game", $"vanillasave: needs-a-new-game message shown ('{dialog.title}')");
            SelfTest.Check(!ChunkStore.Current.LoadedFromSave && ChunkStore.Current.SaveVersion == 0 && Find.Maps.Count > 0 && !Find.Maps.Any(Windows.IsWindow),
                $"vanillasave: save has no Open World data and no window maps ({Find.Maps.Count} maps)");
            foreach (var wait in Screenshot("vanillasave_message", Find.CurrentMap.Center, 30)) yield return wait;
            int tick = Find.TickManager.TicksGame;
            yield return Seconds(2);
            SelfTest.Check(Find.TickManager.TicksGame == tick && dialog.IsOpen, "vanillasave: game stays paused behind the message");
            dialog.buttonAAction();
            yield return () => Current.ProgramState == ProgramState.Entry && Current.Game == null;
            SelfTest.Check(hash == Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))), "vanillasave: main menu reached and save file unchanged");
            SelfTest.Check(SelfTest.Errors == 0, $"vanillasave: zero red errors ({SelfTest.Errors})");
        }
    }
}
