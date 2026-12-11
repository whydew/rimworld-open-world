using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Verse;

namespace OpenWorld
{
    /// <summary>Diagnostic (command line -openWorldLeakScan): breadth-first walk of every static field's object graph,
    /// logging the shortest path from a static root to each removed map that is still alive.</summary>
    static class LeakScan
    {
        sealed class RefEq : IEqualityComparer<object>
        {
            public new bool Equals(object a, object b) => ReferenceEquals(a, b);
            public int GetHashCode(object o) => RuntimeHelpers.GetHashCode(o);
        }
        static readonly Dictionary<Type, FieldInfo[]> fields = new Dictionary<Type, FieldInfo[]>();
        static FieldInfo[] Fields(Type t)
        {
            if (fields.TryGetValue(t, out var f)) return f;
            var list = new List<FieldInfo>();
            for (var x = t; x != null; x = x.BaseType)
                list.AddRange(x.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                    .Where(i => !i.FieldType.IsPrimitive && !i.FieldType.IsEnum && i.FieldType != typeof(string) && !i.FieldType.IsPointer));
            return fields[t] = list.ToArray();
        }
        public static bool Enabled => GenCommandLine.CommandLineArgPassed("openWorldLeakScan");
        public static void Run(ICollection<Map> dead)
        {
            var parent = new Dictionary<object, (object from, string via)>(new RefEq());
            var queue = new Queue<object>();
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types; try { types = asm.GetTypes(); } catch { continue; }
                foreach (var t in types)
                {
                    if (t.ContainsGenericParameters) continue;
                    FieldInfo[] statics; try { statics = t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic); } catch { continue; }
                    foreach (var f in statics)
                    {
                        if (f.FieldType.IsPrimitive || f.FieldType.IsEnum || f.FieldType == typeof(string) || f.IsLiteral) continue;
                        object v; try { v = f.GetValue(null); } catch { continue; }
                        if (v == null || parent.ContainsKey(v)) continue;
                        parent[v] = (null, t.FullName + "." + f.Name); queue.Enqueue(v);
                    }
                }
            }
            int visited = 0, found = 0;
            void Visit(object from, object child, string via)
            {
                if (child == null || child is string || child is Type || child is MemberInfo || child is Delegate d && d.Target == null || parent.ContainsKey(child)) return;
                var ct = child.GetType(); if (ct.IsPrimitive || ct.IsEnum || ct.IsPointer) return;
                parent[child] = (from, via); queue.Enqueue(child);
            }
            while (queue.Count > 0 && visited < 40_000_000)
            {
                var o = queue.Dequeue(); visited++;
                if (o is Map m && dead.Contains(m))
                {
                    found++;
                    var path = new List<string>();
                    for (object x = o; x != null && path.Count < 30; x = parent[x].from) path.Add(x.GetType().Name + " <-[" + parent[x].via + "]");
                    Log.Message($"[OWTEST] leakscan map={m.uniqueID} path: {string.Join(" ", path)}");
                    continue; // don't walk through dead maps
                }
                var t = o.GetType();
                if (o is Array a)
                {
                    var et = t.GetElementType(); if (et.IsPrimitive || et.IsEnum || (et.IsValueType && Fields(et).Length == 0)) continue;
                    if (a.Rank != 1) continue;
                    for (int i = 0; i < a.Length; i++)
                    {
                        object e; try { e = a.GetValue(i); } catch { break; }
                        if (e == null) continue;
                        if (e.GetType().IsValueType) { foreach (var f in Fields(e.GetType())) { try { Visit(o, f.GetValue(e), "[" + i + "]." + f.Name); } catch { } } }
                        else Visit(o, e, "[]");
                    }
                    continue;
                }
                foreach (var f in Fields(t))
                {
                    object v; try { v = f.GetValue(o); } catch { continue; }
                    if (v != null && v.GetType().IsValueType) { foreach (var g in Fields(v.GetType())) { try { Visit(o, g.GetValue(v), f.Name + "." + g.Name); } catch { } } }
                    else Visit(o, v, f.Name);
                }
            }
            Log.Message($"[OWTEST] leakscan done visited={visited} deadMaps={dead.Count} found={found}");
        }
    }
}
