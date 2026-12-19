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
        public int TraderId = -1;
        public List<int> DefenderIds;
        public bool Discovered, Landing;
        public IntVec3 Arrival => Settlement == null ? Chunk : Chunk + new IntVec3(0, 0, GlobalGrid.Current.IsPolar(Chunk.z - 1) ? 1 : -1);
        public void ExposeData()
        {
            Scribe_Values.Look(ref Name, "name"); Scribe_Values.Look(ref Chunk, "chunk"); Scribe_Values.Look(ref Tile, "tile");
            Scribe_Values.Look(ref TraderId, "traderId", -1);
            if (TraderId >= 0) Scribe_Collections.Look(ref DefenderIds, "defenderIds", LookMode.Value);
            Scribe_References.Look(ref Settlement, "settlement"); Scribe_Values.Look(ref Discovered, "discovered"); Scribe_Values.Look(ref Landing, "landing");
        }
    }

    public sealed class Destinations : GameComponent
    {
        public static Destinations Current => Verse.Current.Game.GetComponent<Destinations>();
        public List<Destination> Entries = new List<Destination>();
        int reconciled = -1;
        Dictionary<IntVec3, List<Destination>> byChunk;
        public Destinations(Game game) { }
        public static IntVec3 Address(PlanetTile tile)
        {
            var c = GlobalGrid.Current.CellOfTile(tile); return new IntVec3(Mathf.FloorToInt(c.x / 50), 0, Mathf.FloorToInt(c.y / 50));
        }
        static IntVec3 Canonical(IntVec3 c) => new IntVec3(GlobalGrid.Mod(c.x, GlobalGrid.Current.CircumferenceChunks), 0, c.z);
        public void Ensure()
        {
            // Settlements are destroyed or founded and landmarks removed during play: reconcile hourly, keeping discovery.
            if (reconciled < 0 || Find.TickManager.TicksGame - reconciled >= 2500)
            {
                reconciled = Find.TickManager.TicksGame;
                var settlements = Find.WorldObjects.Settlements.Where(s => s.Faction != null && s.Faction != Faction.OfPlayer && s.Tile.Layer == Find.WorldGrid.Surface).ToList();
                var landmarks = Landmarks.All.Where(p => p.Key.Layer == Find.WorldGrid.Surface).ToDictionary(p => p.Key.tileId, p => p.Value);
                var live = new HashSet<Settlement>(settlements);
                int before = Entries.Count;
                Entries.RemoveAll(d => !d.Landing && (d.Settlement != null ? !live.Contains(d.Settlement) : !landmarks.ContainsKey(d.Tile)));
                var known = new HashSet<Settlement>(Entries.Where(d => d.Settlement != null).Select(d => d.Settlement));
                var knownTiles = new HashSet<int>(Entries.Where(d => d.Settlement == null && !d.Landing).Select(d => d.Tile));
                foreach (var s in settlements.Where(s => !known.Contains(s)))
                    Add(new Destination { Name = s.Label, Tile = s.Tile.tileId, Chunk = Address(s.Tile), Settlement = s });
                foreach (var p in landmarks.Where(p => !knownTiles.Contains(p.Key)))
                    Add(new Destination { Name = p.Value.name, Tile = p.Key, Chunk = Address(new PlanetTile(p.Key, Find.WorldGrid.Surface)) });
                if (Entries.Count != before) byChunk = null;
            }
            if (byChunk == null) byChunk = Entries.GroupBy(d => Canonical(d.Chunk)).ToDictionary(g => g.Key, g => g.ToList());
        }
        void Add(Destination d) { if (!GlobalGrid.Current.IsPolar(d.Chunk.z)) Entries.Add(d); byChunk = null; }
        public void Refresh() => reconciled = -1;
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
            Scribe_Collections.Look(ref Entries, "destinations", LookMode.Deep);
            if (Scribe.mode == LoadSaveMode.PostLoadInit) { Entries ??= new List<Destination>(); byChunk = null; }
        }
        [DebugAction("Open World", "Discover all destinations", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        public static void DiscoverAll() { Current.Ensure(); foreach (var d in Current.Entries) Current.Discover(d); }
        [DebugAction("Open World", "Dump destinations", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        public static void Dump() { Current.Ensure(); foreach (var d in Current.Entries) Log.Message($"[OpenWorld] destination {d.Name} chunk={d.Chunk} discovered={d.Discovered} settlement={d.Settlement?.ID}"); }
    }
}
