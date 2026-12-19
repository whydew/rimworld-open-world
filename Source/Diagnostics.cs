using System;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    internal static class Diagnostics
    {
        internal static string Report()
        {
            var mods = LoadedModManager.RunningModsListForReading;
            var mod = mods.FirstOrDefault(m => m.PackageIdPlayerFacing == "matt.openworld");
            var conflicts = mods.SelectMany(m => (m.ModMetaData?.IncompatibleWith ?? new())
                .Where(id => mods.Any(other => string.Equals(other.PackageIdPlayerFacing, id, StringComparison.OrdinalIgnoreCase)))
                .Select(id => m.Name + " / " + id)).Distinct().ToList();
            string game = "No active colony";
            if (Current.Game != null && Current.ProgramState == ProgramState.Playing)
            {
                var windows = Windows.All;
                int loaded = windows.Sum(w => Enumerable.Range(0, w.ChunkX.Count)
                    .Count(i => (w.Owned.Count == 0 || w.Owned[i]) && !w.Pending.Contains(i)));
                var counts = (Windows: windows.Count, Loaded: loaded, Stored: ChunkStore.Current.Snapshots.Count);
                game = $"Save format {ChunkStore.Current.SaveVersion}   |   {counts.Windows} windows\n" +
                    $"{counts.Loaded} loaded chunks   |   {counts.Stored} stored chunks\n" +
                    $"Tick {Find.TickManager.TicksGame}   |   {Find.TickManager.CurTimeSpeed}   |   {(Loading.Busy ? "Streaming" : "Ready")}";
            }
            return $"Open World {mod?.ModMetaData?.ModVersion}   |   RimWorld {VersionControl.CurrentVersionString}\n" +
                $"Supported save format {ChunkStore.CurrentSaveVersion}\n{game}\nManaged memory {GC.GetTotalMemory(false) / 1048576:N0} MB\n\n" +
                $"Declared mod conflicts ({conflicts.Count})\n" + (conflicts.Count == 0 ? "None declared. Other incompatibilities are possible." : string.Join("\n", conflicts)) +
                "\n\nActive mods in load order\n" + string.Join("\n", mods.Select(m => m.PackageIdPlayerFacing));
        }

        internal sealed class Panel : Verse.Window
        {
            readonly string report = Report();
            Vector2 scroll;
            public Panel() { doCloseX = forcePause = absorbInputAroundWindow = true; }
            public override Vector2 InitialSize => new(600, Mathf.Min(660, UI.screenHeight - 40));
            public override void DoWindowContents(Rect rect)
            {
                Widgets.Label(new Rect(0, 0, rect.width - 32, 30), "Open World diagnostics");
                var view = new Rect(0, 0, rect.width - 20, Text.CalcHeight(report, rect.width - 20) + 10);
                Widgets.BeginScrollView(new Rect(0, 38, rect.width, rect.height - 88), ref scroll, view);
                Widgets.Label(view, report);
                Widgets.EndScrollView();
                if (Widgets.ButtonText(new Rect(0, rect.height - 38, rect.width, 38), "Copy report including mod list"))
                {
                    GUIUtility.systemCopyBuffer = report;
                    Messages.Message("Copied diagnostics.", MessageTypeDefOf.TaskCompletion, false);
                }
            }
        }
    }
}
