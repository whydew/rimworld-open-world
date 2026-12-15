using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Xml;
using HarmonyLib;
using RimWorld;
using Verse;

namespace OpenWorld
{
    // Compress the ordinary Scribe XML, not a reduced representation of the things.
    // Keep the original list labels and loader path so reference resolution is unchanged.
    static class SnapshotSave
    {
        static readonly AccessTools.FieldRef<ScribeSaver, XmlWriter> writer = AccessTools.FieldRefAccess<ScribeSaver, XmlWriter>("writer");

        public static void Look<T>(ref List<T> list, string label)
        {
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                using var bytes = new MemoryStream();
                // Stream XML straight into the deflater to avoid a second, uncompressed copy.
                using (var deflate = new DeflateStream(bytes, CompressionLevel.Fastest, leaveOpen: true))
                using (var xml = XmlWriter.Create(deflate, new XmlWriterSettings { OmitXmlDeclaration = true }))
                {
                    var original = writer(Scribe.saver);
                    try
                    {
                        writer(Scribe.saver) = xml;
                        Scribe_Collections.Look(ref list, label, LookMode.Deep);
                    }
                    finally { writer(Scribe.saver) = original; }
                }
                Scribe.saver.WriteElement(label + "Deflate", Convert.ToBase64String(bytes.GetBuffer(), 0, checked((int)bytes.Length)));
                return;
            }

            var blob = Scribe.mode == LoadSaveMode.LoadingVars ? Scribe.loader.curXmlParent?[label + "Deflate"] : null;
            if (blob != null)
            {
                using var bytes = new MemoryStream(Convert.FromBase64String(blob.InnerText));
                using var deflate = new DeflateStream(bytes, CompressionMode.Decompress);
                var document = new XmlDocument();
                document.Load(deflate);
                if (document.DocumentElement?.Name != label) throw new InvalidDataException("Invalid snapshot list: " + label);
                var parent = document.CreateElement("snapshot");
                parent.AppendChild(document.DocumentElement);
                var original = Scribe.loader.curXmlParent;
                try
                {
                    // No EnterNode for the transport wrapper: curParent and curPathRelToParent
                    // must be identical to the old XML and to the later cross-reference pass.
                    Scribe.loader.curXmlParent = parent;
                    Scribe_Collections.Look(ref list, label, LookMode.Deep);
                }
                finally { Scribe.loader.curXmlParent = original; }
                return;
            }

            // Old saves have plain XML. Later load passes need no XML at all.
            Scribe_Collections.Look(ref list, label, LookMode.Deep);
        }
    }

    // Stored chunks load with the game's components, before the world and its factions. A pawn's needs tracker
    // builds a default needs list in its constructor (MechEnergy asks for Faction.OfPlayer) that the saved list
    // replaces a moment later, so skip it until the world exists.
    [HarmonyPatch(typeof(Pawn_NeedsTracker), nameof(Pawn_NeedsTracker.AddOrRemoveNeedsAsAppropriate))]
    static class Patch_NeedsBeforeWorld
    {
        static bool Prefix() => Scribe.mode != LoadSaveMode.LoadingVars || Current.Game?.World != null;
    }
}
