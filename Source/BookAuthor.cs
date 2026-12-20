using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using Verse;

namespace OpenWorld
{
    // Random authors are used only to fill in book text. Vanilla generates a
    // Drifter who can become a real pawn's spouse but never enters the save.
    [HarmonyPatch(typeof(Book), nameof(Book.GenerateBook))]
    static class BookAuthor
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var original = AccessTools.Method(typeof(TaleData_Pawn), nameof(TaleData_Pawn.GenerateRandom));
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(original))
                    instruction.operand = AccessTools.Method(typeof(BookAuthor), nameof(RandomAuthor));
                yield return instruction;
            }
        }

        internal static int VerifiedAuthors;
        static TaleData_Pawn RandomAuthor(bool humanLike)
        {
            if (!humanLike || Current.ProgramState != ProgramState.Playing || Windows.All.Count == 0)
                return TaleData_Pawn.GenerateRandom(humanLike);
            var kind = PawnKindDefOf.Drifter;
            var request = new PawnGenerationRequest(kind, FactionUtility.DefaultFactionFrom(kind.defaultFactionDef),
                forceGenerateNewPawn: true, canGeneratePawnRelations: false);
            var author = PawnGenerator.GeneratePawn(request);
            if (SelfTest.Mode == "commitment" && author.relations.DirectRelations.Count == 0) VerifiedAuthors++;
            return TaleData_Pawn.GenerateFrom(author);
        }
    }
}
