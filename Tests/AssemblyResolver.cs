using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace OpenWorld.Tests
{
    internal static class AssemblyResolver
    {
        const string RimWorldDir = @"C:\Program Files (x86)\Steam\steamapps\common\RimWorld";
        const string HarmonyPath = @"C:\Program Files (x86)\Steam\steamapps\workshop\content\294100\2009463077\1.7\Assemblies\0Harmony.dll";

        [ModuleInitializer]
        internal static void Init()
        {
            AssemblyLoadContext.Default.Resolving += (ctx, name) =>
            {
                if (name.Name == "0Harmony" && File.Exists(HarmonyPath))
                    return ctx.LoadFromAssemblyPath(HarmonyPath);
                string candidate = Path.Combine(RimWorldDir, name.Name + ".dll");
                if (File.Exists(candidate))
                    return ctx.LoadFromAssemblyPath(candidate);
                return null;
            };
        }
    }
}
