using System.Collections.Generic;
using System.Linq;
using LudeonTK;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    public sealed class Destination : IExposable
    {
        public string Name;
        public IntVec3 Chunk;
        public int Tile;
        public Settlement Settlement;
        public bool Discovered, Landing;
        public IntVec3 Arrival => Settlement == null ? Chunk : Chunk + new IntVec3(0, 0, GlobalGrid.Current.IsPolar(Chunk.z - 1) ? 1 : -1);
        public void ExposeData()
        {
            Scribe_Values.Look(ref Name, "name"); Scribe_Values.Look(ref Chunk, "chunk"); Scribe_Values.Look(ref Tile, "tile");
            Scribe_References.Look(ref Settlement, "settlement"); Scribe_Values.Look(ref Discovered, "discovered"); Scribe_Values.Look(ref Landing, "landing");
        }
    }

    public sealed class Destinations : GameComponent
    {
        public static Destinations Current => Verse.Current.Game.GetComponent<Destinations>();
        public List<Destination> Entries = new List<Destination>();
        bool built;
        Dictionary<IntVec3, List<Destination>> byChunk;
        public Destinations(Game game) { }
        public static IntVec3 Address(PlanetTile tile)
        {
            var c = GlobalGrid.Current.CellOfTile(tile); return new IntVec3(Mathf.FloorToInt(c.x / 50), 0, Mathf.FloorToInt(c.y / 50));
        }
        static IntVec3 Canonical(IntVec3 c) => new IntVec3(GlobalGrid.Mod(c.x, GlobalGrid.Current.CircumferenceChunks), 0, c.z);
        public void Ensure()
        {
            if (!built)
            {
                foreach (var s in Find.WorldObjects.Settlements.Where(s => s.Faction != null && s.Faction != Faction.OfPlayer && s.Tile.Layer == Find.WorldGrid.Surface))
                    Add(new Destination { Name = s.Label, Tile = s.Tile.tileId, Chunk = Address(s.Tile), Settlement = s });
                foreach (var p in Find.World.landmarks.landmarks.Where(p => p.Key.Layer == Find.WorldGrid.Surface))
                    Add(new Destination { Name = p.Value.name, Tile = p.Key.tileId, Chunk = Address(p.Key) });
                built = true;
            }
            if (byChunk == null) byChunk = Entries.GroupBy(d => Canonical(d.Chunk)).ToDictionary(g => g.Key, g => g.ToList());
        }
        void Add(Destination d) { if (!GlobalGrid.Current.IsPolar(d.Chunk.z)) Entries.Add(d); byChunk = null; }
        public void Landing(IntVec3 chunk, int tile)
        {
            Ensure(); if (!Entries.Any(d => d.Landing)) Add(new Destination { Name = "Landing site", Tile = tile, Chunk = chunk, Discovered = true, Landing = true });
        }
        public List<Destination> At(IntVec3 chunk)
        {
            Ensure(); return byChunk.TryGetValue(Canonical(chunk), out var list) ? list : new List<Destination>();
        }
        public void Discover(Destination d)
        {
            if (d.Discovered) return; d.Discovered = true;
            Messages.Message("Discovered " + d.Name, MessageTypeDefOf.PositiveEvent, false); WorldOverlay.Invalidate();
        }
        public void DiscoverNearby()
        {
            Ensure();
            foreach (var w in Windows.All)
                foreach (var p in w.Group)
                {
                    var c = Windows.Chunk(w, p);
                    for (int z = -1; z <= 1; z++) for (int x = -1; x <= 1; x++)
                        foreach (var d in At(c + new IntVec3(x, 0, z))) if (Windows.Distance(c, d.Chunk) <= 1) Discover(d);
                }
        }
        public override void ExposeData()
        {
            Scribe_Values.Look(ref built, "built"); Scribe_Collections.Look(ref Entries, "destinations", LookMode.Deep);
            if (Scribe.mode == LoadSaveMode.PostLoadInit) { Entries ??= new List<Destination>(); byChunk = null; }
        }
        [DebugAction("Open World", "Discover all destinations", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        public static void DiscoverAll() { Current.Ensure(); foreach (var d in Current.Entries) Current.Discover(d); }
        [DebugAction("Open World", "Dump destinations", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        public static void Dump() { Current.Ensure(); foreach (var d in Current.Entries) Log.Message($"[OpenWorld] destination {d.Name} chunk={d.Chunk} discovered={d.Discovered} settlement={d.Settlement?.ID}"); }
    }
}
