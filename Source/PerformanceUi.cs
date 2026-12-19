using System.Runtime.CompilerServices;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    internal static class PerformanceUi
    {
        internal static bool ShowDiagnostics;

        sealed class DiagnosticSample
        {
            public int WarnedWindows = 1;
            public float NextRefresh;
            public string Label;
        }

        static readonly ConditionalWeakTable<Game, DiagnosticSample> samples = new();

        // Announce each new peak once per session so repeated splits stay quiet.
        internal static void ExtraWindow()
        {
            var sample = samples.GetValue(Current.Game, _ => new DiagnosticSample());
            int count = Windows.All.Count;
            if (count <= sample.WarnedWindows) return;
            sample.WarnedWindows = count;
            Messages.Message($"{count} windows are active. Each uses more memory and CPU time. Bring groups together to merge their windows.",
                RimWorld.MessageTypeDefOf.CautionInput, false);
        }

        // docs/world-map-perf-log.md: one-window recycle probes measured 4.5 GB at
        // 550 cells and 6.3 GB at 750. Model fixed overhead plus a cost per map cell.
        internal static double EstimatedPrivateMemoryGb(int slots)
        {
            int width = slots * GlobalGrid.ChunkSize;
            const double balancedArea = 550 * 550, largeArea = 750 * 750;
            return 4.5 + (6.3 - 4.5) * (width * width - balancedArea) / (largeArea - balancedArea);
        }

        internal static string MemoryLabel(int slots)
            => $"~{EstimatedPrivateMemoryGb(slots):F1} GB private memory with one window (benchmark estimate).";

        internal static (int Windows, int Loaded, int Stored) ReadCounts()
        {
            var windows = Windows.All;
            int loaded = 0;
            foreach (var window in windows)
                for (int i = 0; i < window.ChunkX.Count; i++)
                    if ((window.Owned.Count == 0 || window.Owned[i]) && !window.Pending.Contains(i))
                        loaded++;
            return (windows.Count, loaded, ChunkStore.Current.Snapshots.Count);
        }

        internal static void DrawDiagnostics(Window window)
        {
            if (!ShowDiagnostics || !window.Initialized || Event.current.type != EventType.Repaint
                || Find.UIRoot.screenshotMode.FiltersCurrentEvent) return;

            var sample = samples.GetValue(Current.Game, _ => new DiagnosticSample());
            float now = Time.realtimeSinceStartup;
            if (sample.Label == null || now >= sample.NextRefresh)
            {
                var (windows, loaded, stored) = ReadCounts();
                sample.Label = $"Active windows {windows:N0}   ·   Loaded chunks {loaded:N0}   ·   Stored chunks {stored:N0}";
                sample.NextRefresh = now + 1f;
            }

            using var text = new TextBlock(GameFont.Small, TextAnchor.MiddleCenter);
            float width = Mathf.Min(Text.CalcSize(sample.Label).x + 20, UI.screenWidth - 16);
            var panel = new Rect((UI.screenWidth - width) / 2, 106, width, 28);
            Widgets.DrawWindowBackground(panel);
            Widgets.Label(panel, sample.Label);
        }
    }
}
