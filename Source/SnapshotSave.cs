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
        static readonly AccessTools.FieldRef<ScribeSaver, bool> failed = AccessTools.FieldRefAccess<ScribeSaver, bool>("anyInternalException");
        static readonly XmlWriterSettings writerSettings = new XmlWriterSettings { OmitXmlDeclaration = true };
        static MemoryStream scratchBuffer;

        static MemoryStream Scratch()
        {
            scratchBuffer ??= new MemoryStream(65536);
            scratchBuffer.SetLength(0);
            return scratchBuffer;
        }

        static bool SameLoadEnvironment =>
            !ScribeMetaHeaderUtility.modListChanged &&
            (ScribeMetaHeaderUtility.loadedGameVersion == VersionControl.CurrentVersionStringWithRev ||
             ScribeMetaHeaderUtility.loadedGameVersion == VersionControl.CurrentVersionString);

        static byte[] Inflate(byte[] compressed)
        {
            using var input = new MemoryStream(compressed, writable: false);
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            var output = Scratch();
            deflate.CopyTo(output);
            return output.ToArray();
        }

        // Same XML as DataExposeUtility.LookByteArray. Keep vanilla's reader for both
        // forms, including the older deflated JPEGs. Avoid a managed zlib workspace
        // per field and a second pass over compressed images.
        public static void Bytes(ref byte[] data, string label, bool alreadyCompressed = false)
        {
            byte[] noCache = null;
            Bytes(ref data, label, ref noCache, alreadyCompressed, cache: false);
        }

        public static void Bytes(ref byte[] data, string label, ref byte[] cachedDeflate, bool alreadyCompressed = false, bool cache = true)
        {
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                if (cachedDeflate != null)
                {
                    WriteBase64(label + "Deflate", cachedDeflate, cachedDeflate.Length);
                    return;
                }
                if (data == null)
                {
                    DataExposeUtility.LookByteArray(ref data, label);
                    return;
                }
                if (!alreadyCompressed)
                {
                    var buffer = Scratch();
                    using (var compressor = new DeflateStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
                        compressor.Write(data, 0, data.Length);
                    if (buffer.Length < data.Length)
                    {
                        byte[] compressed = cache ? buffer.ToArray() : buffer.GetBuffer();
                        int count = checked((int)buffer.Length);
                        if (cache) cachedDeflate = compressed;
                        WriteBase64(label + "Deflate", compressed, count);
                        return;
                    }
                }
                WriteBase64(label, data, data.Length);
                return;
            }

            if (cache && Scribe.mode == LoadSaveMode.LoadingVars)
            {
                var blob = Scribe.loader.curXmlParent?[label + "Deflate"];
                if (blob != null)
                {
                    byte[] compressed = Convert.FromBase64String(blob.InnerText);
                    if (SameLoadEnvironment) cachedDeflate = compressed;
                    data = Inflate(compressed);
                    return;
                }
            }

            DataExposeUtility.LookByteArray(ref data, label);
        }

        static void WriteBase64(string label, byte[] data, int count)
        {
            var xml = writer(Scribe.saver);
            try
            {
                xml.WriteStartElement(label);
                // Multiplayer's in-memory writer (game snapshots for joins and desync reports) has no WriteBase64.
                if (Mp.Active) xml.WriteString(Convert.ToBase64String(data, 0, count));
                else xml.WriteBase64(data, 0, count);
                xml.WriteEndElement();
            }
            catch
            {
                // Match ScribeSaver.WriteElement so a failed write cannot finalize.
                failed(Scribe.saver) = true;
                throw;
            }
        }

        public static void Look<T>(ref List<T> list, string label)
        {
            byte[] noCache = null;
            Look(ref list, label, ref noCache, cache: false);
        }

        public static void Look<T>(ref List<T> list, string label, ref byte[] cachedDeflate, bool cache = true)
        {
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                if (cachedDeflate != null)
                {
                    WriteBase64(label + "Deflate", cachedDeflate, cachedDeflate.Length);
                    return;
                }
                var bytes = Scratch();
                // Stream XML straight into the deflater to avoid a second, uncompressed copy.
                using (var deflate = new DeflateStream(bytes, CompressionLevel.Fastest, leaveOpen: true))
                using (var xml = XmlWriter.Create(deflate, writerSettings))
                {
                    var original = writer(Scribe.saver);
                    try
                    {
                        writer(Scribe.saver) = xml;
                        Scribe_Collections.Look(ref list, label, LookMode.Deep);
                    }
                    finally { writer(Scribe.saver) = original; }
                }
                byte[] compressed = cache ? bytes.ToArray() : bytes.GetBuffer();
                int count = checked((int)bytes.Length);
                if (cache) cachedDeflate = compressed;
                WriteBase64(label + "Deflate", compressed, count);
                return;
            }

            var blob = Scribe.mode == LoadSaveMode.LoadingVars ? Scribe.loader.curXmlParent?[label + "Deflate"] : null;
            if (blob != null)
            {
                byte[] raw = Convert.FromBase64String(blob.InnerText);
                if (cache && SameLoadEnvironment) cachedDeflate = raw;
                using var bytes = new MemoryStream(raw, writable: false);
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
