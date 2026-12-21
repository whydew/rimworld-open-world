using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace OpenWorld
{
    static class PatchBindings
    {
        internal static void Check(bool logRequested)
        {
            int count = 0, missing = 0;
            void Verify(MethodInfo patch, MethodBase target)
            {
                var info = target == null ? null : Harmony.GetPatchInfo(target);
                if (info != null && info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers)
                    .Any(p => p.owner == "matt.openworld" && p.PatchMethod == patch))
                    count++;
                else
                {
                    missing++;
                    SelfTest.Check(false, $"unbound {patch.DeclaringType.FullName}.{patch.Name} -> {target?.DeclaringType}.{target}");
                }
            }

            foreach (var type in typeof(SelfTest).Assembly.GetTypes().Where(t => t.IsDefined(typeof(HarmonyPatch), false)))
            {
                // A patch that only applies with another mod loaded opts out through Prepare, as Harmony does.
                if (AccessTools.DeclaredMethod(type, "Prepare") is { } prepare && prepare.GetParameters().Length == 0 && !(bool)prepare.Invoke(null, null)) continue;
                var defaults = HarmonyMethod.Merge(HarmonyMethodExtensions.GetFromType(type));
                var provider = AccessTools.DeclaredMethod(type, "TargetMethods");
                var targets = ((IEnumerable<MethodBase>)provider?.Invoke(null, null))?.ToArray();
                if (targets == null && AccessTools.DeclaredMethod(type, "TargetMethod") is { } single)
                    targets = new[] { (MethodBase)single.Invoke(null, null) };
                foreach (var method in AccessTools.GetDeclaredMethods(type))
                {
                    if (method.Name is not ("Prefix" or "Postfix" or "Transpiler" or "Finalizer") &&
                        !method.CustomAttributes.Any(a => a.AttributeType == typeof(HarmonyPrefix) ||
                        a.AttributeType == typeof(HarmonyPostfix) || a.AttributeType == typeof(HarmonyTranspiler) ||
                        a.AttributeType == typeof(HarmonyFinalizer))) continue;

                    if (targets != null)
                    {
                        foreach (var target in targets.DefaultIfEmpty()) Verify(method, target);
                        continue;
                    }
                    var spec = defaults.Merge(HarmonyMethod.Merge(HarmonyMethodExtensions.GetFromMethod(method)));
                    spec.methodType ??= MethodType.Normal;
                    Verify(method, spec.methodType switch
                    {
                        MethodType.Getter => AccessTools.DeclaredPropertyGetter(spec.declaringType, spec.methodName),
                        MethodType.Setter => AccessTools.DeclaredPropertySetter(spec.declaringType, spec.methodName),
                        _ => AccessTools.DeclaredMethod(spec.declaringType, spec.methodName, spec.argumentTypes)
                    });
                }
            }
            if (logRequested) Verify(AccessTools.Method(typeof(SelfTest), "WriteLogPostfix"), AccessTools.Method("Waylith.Logging.FileLog:Write"));
            SelfTest.Check(count > 0 && missing == 0, $"Harmony bindings bound={count} missing={missing}");
        }
    }
}
