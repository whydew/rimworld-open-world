using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace OpenWorld
{
    /// <summary>
    /// Keeps drafted right-click movement, float-menu targeting, and multi-pawn drag-goto working across
    /// ring-buffer seams, and allows drafted pawns to click-move into previously discovered (frozen) areas.
    /// </summary>
    public static class DraftedMove
    {
        [HarmonyPatch(typeof(Selector), "HandleMapClicks")]
        static class Patch_SelectorRightClick
        {
            static readonly FieldInfo dragBoxStart = AccessTools.Field(typeof(DragBox), nameof(DragBox.start));
            static readonly MethodInfo mouseMapPos = AccessTools.Method(typeof(UI), nameof(UI.MouseMapPosition));
            static readonly MethodInfo localMouseMapPos = AccessTools.Method(typeof(CylinderRender), nameof(CylinderRender.LocalMouseMapPosition));

            static bool Prefix(Selector __instance)
            {
                if (Event.current.type != EventType.MouseDown || Event.current.button != 1) return true;
                var selectedPawns = __instance.SelectedPawns;
                if (!selectedPawns.Any()) return true;
                if (!CylinderRender.TryResolveMouse(UI.MouseMapPosition(), out var w, out var globalCell, out var chunk, out bool owned, out _))
                    return true;
                if (w == null || owned) return true;

                if (!w.Fixed && FrozenChunks.IsDiscovered(w, chunk.x, chunk.z, out _))
                {
                    var drafted = selectedPawns
                        .Where(p => p.Spawned && p.Map == w.map && p.Drafted && p.CanTakeOrder &&
                            FloatMenuMakerMap.ShouldGenerateFloatMenuForPawn(p).Accepted)
                        .ToList();
                    if (drafted.Count > 0)
                    {
                        MpSync.Walk(w.map, drafted, globalCell);
                        Event.current.Use();
                        return false;
                    }
                }
                return true;
            }

            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var list = new List<CodeInstruction>(code);
                int replaced = 0;
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].Calls(mouseMapPos))
                    {
                        bool isDragBoxStart = i + 1 < list.Count && list[i + 1].StoresField(dragBoxStart);
                        if (!isDragBoxStart)
                        {
                            list[i].operand = localMouseMapPos;
                            replaced++;
                        }
                    }
                }
                if (replaced != 2) Log.Error($"[OpenWorld] Selector.HandleMapClicks transpiler expected 2 right-click UI.MouseMapPosition calls, replaced {replaced}");
                return list;
            }
        }

        [HarmonyPatch]
        static class Patch_LocalMouseMapPosition
        {
            static readonly MethodInfo mouseMapPos = AccessTools.Method(typeof(UI), nameof(UI.MouseMapPosition));
            static readonly MethodInfo localMouseMapPos = AccessTools.Method(typeof(CylinderRender), nameof(CylinderRender.LocalMouseMapPosition));

            static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(GenUI), nameof(GenUI.ThingsUnderMouse));
                yield return AccessTools.Method(typeof(GenUI), nameof(GenUI.TargetsAtMouse));
                yield return AccessTools.Method(typeof(GenUI), "CompareThingsByDistanceToMousePointer");
                var sel = AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(Selector), "SelectableObjectsUnderMouse"));
                if (sel != null) yield return sel;
                else Log.Error("[OpenWorld] Could not find Selector.SelectableObjectsUnderMouse MoveNext");
            }

            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase original)
            {
                int replaced = 0;
                foreach (var ins in code)
                {
                    if (ins.Calls(mouseMapPos))
                    {
                        ins.operand = localMouseMapPos;
                        replaced++;
                    }
                    yield return ins;
                }
                if (replaced == 0) Log.Error($"[OpenWorld] {original.DeclaringType?.Name}.{original.Name} transpiler found no UI.MouseMapPosition calls");
            }
        }

        [HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.TryTakeOrderedJob))]
        static class Patch_CancelWalkOnJob
        {
            static void Postfix(Pawn ___pawn)
            {
                if (!Window.IssuingWalkJob && !Mp.Sending) ___pawn?.Map?.GetComponent<Window>()?.CancelWalk(___pawn);
            }
        }

        [HarmonyPatch(typeof(FloatMenuOptionProvider_DraftedMove), nameof(FloatMenuOptionProvider_DraftedMove.PawnGotoAction))]
        static class Patch_CancelWalkOnGoto
        {
            // In multiplayer the goto's synced TryTakeOrderedJob cancels the walk (Patch_CancelWalkOnJob).
            static void Postfix(Pawn pawn) { if (!Mp.Sending) pawn?.Map?.GetComponent<Window>()?.CancelWalk(pawn); }
        }

        [HarmonyPatch(typeof(Pawn_DraftController), nameof(Pawn_DraftController.Drafted), MethodType.Setter)]
        static class Patch_CancelWalkOnUndraft
        {
            static void Postfix(Pawn ___pawn, bool value)
            {
                if (!value && !Mp.Sending) ___pawn?.Map?.GetComponent<Window>()?.CancelWalk(___pawn);
            }
        }

        [HarmonyPatch(typeof(MultiPawnGotoController))]
        static class Patch_MultiPawnGotoController
        {
            static readonly AccessTools.FieldRef<MultiPawnGotoController, bool> mcActive =
                AccessTools.FieldRefAccess<MultiPawnGotoController, bool>("active");
            static readonly AccessTools.FieldRef<MultiPawnGotoController, IntVec3> mcStart =
                AccessTools.FieldRefAccess<MultiPawnGotoController, IntVec3>("start");
            static readonly AccessTools.FieldRef<MultiPawnGotoController, IntVec3> mcEnd =
                AccessTools.FieldRefAccess<MultiPawnGotoController, IntVec3>("end");
            static readonly AccessTools.FieldRef<MultiPawnGotoController, List<Pawn>> mcPawns =
                AccessTools.FieldRefAccess<MultiPawnGotoController, List<Pawn>>("pawns");
            static readonly AccessTools.FieldRef<MultiPawnGotoController, List<IntVec3>> mcDests =
                AccessTools.FieldRefAccess<MultiPawnGotoController, List<IntVec3>>("dests");
            static readonly AccessTools.FieldRef<Material> gotoCircleMat =
                AccessTools.StaticFieldRefAccess<Material>(AccessTools.Field(typeof(MultiPawnGotoController), "GotoCircleMaterial"));
            static readonly AccessTools.FieldRef<Material> gotoLineMat =
                AccessTools.StaticFieldRefAccess<Material>(AccessTools.Field(typeof(MultiPawnGotoController), "GotoBetweenLineMaterial"));

            [HarmonyPatch(nameof(MultiPawnGotoController.RecomputeDestinations))]
            [HarmonyPrefix]
            static bool RecomputePrefix(MultiPawnGotoController __instance)
            {
                var pawns = mcPawns(__instance);
                if (pawns.Count == 0 || !pawns[0].Spawned) return true;
                var map = pawns[0].Map;
                if (!Cylinder.On(map)) return true;

                var start = mcStart(__instance);
                var end = mcEnd(__instance);
                if (Math.Abs(end.x - start.x) <= map.Size.x / 2 && Math.Abs(end.z - start.z) <= map.Size.z / 2)
                    return true;

                var dests = mcDests(__instance);
                for (int i = 0; i < dests.Count; i++) dests[i] = IntVec3.Invalid;

                int dx = Cylinder.DeltaX(start.x, end.x);
                int dz = Cylinder.DeltaZ(start.z, end.z);
                float denom = pawns.Count <= 1 ? 1f : pawns.Count - 1;
                for (int j = 0; j < pawns.Count; j++)
                {
                    var pawn = pawns[j];
                    if (!pawn.Spawned) continue;
                    IntVec3 root;
                    if (pawn.Map.exitMapGrid.IsExitCell(end)) root = end;
                    else
                    {
                        float t = j / denom;
                        root = Cylinder.Wrap((start.ToVector3() + new Vector3(dx, 0f, dz) * t).ToIntVec3());
                    }
                    var dest = RCellFinder.BestOrderedGotoDestNear(root, pawn, c =>
                    {
                        if (dests.Contains(c)) return false;
                        if (ModsConfig.BiotechActive && pawn.IsColonyMech && !MechanitorUtility.InMechanitorCommandRange(pawn, c)) return false;
                        return true;
                    });
                    if (ModsConfig.BiotechActive && pawn.IsColonyMech && !MechanitorUtility.InMechanitorCommandRange(pawn, dest))
                        dest = IntVec3.Invalid;
                    dests[j] = dest;
                }
                return false;
            }

            [HarmonyPatch(nameof(MultiPawnGotoController.Draw))]
            [HarmonyPrefix]
            static bool DrawPrefix(MultiPawnGotoController __instance)
            {
                if (!mcActive(__instance)) return true;
                var pawns = mcPawns(__instance);
                if (pawns.Count == 0 || !pawns[0].Spawned) return true;
                var w = CylinderRender.ActiveWindow(pawns[0].Map);
                if (w == null) return true;

                var dests = mcDests(__instance);
                var start = mcStart(__instance);
                var end = mcEnd(__instance);
                bool anyShift = (CylinderRender.TryGetSlotOffset(w, start, out int sox, out int soz) && (sox != 0 || soz != 0))
                    || (CylinderRender.TryGetSlotOffset(w, end, out int eox, out int eoz) && (eox != 0 || eoz != 0));
                if (!anyShift)
                {
                    for (int i = 0; i < dests.Count; i++)
                    {
                        if (dests[i].IsValid && CylinderRender.TryGetSlotOffset(w, dests[i], out int dx, out int dz) && (dx != 0 || dz != 0))
                        { anyShift = true; break; }
                    }
                }
                if (!anyShift) return true;

                var s = new Vector3(1.7f, 1f, 1.7f);
                float num = AltitudeLayer.MetaOverlays.AltitudeFor();
                float circleAlt = num + 0.03658537f;
                float lineAlt = num - 0.03658537f;
                var circleMat = gotoCircleMat();

                for (int i = 0; i < pawns.Count; i++)
                {
                    var pawn = pawns[i];
                    var c = dests[i];
                    if (c.IsValid && pawn.Spawned && !c.Fogged(pawn.Map) && CylinderRender.TryGetSlotOffset(w, c, out int ox, out int oz))
                    {
                        var shifted = new IntVec3(c.x + ox, c.y, c.z + oz);
                        pawn.Drawer.renderer.RenderPawnAt(shifted.ToVector3ShiftedWithAltitude(num), Rot4.South);
                        Graphics.DrawMesh(MeshPool.plane10, Matrix4x4.TRS(shifted.ToVector3ShiftedWithAltitude(circleAlt), Quaternion.identity, s), circleMat, 0);
                    }
                }
                if (CylinderRender.TryGetSlotOffset(w, start, out sox, out soz) && CylinderRender.TryGetSlotOffset(w, end, out eox, out eoz))
                {
                    var a = new IntVec3(start.x + sox, start.y, start.z + soz).ToVector3ShiftedWithAltitude(lineAlt);
                    var b = new IntVec3(end.x + eox, end.y, end.z + eoz).ToVector3ShiftedWithAltitude(lineAlt);
                    GenDraw.DrawLineBetween(a, b, gotoLineMat(), 0.9f);
                }
                return false;
            }

            [HarmonyPatch(nameof(MultiPawnGotoController.OnGUI))]
            [HarmonyPrefix]
            static bool OnGUIPrefix(MultiPawnGotoController __instance)
            {
                if (!mcActive(__instance)) return true;
                var pawns = mcPawns(__instance);
                if (pawns.Count == 0 || !pawns[0].Spawned) return true;
                var w = CylinderRender.ActiveWindow(pawns[0].Map);
                if (w == null) return true;

                var dests = mcDests(__instance);
                bool anyShift = false;
                for (int i = 0; i < dests.Count; i++)
                {
                    if (dests[i].IsValid && CylinderRender.TryGetSlotOffset(w, dests[i], out int ox, out int oz) && (ox != 0 || oz != 0))
                    { anyShift = true; break; }
                }
                if (!anyShift) return true;

                for (int i = 0; i < pawns.Count; i++)
                {
                    var pawn = pawns[i];
                    var c = dests[i];
                    if (c.IsValid && pawn.Spawned && !c.Fogged(pawn.Map) && CylinderRender.TryGetSlotOffset(w, c, out int ox, out int oz))
                    {
                        Rect rect = new IntVec3(c.x + ox, c.y, c.z + oz).ToUIRect();
                        Vector2 pos = new Vector2(rect.center.x, rect.yMax + 5f);
                        GenMapUI.DrawPawnLabel(pawn, pos, 0.5f);
                    }
                }
                return false;
            }
        }
    }
}
