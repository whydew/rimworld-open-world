using Verse;

namespace OpenWorld.Perf
{
    /// <summary>
    /// The one gate for <c>[OWTEST]</c> diagnostics outside the self-test code: they log only under a self-test
    /// (<c>-openWorldSelfTest</c>), so players' logs stay quiet and vanilla's message cap is left for real errors.
    /// Lives in Perf so the Baseline mod, which compiles this folder, can use it too.
    /// </summary>
    public static class TestLog
    {
        public static readonly bool Enabled = GenCommandLine.TryGetCommandLineArg("openWorldSelfTest", out _);

        public static void Trace(string line)
        {
            if (Enabled) Log.Message(line);
        }
    }
}
