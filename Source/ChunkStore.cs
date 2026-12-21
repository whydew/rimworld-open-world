using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using Verse.AI.Group;
using Unity.Collections;

namespace OpenWorld
{
    public sealed class FrozenTile : IExposable
    {
        public const int CurrentFormatVersion = 1;
        public int X, Z;
        public byte[] Jpg;
        public int FormatVersion;
        public void ExposeData()
        {
            Scribe_Values.Look(ref X, "x");
            Scribe_Values.Look(ref Z, "z");
            SnapshotSave.Bytes(ref Jpg, "jpg", alreadyCompressed: true);
            Scribe_Values.Look(ref FormatVersion, "format", 0);
        }
    }

    // Only unloaded chunks live here. Loaded things are owned and saved by the map, exactly once.
    public sealed class ChunkStore : GameComponent
    {
        public List<SiteRecord> Sites = new List<SiteRecord>();
        public HashSet<int> BuiltLandmarks = new HashSet<int>();
        public List<ChunkSnapshot> Snapshots = new List<ChunkSnapshot>();
        public List<FrozenTile> FrozenTiles = new List<FrozenTile>();
        Dictionary<(int x, int z), int> frozenLookup;
        Dictionary<(int x, int z), int> snapshotLookup;
        public int SnapshotVersion { get; private set; }
        // Open World save format. 0 means the format marker is absent.
        // A future format change bumps this and branches on the loaded value.
        public const int CurrentSaveVersion = 1;
        public int SaveVersion;
        // True when the save held this component, i.e. the game was started with Open World.
        internal bool LoadedFromSave;
        public ChunkStore(Game game) { }
        public override void StartedNewGame() => SaveVersion = CurrentSaveVersion;
        public override void LoadedGame()
        {
            if (SaveVersion > CurrentSaveVersion)
            {
                LongEventHandler.ExecuteWhenFinished(() => Find.WindowStack.Add(new Dialog_MessageBox(
                    $"This colony needs Open World save format {SaveVersion}. Update Open World before loading it.",
                    "Main menu", GenScene.GoToMainMenu, title: "Newer Open World save", cancelAction: GenScene.GoToMainMenu)));
            }
            else if (!LoadedFromSave)
            {
                // A colony started without the mod: its maps were never windows. Don't let it run or be saved.
                Log.Warning("[OpenWorld] This save was not started with Open World; returning to the main menu without saving.");
                LongEventHandler.ExecuteWhenFinished(() => Find.WindowStack.Add(new Dialog_MessageBox(
                    "This colony wasn't started with Open World, and Open World can't be added to an existing save.\n\n" +
                    "Your save file has not been changed. Start a new game to play Open World, or disable Open World to keep playing this colony.",
                    "Main menu", GenScene.GoToMainMenu, title: "Open World needs a new game", cancelAction: GenScene.GoToMainMenu)));
            }
            else if (SaveVersion == 0)
                Log.Warning("[OpenWorld] This Open World save has no format marker. Loading will continue, but this save is unsupported.");
        }
        public static ChunkStore Current => CurrentGame.GetComponent<ChunkStore>();
        static Game CurrentGame => Verse.Current.Game;
        internal int? TestCircumference;
        int CanonicalX(int x) => GlobalGrid.Mod(x, TestCircumference ?? GlobalGrid.Current.CircumferenceChunks);
        void EnsureSnapshotLookup()
        {
            if (snapshotLookup != null) return;
            snapshotLookup = new Dictionary<(int x, int z), int>(Snapshots.Count);
            for (int i = 0; i < Snapshots.Count; i++) snapshotLookup[(Snapshots[i].X, Snapshots[i].Z)] = i;
        }
        void EnsureFrozenLookup()
        {
            if (frozenLookup != null) return;
            frozenLookup = new Dictionary<(int x, int z), int>(FrozenTiles.Count);
            for (int i = 0; i < FrozenTiles.Count; i++) frozenLookup[(FrozenTiles[i].X, FrozenTiles[i].Z)] = i;
        }
        public void PutFrozen(int x, int z, byte[] jpg, int formatVersion = 0)
        {
            if (jpg == null || jpg.Length == 0) return;
            int cx = CanonicalX(x);
            EnsureFrozenLookup();
            if (frozenLookup.TryGetValue((cx, z), out int idx))
            {
                ExpeditionMetrics.Active?.ReplacingImage(FrozenTiles[idx].Jpg, jpg);
                FrozenTiles[idx].Jpg = jpg;
                FrozenTiles[idx].FormatVersion = formatVersion;
            }
            else
            {
                frozenLookup[(cx, z)] = FrozenTiles.Count;
                FrozenTiles.Add(new FrozenTile { X = cx, Z = z, Jpg = jpg, FormatVersion = formatVersion });
            }
        }
        public bool TryGetFrozenTile(int x, int z, out FrozenTile tile)
        {
            int cx = CanonicalX(x);
            EnsureFrozenLookup();
            if (frozenLookup.TryGetValue((cx, z), out int idx))
            {
                tile = FrozenTiles[idx];
                return tile.Jpg != null && tile.Jpg.Length > 0;
            }
            tile = null;
            return false;
        }
        public bool TryGetFrozen(int x, int z, out byte[] jpg)
        {
            int cx = CanonicalX(x);
            EnsureFrozenLookup();
            if (frozenLookup.TryGetValue((cx, z), out int idx)) { jpg = FrozenTiles[idx].Jpg; return jpg != null && jpg.Length > 0; }
            jpg = null;
            return false;
        }
        public bool HasSnapshot(int x, int z)
        {
            int cx = CanonicalX(x);
            EnsureSnapshotLookup();
            return snapshotLookup.ContainsKey((cx, z));
        }
        public ChunkSnapshot Peek(int x, int z)
        {
            int cx = CanonicalX(x);
            EnsureSnapshotLookup();
            return snapshotLookup.TryGetValue((cx, z), out int idx) ? Snapshots[idx] : null;
        }
        public ChunkSnapshot Take(int x, int z)
        {
            int cx = CanonicalX(x);
            EnsureSnapshotLookup();
            if (!snapshotLookup.TryGetValue((cx, z), out int idx)) return null;
            var snapshot = Snapshots[idx];
            int last = Snapshots.Count - 1;
            if (idx != last)
            {
                var moved = Snapshots[last];
                Snapshots[idx] = moved;
                snapshotLookup[(moved.X, moved.Z)] = idx;
            }
            Snapshots.RemoveAt(last);
            snapshotLookup.Remove((cx, z));
            SnapshotVersion++;
            return snapshot;
        }
        public void Put(int x, int z, ChunkSnapshot snapshot)
        {
            int cx = CanonicalX(x);
            EnsureSnapshotLookup();
            if (snapshotLookup.ContainsKey((cx, z))) throw new InvalidOperationException("Duplicate chunk snapshot");
            snapshot.X = cx; snapshot.Z = z;
            snapshotLookup[(cx, z)] = Snapshots.Count;
            Snapshots.Add(snapshot);
            SnapshotVersion++;
            WorldMapUi.Current?.RecordStored(snapshot);
        }
        public override void ExposeData()
        {
            if (Scribe.mode == LoadSaveMode.Saving) FrozenChunks.FlushPending();
            if (Scribe.mode == LoadSaveMode.LoadingVars) LoadedFromSave = true;
            if (Scribe.mode == LoadSaveMode.Saving && SaveVersion == 0 && LoadedFromSave)
                SaveVersion = CurrentSaveVersion;
            Scribe_Values.Look(ref SaveVersion, "saveVersion", 0);
            Scribe_Collections.Look(ref Snapshots, "openWorldChunks", LookMode.Deep);
            Scribe_Collections.Look(ref Sites, "chunkSites", LookMode.Deep);
            Scribe_Collections.Look(ref BuiltLandmarks, "builtLandmarks", LookMode.Value);
            Scribe_Collections.Look(ref FrozenTiles, "frozenTiles", LookMode.Deep);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                Snapshots ??= new List<ChunkSnapshot>();
                Sites ??= new List<SiteRecord>();
                BuiltLandmarks ??= new HashSet<int>();
                FrozenTiles ??= new List<FrozenTile>();
                frozenLookup = null;
                snapshotLookup = null;
                SnapshotVersion++;
            }
        }
    }

    public sealed class CellMembership : IExposable
    {
        public int Id;
        public List<int> Cells = new List<int>();
        public void ExposeData()
        {
            Scribe_Values.Look(ref Id, "id");
            Scribe_Collections.Look(ref Cells, "cells", LookMode.Value);
        }
    }

    public sealed class ChunkSnapshot : IExposable
    {
        public struct PackedPlant
        {
            public ushort DefIndex;
            public ushort CellIndex;
            public float Growth;
            public int Age;
            public int UnlitTicks;
            public int MadeLeaflessTick;
        }

        public struct PackedRock
        {
            public ushort DefIndex;
            public ushort CellIndex;
            public ushort PaintColorIndex;
            public byte Flags;
        }

        public readonly struct CellCollection : IReadOnlyList<IntVec3>
        {
            readonly ChunkSnapshot owner;
            public CellCollection(ChunkSnapshot owner) => this.owner = owner;
            public int Count => owner.CellCount;
            public IntVec3 this[int index] => owner.CellAt(index);
            public Enumerator GetEnumerator() => new Enumerator(owner);
            IEnumerator<IntVec3> IEnumerable<IntVec3>.GetEnumerator() => GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

            public struct Enumerator : IEnumerator<IntVec3>
            {
                readonly ChunkSnapshot owner;
                int index;
                public Enumerator(ChunkSnapshot owner) { this.owner = owner; index = -1; }
                public IntVec3 Current => owner.CellAt(index);
                object IEnumerator.Current => Current;
                public bool MoveNext() => ++index < owner.CellCount;
                public void Reset() => index = -1;
                public void Dispose() { }
            }
        }

        public int X, Z, UnloadTick;
        /// <summary>Ticks since the chunk was stored, on the restoring window's clock. With async time a window that is behind can restore a chunk stored by one that is ahead: that counts as none.</summary>
        public int Elapsed => System.Math.Max(0, Find.TickManager.TicksGame - UnloadTick);
        public int OriginX, OriginZ, CellCount;
        internal List<IntVec3> customCells;
        public CellCollection Cells => new CellCollection(this);
        public List<Thing> Things = new List<Thing>();
        internal List<int> PoweredCoolers;
        public PackedPlant[] PackedPlants;
        public PackedRock[] PackedRocks;
        public List<Designation> Designations = new List<Designation>();
        public List<CellMembership> Zones = new List<CellMembership>(), Areas = new List<CellMembership>(), Plans = new List<CellMembership>(), TerrainTimers = new List<CellMembership>();
        public List<string> Palette = new List<string>();
        // Eight int channels: top, under, foundation, temp, color, roof, exact snow float bits, fog.
        public byte[] Grids;
        byte[] cachedIndices, cachedGrids, cachedThings, cachedDesignations;
        int cachedStride;

        public IntVec3 CellAt(int n) => customCells != null
            ? customCells[n]
            : new IntVec3(OriginX + (n % GlobalGrid.ChunkSize), 0, OriginZ + (n / GlobalGrid.ChunkSize));

        public int IndexOfCell(IntVec3 c)
        {
            if (customCells != null) return customCells.IndexOf(c);
            int lx = c.x - OriginX, lz = c.z - OriginZ;
            return (uint)lx < GlobalGrid.ChunkSize && (uint)lz < GlobalGrid.ChunkSize && lz * GlobalGrid.ChunkSize + lx < CellCount
                ? lz * GlobalGrid.ChunkSize + lx : -1;
        }

        internal bool HasPackedPlant(int cellIdx, string defName)
        {
            if (PackedPlants == null || cellIdx < 0) return false;
            int lo = 0, hi = PackedPlants.Length - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                int c = PackedPlants[mid].CellIndex;
                if (c < cellIdx) lo = mid + 1;
                else if (c > cellIdx) hi = mid - 1;
                else
                {
                    for (int i = mid; i >= 0 && PackedPlants[i].CellIndex == cellIdx; i--)
                        if (Palette[PackedPlants[i].DefIndex - 1] == defName) return true;
                    for (int i = mid + 1; i < PackedPlants.Length && PackedPlants[i].CellIndex == cellIdx; i++)
                        if (Palette[PackedPlants[i].DefIndex - 1] == defName) return true;
                    return false;
                }
            }
            return false;
        }

        internal bool HasPackedRock(int cellIdx, string defName)
        {
            if (PackedRocks == null || cellIdx < 0) return false;
            int lo = 0, hi = PackedRocks.Length - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                int c = PackedRocks[mid].CellIndex;
                if (c < cellIdx) lo = mid + 1;
                else if (c > cellIdx) hi = mid - 1;
                else
                {
                    for (int i = mid; i >= 0 && PackedRocks[i].CellIndex == cellIdx; i--)
                        if (Palette[PackedRocks[i].DefIndex - 1] == defName) return true;
                    for (int i = mid + 1; i < PackedRocks.Length && PackedRocks[i].CellIndex == cellIdx; i++)
                        if (Palette[PackedRocks[i].DefIndex - 1] == defName) return true;
                    return false;
                }
            }
            return false;
        }

        internal bool HasPacked(Thing t) => t is Plant plant
            ? HasPackedPlant(IndexOfCell(t.Position), plant.def.defName)
            : t is Mineable rock && HasPackedRock(IndexOfCell(t.Position), rock.def.defName);
        static readonly AccessTools.FieldRef<TerrainGrid, TerrainDef[]> under = AccessTools.FieldRefAccess<TerrainGrid, TerrainDef[]>("underGrid");
        static readonly AccessTools.FieldRef<TerrainGrid, TerrainDef[]> temp = AccessTools.FieldRefAccess<TerrainGrid, TerrainDef[]>("tempGrid");
        static readonly AccessTools.FieldRef<TerrainGrid, HashSet<IntVec3>> water = AccessTools.FieldRefAccess<TerrainGrid, HashSet<IntVec3>>("waterCells");
        internal static TerrainDef[] Under(TerrainGrid tg) => under(tg);
        internal static TerrainDef[] Temp(TerrainGrid tg) => temp(tg);
        internal static HashSet<IntVec3> Water(TerrainGrid tg) => water(tg);
        static readonly AccessTools.FieldRef<ZoneManager, Zone[]> zoneGrid = AccessTools.FieldRefAccess<ZoneManager, Zone[]>("zoneGrid");

        static readonly AccessTools.FieldRef<FogGrid, NativeBitArray> fog = AccessTools.FieldRefAccess<FogGrid, NativeBitArray>("fogGrid");
        internal static NativeBitArray Fog(FogGrid fg) => fog(fg);
        static readonly Action<RegionDirtyer, IntVec3, bool> dirty = AccessTools.MethodDelegate<Action<RegionDirtyer, IntVec3, bool>>(AccessTools.Method(typeof(RegionDirtyer), "Notify_WalkabilityChanged"));
        internal static void NotifyWalkability(RegionDirtyer rd, IntVec3 c, bool walk) => dirty(rd, c, walk);

        static readonly AccessTools.FieldRef<PlanManager, Plan[]> planGrid = AccessTools.FieldRefAccess<PlanManager, Plan[]>("planGrid");
        static readonly AccessTools.FieldRef<Plan, int> planId = AccessTools.FieldRefAccess<Plan, int>("ID");
        static readonly AccessTools.FieldRef<Plan, List<IntVec3>> planCells = AccessTools.FieldRefAccess<Plan, List<IntVec3>>("cells");
        static readonly AccessTools.FieldRef<Thing, sbyte> thingMapIndex = AccessTools.FieldRefAccess<Thing, sbyte>("mapIndexOrState");
        static readonly AccessTools.FieldRef<GasGrid, uint[]> gasDensity = AccessTools.FieldRefAccess<GasGrid, uint[]>("gasDensity");
        static readonly AccessTools.FieldRef<Verse.AI.Pathing, Dictionary<PathGridDef, Verse.AI.PathingContext>> pathContexts =
            AccessTools.FieldRefAccess<Verse.AI.Pathing, Dictionary<PathGridDef, Verse.AI.PathingContext>>("contexts");
        static readonly AccessTools.FieldRef<TickManager, TickList> tickListLong = AccessTools.FieldRefAccess<TickManager, TickList>("tickListLong");
        static readonly AccessTools.FieldRef<TickManager, TickList> tickListRare = AccessTools.FieldRefAccess<TickManager, TickList>("tickListRare");
        static readonly AccessTools.FieldRef<Plant, int> plantUnlitTicks = AccessTools.FieldRefAccess<Plant, int>("unlitTicks");
        static readonly AccessTools.FieldRef<Plant, int> plantMadeLeaflessTick = AccessTools.FieldRefAccess<Plant, int>("madeLeaflessTick");
        static readonly AccessTools.FieldRef<Mineable, float> rockYieldPct = AccessTools.FieldRefAccess<Mineable, float>("yieldPct");
        static readonly AccessTools.FieldRef<Building, ColorDef> buildingPaintColor = AccessTools.FieldRefAccess<Building, ColorDef>("paintColorDef");

        const int PackedPlantBytes = 20;
        const int PackedRockBytes = 7;

        public void ExposeData()
        {
            Scribe_Values.Look(ref X, "x"); Scribe_Values.Look(ref Z, "z"); Scribe_Values.Look(ref UnloadTick, "unloadTick");
            Scribe_Collections.Look(ref PoweredCoolers, "poweredCoolers", LookMode.Value);
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                if (customCells == null && CellCount == GlobalGrid.ChunkSize * GlobalGrid.ChunkSize)
                {
                    Scribe_Values.Look(ref OriginX, "originX", 0, forceSave: true);
                    Scribe_Values.Look(ref OriginZ, "originZ", 0, forceSave: true);
                    Scribe_Values.Look(ref CellCount, "cellCount", 0, forceSave: true);
                }
                else
                {
                    int cellCount = CellCount;
                    Scribe_Values.Look(ref cellCount, "cellCount", 0, forceSave: true);
                    int stride = cachedIndices != null ? cachedStride : 750;
                    if (cachedIndices == null && customCells != null && customCells.Any(c => c.x >= stride))
                        stride = customCells.Max(c => c.x) + 1;
                    Scribe_Values.Look(ref stride, "cellStride", 750);
                    byte[] indices = cachedIndices == null
                        ? DataSerializeUtility.SerializeInt(cellCount, i => CellAt(i).z * stride + CellAt(i).x)
                        : null;
                    SnapshotSave.Bytes(ref indices, "cellIndices", ref cachedIndices);
                    cachedStride = stride;
                }
            }
            else if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                var cellParent = Scribe.loader.curXmlParent;
                bool hasOrigin = cellParent?["originX"] != null || cellParent?["originZ"] != null ||
                    (cellParent?["cellIndices"] == null && cellParent?["cellIndicesDeflate"] == null);
                if (hasOrigin)
                {
                    Scribe_Values.Look(ref OriginX, "originX");
                    Scribe_Values.Look(ref OriginZ, "originZ");
                    Scribe_Values.Look(ref CellCount, "cellCount");
                    customCells = null;
                    cachedIndices = null;
                }
                else
                {
                    int cellCount = 0, stride = 750;
                    Scribe_Values.Look(ref cellCount, "cellCount");
                    Scribe_Values.Look(ref stride, "cellStride", 750);
                    byte[] indices = null;
                    SnapshotSave.Bytes(ref indices, "cellIndices", ref cachedIndices);
                    var decoded = new List<IntVec3>(cellCount);
                    DataSerializeUtility.LoadInt(indices, cellCount, (i, index) => decoded.Add(new IntVec3(index % stride, 0, index / stride)));
                    CellCount = cellCount;
                    if (IsStandardChunkRect(decoded, out int ox, out int oz))
                    {
                        OriginX = ox; OriginZ = oz;
                        customCells = null;
                        cachedIndices = null;
                    }
                    else
                    {
                        cachedStride = stride;
                        customCells = decoded;
                    }
                }
            }
            Scribe_Collections.Look(ref Palette, "palette", LookMode.Value);
            SnapshotSave.Bytes(ref Grids, "grids", ref cachedGrids);
            bool usedThingsCache = Scribe.mode == LoadSaveMode.Saving && cachedThings != null;
            SnapshotSave.Look(ref Things, "things", ref cachedThings);
            if (usedThingsCache && Prefs.DevMode)
                for (int i = 0; i < Things.Count; i++)
                    if (Things[i] is not Plant && Things[i].def.HasThingIDNumber)
                        Scribe.saver.loadIDsErrorsChecker.RegisterDeepSaved(Things[i], "li");
            ExposePacked(ref PackedPlants, ref PackedRocks);
            SnapshotSave.Look(ref Designations, "designations", ref cachedDesignations);
            Scribe_Collections.Look(ref Zones, "zones", LookMode.Deep);
            Scribe_Collections.Look(ref Areas, "areas", LookMode.Deep);
            Scribe_Collections.Look(ref Plans, "plans", LookMode.Deep);
            Scribe_Collections.Look(ref TerrainTimers, "terrainTimers", LookMode.Deep);
        }

        internal static bool IsStandardChunkRect(List<IntVec3> cells, out int ox, out int oz)
        {
            const int N = GlobalGrid.ChunkSize;
            if (cells == null || cells.Count != N * N) { ox = oz = 0; return false; }
            ox = cells[0].x; oz = cells[0].z;
            for (int n = 0; n < cells.Count; n++)
            {
                var c = cells[n];
                if (c.x != ox + (n % N) || c.z != oz + (n / N)) return false;
            }
            return true;
        }

        internal static byte[] PackPlants(PackedPlant[] plants)
        {
            var buf = new byte[plants.Length * PackedPlantBytes];
            for (int i = 0; i < plants.Length; i++)
            {
                var span = buf.AsSpan(i * PackedPlantBytes, PackedPlantBytes);
                ref readonly var p = ref plants[i];
                BinaryPrimitives.WriteUInt16LittleEndian(span, p.DefIndex);
                BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(2), p.CellIndex);
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(4), p.Growth);
                BinaryPrimitives.WriteInt32LittleEndian(span.Slice(8), p.Age);
                BinaryPrimitives.WriteInt32LittleEndian(span.Slice(12), p.UnlitTicks);
                BinaryPrimitives.WriteInt32LittleEndian(span.Slice(16), p.MadeLeaflessTick);
            }
            return buf;
        }

        internal static PackedPlant[] UnpackPlants(byte[] pBuf)
        {
            int count = pBuf.Length / PackedPlantBytes;
            var plants = new PackedPlant[count];
            for (int i = 0; i < count; i++)
            {
                var span = pBuf.AsSpan(i * PackedPlantBytes, PackedPlantBytes);
                plants[i] = new PackedPlant
                {
                    DefIndex = BinaryPrimitives.ReadUInt16LittleEndian(span),
                    CellIndex = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(2)),
                    Growth = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(4)),
                    Age = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(8)),
                    UnlitTicks = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(12)),
                    MadeLeaflessTick = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(16))
                };
            }
            return plants;
        }

        internal static byte[] PackRocks(PackedRock[] rocks)
        {
            var buf = new byte[rocks.Length * PackedRockBytes];
            for (int i = 0; i < rocks.Length; i++)
            {
                var span = buf.AsSpan(i * PackedRockBytes, PackedRockBytes);
                ref readonly var r = ref rocks[i];
                BinaryPrimitives.WriteUInt16LittleEndian(span, r.DefIndex);
                BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(2), r.CellIndex);
                BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(4), r.PaintColorIndex);
                span[6] = r.Flags;
            }
            return buf;
        }

        internal static PackedRock[] UnpackRocks(byte[] rBuf)
        {
            int count = rBuf.Length / PackedRockBytes;
            var rocks = new PackedRock[count];
            for (int i = 0; i < count; i++)
            {
                var span = rBuf.AsSpan(i * PackedRockBytes, PackedRockBytes);
                rocks[i] = new PackedRock
                {
                    DefIndex = BinaryPrimitives.ReadUInt16LittleEndian(span),
                    CellIndex = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(2)),
                    PaintColorIndex = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(4)),
                    Flags = span[6]
                };
            }
            return rocks;
        }

        static void ExposePacked(ref PackedPlant[] plants, ref PackedRock[] rocks)
        {
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                if (plants != null && plants.Length > 0)
                {
                    var buf = PackPlants(plants);
                    SnapshotSave.Bytes(ref buf, "packedPlants");
                }
                if (rocks != null && rocks.Length > 0)
                {
                    var buf = PackRocks(rocks);
                    SnapshotSave.Bytes(ref buf, "packedRocks");
                }
            }
            else if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                var xml = Scribe.loader.curXmlParent;
                byte[] pBuf = null;
                if (xml?["packedPlantsDeflate"] != null || xml?["packedPlants"] != null)
                    SnapshotSave.Bytes(ref pBuf, "packedPlants");
                plants = pBuf != null && pBuf.Length >= PackedPlantBytes ? UnpackPlants(pBuf) : null;

                byte[] rBuf = null;
                if (xml?["packedRocksDeflate"] != null || xml?["packedRocks"] != null)
                    SnapshotSave.Bytes(ref rBuf, "packedRocks");
                rocks = rBuf != null && rBuf.Length >= PackedRockBytes ? UnpackRocks(rBuf) : null;
            }
        }

        public static bool HasUnfoggedCell(Map map, CellRect rect)
        {
            var fg = fog(map.fogGrid); var ci = map.cellIndices;
            for (int z = rect.minZ; z <= rect.maxZ; z++)
                for (int x = rect.minX; x <= rect.maxX; x++)
                    if (!fg.IsSet(ci.CellToIndex(x, z))) return true;
            return false;
        }

        // Odyssey's Flood is one map-wide controller that vanilla spawns at map.Center, whatever chunk
        // (or void) is there. It stays with its map: never captured, unloaded or moved by a handover.
        internal static bool MapScoped(Thing t) => t is Flood;

        public static ChunkSnapshot Capture(Map map, CellRect rect, bool metadata = true, bool intersecting = false)
            => CaptureInternal(map, rect.Cells, rect, metadata, intersecting);

        public static ChunkSnapshot Capture(Map map, IEnumerable<IntVec3> cells, bool metadata = true, bool intersecting = false)
            => CaptureInternal(map, cells, null, metadata, intersecting);

        static int[] scratchValues;
        static readonly List<PackedPlant> packedPlantsScratch = new List<PackedPlant>(1200);
        static readonly List<PackedRock> packedRocksScratch = new List<PackedRock>(400);

        static HashSet<Thing> CollectReferencedThings(Map map)
        {
            var refs = new HashSet<Thing>(ReferenceEqualityComparer.Instance);
            foreach (var d in map.designationManager.AllDesignations)
                if (d.target.HasThing && d.target.Thing != null) refs.Add(d.target.Thing);
            foreach (var t in map.reservationManager.AllReservedThings())
                if (t != null) refs.Add(t);
            var pawns = map.mapPawns.AllPawnsSpawned;
            for (int i = 0; i < pawns.Count; i++)
            {
                var job = pawns[i].jobs?.curJob;
                if (job == null) continue;
                if (job.targetA.HasThing && job.targetA.Thing != null) refs.Add(job.targetA.Thing);
                if (job.targetB.HasThing && job.targetB.Thing != null) refs.Add(job.targetB.Thing);
                if (job.targetC.HasThing && job.targetC.Thing != null) refs.Add(job.targetC.Thing);
                if (job.targetQueueA != null) for (int k = 0; k < job.targetQueueA.Count; k++) if (job.targetQueueA[k].HasThing && job.targetQueueA[k].Thing != null) refs.Add(job.targetQueueA[k].Thing);
                if (job.targetQueueB != null) for (int k = 0; k < job.targetQueueB.Count; k++) if (job.targetQueueB[k].HasThing && job.targetQueueB[k].Thing != null) refs.Add(job.targetQueueB[k].Thing);
            }
            var projectiles = map.listerThings.ThingsInGroup(ThingRequestGroup.Projectile);
            for (int i = 0; i < projectiles.Count; i++)
            {
                var proj = (Projectile)projectiles[i];
                if (proj.usedTarget.HasThing && proj.usedTarget.Thing != null) refs.Add(proj.usedTarget.Thing);
                if (proj.intendedTarget.HasThing && proj.intendedTarget.Thing != null) refs.Add(proj.intendedTarget.Thing);
            }
            var lords = map.lordManager.lords;
            for (int i = 0; i < lords.Count; i++)
                if (lords[i].LordJob is LordJob_FormAndSendCaravan form)
                    for (int j = 0; j < form.transferables.Count; j++)
                        for (int k = 0; k < form.transferables[j].things.Count; k++)
                            refs.Add(form.transferables[j].things[k]);
            var transporters = map.listerThings.ThingsInGroup(ThingRequestGroup.Transporter);
            for (int i = 0; i < transporters.Count; i++)
            {
                var left = transporters[i].TryGetComp<CompTransporter>()?.leftToLoad;
                if (left == null) continue;
                for (int j = 0; j < left.Count; j++)
                    for (int k = 0; k < left[j].things.Count; k++)
                        refs.Add(left[j].things[k]);
            }
            // Each player's selection is local, so in multiplayer it can't decide how a chunk is stored.
            var selected = Mp.Active ? new List<object>() : Find.Selector.SelectedObjects;
            for (int i = 0; i < selected.Count; i++)
                if (selected[i] is Thing st) refs.Add(st);
            return refs;
        }

        static bool CanPackPlant(Plant plant, HashSet<Thing> refs) =>
            !plant.sown && !plant.Blighted && (plant.AllComps == null || plant.AllComps.Count == 0) &&
            !plant.def.receivesSignals && (!plant.def.useHitPoints || plant.HitPoints == plant.MaxHitPoints) &&
            plant.Faction == null && plant.Rotation == Rot4.North && plant.stackCount == 1 &&
            plant.StyleDef == null && (plant.questTags == null || plant.questTags.Count == 0) &&
            !refs.Contains(plant);

        static bool CanPackRock(Mineable rock, HashSet<Thing> refs) =>
            rock.Stuff == null && (rock.AllComps == null || rock.AllComps.Count == 0) &&
            !rock.def.receivesSignals && rock.HitPoints == rock.MaxHitPoints && rockYieldPct(rock) == 0f &&
            rock.Faction == null && rock.Rotation == Rot4.North && rock.def.size == IntVec2.One &&
            rock.StyleDef == null && (rock.questTags == null || rock.questTags.Count == 0) &&
            !refs.Contains(rock);

        static ChunkSnapshot CaptureInternal(Map map, IEnumerable<IntVec3> cells, CellRect? rectOpt, bool metadata, bool intersecting)
        {
            var sample = ExpeditionMetrics.StartSample();
            var s = new ChunkSnapshot { UnloadTick = Find.TickManager.TicksGame };
            if (rectOpt is CellRect r)
            {
                if (r.Width == GlobalGrid.ChunkSize && r.Height == GlobalGrid.ChunkSize)
                {
                    s.OriginX = r.minX;
                    s.OriginZ = r.minZ;
                    s.CellCount = GlobalGrid.ChunkSize * GlobalGrid.ChunkSize;
                }
                else
                {
                    var list = new List<IntVec3>(r.Area);
                    for (int z = r.minZ; z <= r.maxZ; z++)
                        for (int x = r.minX; x <= r.maxX; x++) list.Add(new IntVec3(x, 0, z));
                    s.customCells = list;
                    s.CellCount = list.Count;
                }
            }
            else
            {
                var list = cells as List<IntVec3> ?? cells.ToList();
                if (IsStandardChunkRect(list, out int ox, out int oz))
                {
                    s.OriginX = ox;
                    s.OriginZ = oz;
                    s.CellCount = list.Count;
                }
                else
                {
                    s.customCells = list == cells ? new List<IntVec3>(list) : list;
                    s.CellCount = s.customCells.Count;
                }
            }

            var set = s.customCells == null ? null : new HashSet<IntVec3>(s.customCells);
            bool Contains(IntVec3 c)
            {
                if (rectOpt is CellRect rect) return rect.Contains(c);
                if (set != null) return set.Contains(c);
                int lx = c.x - s.OriginX, lz = c.z - s.OriginZ;
                return (uint)lx < GlobalGrid.ChunkSize && (uint)lz < GlobalGrid.ChunkSize;
            }

            var palette = new Dictionary<Def, int>();
            int DefIndex(Def d)
            {
                if (d == null) return 0;
                if (!palette.TryGetValue(d, out int index)) { index = s.Palette.Count + 1; palette.Add(d, index); s.Palette.Add(d.defName); }
                return index;
            }

            var refs = CollectReferencedThings(map);
            packedPlantsScratch.Clear();
            packedRocksScratch.Clear();
            var things = new HashSet<Thing>(ReferenceEqualityComparer.Instance);
            var tgThings = map.thingGrid;
            for (int n = 0; n < s.CellCount; n++)
            {
                var c = s.CellAt(n);
                var list = tgThings.ThingsListAtFast(c);
                for (int k = 0; k < list.Count; k++)
                {
                    var t = list[k];
                    if ((!intersecting && !Contains(t.Position)) || Window.PlayerPawn(t) || t is Fire || t.def.category == ThingCategory.Mote || MapScoped(t)) continue;
                    if (n <= ushort.MaxValue)
                    {
                        if (t is Plant plant && plant.Position == c && CanPackPlant(plant, refs))
                        {
                            packedPlantsScratch.Add(new PackedPlant
                            {
                                DefIndex = (ushort)DefIndex(plant.def),
                                CellIndex = (ushort)n,
                                Growth = plant.Growth,
                                Age = plant.Age,
                                UnlitTicks = plantUnlitTicks(plant),
                                MadeLeaflessTick = plantMadeLeaflessTick(plant)
                            });
                            continue;
                        }
                        if (t is Mineable rock && rock.Position == c && CanPackRock(rock, refs))
                        {
                            packedRocksScratch.Add(new PackedRock
                            {
                                DefIndex = (ushort)DefIndex(rock.def),
                                CellIndex = (ushort)n,
                                PaintColorIndex = (ushort)DefIndex(rock.PaintColorDef),
                                Flags = (byte)(rock.canChangeTerrainOnDestroyed ? 1 : 0)
                            });
                            continue;
                        }
                    }
                    things.Add(t);
                }
            }
            s.Things = new List<Thing>(things.Count);
            foreach (var t in things)
            {
                s.Things.Add(t);
                if (t is not Building_Cooler cooler) continue;
                // Removing a transmitter can switch off its consumers before those consumers despawn.
                s.PoweredCoolers ??= new List<int>();
                if (cooler.GetComp<CompPowerTrader>().PowerOn) s.PoweredCoolers.Add(cooler.thingIDNumber);
            }
            if (packedPlantsScratch.Count > 0) s.PackedPlants = packedPlantsScratch.ToArray();
            if (packedRocksScratch.Count > 0) s.PackedRocks = packedRocksScratch.ToArray();
            if (metadata && !intersecting)
                foreach (var t in s.Things)
                    if (t.OccupiedRect().Cells.Any(c => !Contains(c)))
                        Log.Warning($"[OpenWorld] Known gap: multi-cell thing {t.ThingID} crosses a chunk boundary; ownership follows Position {t.Position}.");
            int valueCount = s.CellCount * 8;
            var values = valueCount <= 20000 ? (scratchValues ??= new int[20000]) : new int[valueCount];
            var tg = map.terrainGrid; var tgUnder = under(tg); var tgTemp = temp(tg);
            var rg = map.roofGrid; var sg = map.snowGrid; var fg = fog(map.fogGrid); var ci = map.cellIndices;
            Dictionary<Zone, List<int>> zoneCellsMap = metadata && map.zoneManager.AllZones.Count > 0 ? new Dictionary<Zone, List<int>>() : null;
            Dictionary<Plan, List<int>> planCellsMap = map.planManager.AllPlans.Count > 0 ? new Dictionary<Plan, List<int>>() : null;
            var zGrid = zoneCellsMap != null ? zoneGrid(map.zoneManager) : null;
            var pGrid = planCellsMap != null ? planGrid(map.planManager) : null;

            for (int n = 0; n < s.CellCount; n++)
            {
                var c = s.CellAt(n); int i = ci.CellToIndex(c), p = n * 8;
                values[p] = DefIndex(tg.topGrid[i]); values[p + 1] = DefIndex(tgUnder[i]);
                values[p + 2] = DefIndex(tg.foundationGrid[i]); values[p + 3] = DefIndex(tgTemp[i]);
                values[p + 4] = DefIndex(tg.colorGrid[i]); values[p + 5] = DefIndex(rg.RoofAt(c));
                values[p + 6] = BitConverter.SingleToInt32Bits(sg.GetDepth(c)); values[p + 7] = fg.IsSet(i) ? 1 : 0;
                if (zGrid != null) { var z = zGrid[i]; if (z != null) { if (!zoneCellsMap.TryGetValue(z, out var zl)) zoneCellsMap[z] = zl = new List<int>(); zl.Add(n); } }
                if (pGrid != null) { var pl = pGrid[i]; if (pl != null) { if (!planCellsMap.TryGetValue(pl, out var pll)) planCellsMap[pl] = pll = new List<int>(); pll.Add(n); } }
            }
            s.Grids = DataSerializeUtility.SerializeInt(valueCount, i => values[i]);
            if (metadata)
            {
                foreach (var d in map.designationManager.AllDesignations) if (Contains(d.target.Cell)) s.Designations.Add(d);
                if (zoneCellsMap != null)
                    foreach (var zone in map.zoneManager.AllZones)
                        if (zoneCellsMap.TryGetValue(zone, out var zCells) && zCells.Count > 0)
                            s.Zones.Add(new CellMembership { Id = zone.ID, Cells = zCells });
                foreach (var area in map.areaManager.AllAreas)
                {
                    var m = new CellMembership { Id = area.ID };
                    for (int i = 0; i < s.CellCount; i++) if (area[s.CellAt(i)]) m.Cells.Add(i);
                    if (m.Cells.Count > 0) s.Areas.Add(m);
                }
            }
            if (planCellsMap != null)
                foreach (var plan in map.planManager.AllPlans)
                    if (planCellsMap.TryGetValue(plan, out var pCells) && pCells.Count > 0)
                        s.Plans.Add(new CellMembership { Id = planId(plan), Cells = pCells });
            // Timed temp terrain must not later remove terrain from a different chunk in this slot.
            var pendingQueue = terrainQueue.GetValue(map.tempTerrain);
            if (pendingQueue != null && (int)pendingQueue.GetType().GetProperty("Count").GetValue(pendingQueue) > 0)
                foreach (var entry in PendingTerrain(map))
                {
                    int index = s.IndexOfCell(entry.cell);
                    if (index >= 0) s.TerrainTimers.Add(new CellMembership { Id = Math.Max(0, entry.tick - s.UnloadTick), Cells = new List<int> { index } });
                }
            if (ModsConfig.OdysseyActive)
                foreach (var thing in map.thingGrid.ThingsListAtFast(map.Center))
                    if (thing is TorrentialRainFlood rain && rainCells(rain).Count > 0)
                    {
                        var wet = rainCells(rain);
                        int first = wet.Values.Min();
                        foreach (var pair in wet)
                        {
                            int index = s.IndexOfCell(pair.Key);
                            if (index >= 0 && map.terrainGrid.TempTerrainAt(pair.Key) != null &&
                                !s.TerrainTimers.Any(timer => timer.Cells[0] == index))
                                s.TerrainTimers.Add(new CellMembership { Id = 2000 + pair.Value - first, Cells = new List<int> { index } });
                        }
                    }
            sample?.End("snapshotCapture");
            return s;
        }

        /// <summary>Cumulative Unload phase times (ms): metadata, jobs+reservations, despawn, clear cells. For perf lines.</summary>
        public static readonly double[] UnloadPhaseMs = new double[4];

        public void Unload(Map map, bool metadata = true) => UnloadMany(map, new[] { this }, metadata);

        /// <summary>Unloads several snapshots with one batched removal: each BatchRemoval pass scans whole-map lists.</summary>
        public static void UnloadMany(Map map, IList<ChunkSnapshot> snapshots, bool metadata = true)
        {
            foreach (var _ in UnloadManySteps(map, snapshots, metadata)) { }
        }

        public static IEnumerable<bool> UnloadManySteps(Map map, IList<ChunkSnapshot> snapshots, bool metadata = true, bool clearToVoid = false, bool closingMap = false)
        {
            if (snapshots.Count == 0) yield break;
            var phase = System.Diagnostics.Stopwatch.StartNew();
            if (!closingMap)
            {
                if (metadata) foreach (var s in snapshots) s.UnloadMetadata(map);
                foreach (var s in snapshots) s.UnloadPlans(map);
            }
            UnloadPhaseMs[0] += phase.Elapsed.TotalMilliseconds; phase.Restart();
            var set = new HashSet<Thing>(ReferenceEqualityComparer.Instance);
            foreach (var s in snapshots) foreach (var t in s.Things) set.Add(t);
            // Stop active jobs before releasing reservations; no pawn may keep a job on frozen things/cells.
            // Size the temporary sets once for the strip, including packed things still on the map.
            var cells = new HashSet<IntVec3>(snapshots.Sum(s => s.CellCount));
            foreach (var s in snapshots) foreach (var c in s.Cells) cells.Add(c);
            var pawns = map.mapPawns.AllPawnsSpawned;
            for (int i = pawns.Count - 1; i >= 0; i--)
            {
                var pawn = pawns[i];
                var job = pawn.CurJob;
                if (job != null && (Target(job.targetA) || Target(job.targetB) || Target(job.targetC) ||
                    (job.targetQueueA?.Any(Target) ?? false) || (job.targetQueueB?.Any(Target) ?? false))) pawn.jobs.StopAll();
            }
            bool Target(LocalTargetInfo target) => target.HasThing ? set.Contains(target.Thing) : target.IsValid && cells.Contains(target.Cell);
            if (!closingMap)
            {
                var resList = map.reservationManager.ReservationsReadOnly;
                List<(LocalTargetInfo target, Pawn claimant, Verse.AI.Job job)> toRelease = null;
                for (int i = 0; i < resList.Count; i++)
                {
                    var r = resList[i];
                    if (Target(r.Target)) (toRelease ??= new List<(LocalTargetInfo, Pawn, Verse.AI.Job)>()).Add((r.Target, r.Claimant, r.Job));
                }
                if (toRelease != null)
                    for (int i = 0; i < toRelease.Count; i++)
                        map.reservationManager.Release(toRelease[i].target, toRelease[i].claimant, toRelease[i].job);
                RemovePendingTerrain(map, cells);
                RemoveFloodSources(map, cells);
                map.roofCollapseBuffer.CellsMarkedToCollapse.RemoveAll(cells.Contains);
            }
            UnloadPhaseMs[1] += phase.Elapsed.TotalMilliseconds; phase.Restart();
            var all = new HashSet<Thing>(set.Count + snapshots.Sum(s => (s.PackedPlants?.Length ?? 0)
                + (s.PackedRocks?.Length ?? 0)), ReferenceEqualityComparer.Instance);
            all.UnionWith(set);
            var tg = map.thingGrid;
            foreach (var c in cells) foreach (var t in tg.ThingsListAtFast(c))
                if (cells.Contains(t.Position) && !Window.PlayerPawn(t) && !MapScoped(t)) all.Add(t);
            // Stopping a job above can drop a carried thing into these cells; it belongs to that cell's snapshot.
            var owner = new Dictionary<IntVec3, ChunkSnapshot>(cells.Count);
            foreach (var s in snapshots) foreach (var c in s.Cells) owner[c] = s;
            foreach (var t in all)
                if (!set.Contains(t) && !owner[t.Position].HasPacked(t) && !(t is Fire) && t.def.category != ThingCategory.Mote) owner[t.Position].Things.Add(t);

            static bool IsPurePlant(Thing t) => t is Plant plant && !plant.Blighted && (plant.AllComps == null || plant.AllComps.Count == 0) && !t.def.receivesSignals;
            static bool IsPureFastClosing(Thing t) => IsPurePlant(t) || BulkRock.IsPureRock(t);

            if (closingMap)
            {
                var purePlants = new List<Thing>(all.Count);
                var otherThings = new List<Thing>();
                foreach (var t in all)
                {
                    if (IsPureFastClosing(t)) purePlants.Add(t);
                    else otherThings.Add(t);
                }
                if (otherThings.Count > 0)
                    foreach (var _ in DespawnSlowSteps(map, otherThings, otherThings)) yield return true;
                DespawnDroppedInCells(map, tg, cells, all, owner);
                yield return true;
                if (Find.Selector.SelectedObjects.Count > 0)
                    foreach (var p in purePlants) if (Find.Selector.IsSelected(p)) Find.Selector.Deselect(p);
                Find.TickManager.RemoveAllFromMap(map);
                if (Mp.Active) foreach (var type in new[] { TickerType.Normal, TickerType.Rare, TickerType.Long }) Mp.MapTickList(map, type, null)?.RemoveWhere(_ => true);
                map.spawnedThings.Clear();
                map.listerThings.Clear();
                int ticks = Find.TickManager.TicksGame;
                var plantTimer = System.Diagnostics.Stopwatch.StartNew();
                for (int i = 0; i < purePlants.Count; i++)
                {
                    var p = purePlants[i];
                    thingMapIndex(p) = -1;
                    p.holdingOwner = null;
                    p.spawnedTick = -1;
                    p.despawnedTick = ticks;
                    if (LoadBudget.Over(plantTimer, 6) && i + 1 < purePlants.Count) { yield return true; plantTimer.Restart(); }
                }
                UnloadPhaseMs[2] += phase.Elapsed.TotalMilliseconds;
                yield break;
            }

            if (clearToVoid && all.Count > 256)
            {
                var purePlants = new List<Thing>(all.Count);
                var pureRocks = new List<Thing>();
                var otherThings = new List<Thing>();
                foreach (var t in all)
                {
                    if (IsPurePlant(t)) purePlants.Add(t);
                    else if (BulkRock.IsPureRock(t)) pureRocks.Add(t);
                    else otherThings.Add(t);
                }
                foreach (var _ in DespawnSlowSteps(map, otherThings, all)) yield return true;

                if (purePlants.Count > 0)
                {
                    var plantTimer = System.Diagnostics.Stopwatch.StartNew();
                    if (Find.Selector.SelectedObjects.Count > 0)
                        foreach (var p in purePlants) if (Find.Selector.IsSelected(p)) Find.Selector.Deselect(p);
                    var pureSet = new HashSet<Thing>(purePlants, ReferenceEqualityComparer.Instance);
                    bool hasRare = false;
                    foreach (var p in purePlants) if (p.def.tickerType == TickerType.Rare) { hasRare = true; break; }
                    Mp.MapTickList(map, TickerType.Long, tickListLong(Find.TickManager)).RemoveWhere(pureSet.Contains);
                    if (hasRare) Mp.MapTickList(map, TickerType.Rare, tickListRare(Find.TickManager)).RemoveWhere(pureSet.Contains);
                    if (LoadBudget.Over(plantTimer, 6)) { BatchRemoval.AddDespawnMs(plantTimer.Elapsed.TotalMilliseconds); yield return true; plantTimer.Restart(); }
                    int ticks = Find.TickManager.TicksGame;
                    for (int i = 0; i < purePlants.Count; i++)
                    {
                        var p = purePlants[i];
                        map.overlayDrawer.DisposeHandle(p);
                        int mx = p.Position.x % 50, mz = p.Position.z % 50;
                        if (mx == 0 || mx == 49 || mz == 0 || mz == 49) RegionListersUpdater.DeregisterInRegions(p, map);
                        tg.Deregister(p);
                        if (p.def.Fillage != FillCategory.None) map.coverGrid.DeRegister(p);
                        thingMapIndex(p) = -1;
                        p.holdingOwner = null;
                        p.spawnedTick = -1;
                        p.despawnedTick = ticks;
                        if (LoadBudget.Over(plantTimer, 6) && i + 1 < purePlants.Count) { BatchRemoval.AddDespawnMs(plantTimer.Elapsed.TotalMilliseconds); yield return true; plantTimer.Restart(); }
                    }
                    BatchRemoval.AddDespawnMs(plantTimer.Elapsed.TotalMilliseconds);
                }
                if (pureRocks.Count > 0)
                    foreach (var _ in BulkRock.DespawnBatchSteps(map, pureRocks, snapshots)) yield return true;
            }
            else
            {
                var ordered = all.ToList();
                foreach (var _ in DespawnSlowSteps(map, ordered, ordered)) yield return true;
            }
            DespawnDroppedInCells(map, tg, cells, seen: null, owner);
            UnloadPhaseMs[2] += phase.Elapsed.TotalMilliseconds; phase.Restart();
            if (clearToVoid)
                foreach (var _ in ClearCellsToVoidSteps(map, snapshots)) yield return true;
            else
                foreach (var c in cells) ClearCell(map, c);
            UnloadPhaseMs[3] += phase.Elapsed.TotalMilliseconds;
        }

        static IEnumerable<bool> DespawnSlowSteps(Map map, List<Thing> things, IEnumerable<Thing> batchTargets)
        {
            if (things.Count > 1)
                things.Sort((a, b) => (a is Building ? (a.def.building?.isAttachment == true ? 1 : 2) : 0).CompareTo(b is Building ? (b.def.building?.isAttachment == true ? 1 : 2) : 0));
            var timer = System.Diagnostics.Stopwatch.StartNew();
            SnapshotScope.Enter();
            try
            {
                BatchRemoval.Begin(map, batchTargets);
                if (LoadBudget.Over(timer, 6))
                {
                    BatchRemoval.AddDespawnMs(timer.Elapsed.TotalMilliseconds);
                    SnapshotScope.Exit(); yield return true; SnapshotScope.Enter();
                    timer.Restart();
                }
                try
                {
                    for (int i = 0; i < things.Count; i++)
                    {
                        var t = things[i];
                        if (!t.Spawned) continue;
                        map.reservationManager.ReleaseAllForTarget(t);
                        if (t is IAttackTarget attack) map.attackTargetReservationManager.ReleaseAllForTarget(attack);
                        if (t is Pawn p && Find.WorldPawns.Contains(p)) throw new InvalidOperationException("Snapshot pawn is also a world pawn: " + p);
                        SnapshotTransfer.Remove(t);
                        if (LoadBudget.Over(timer, 6))
                        {
                            BatchRemoval.AddDespawnMs(timer.Elapsed.TotalMilliseconds);
                            SnapshotScope.Exit(); yield return true; SnapshotScope.Enter();
                            timer.Restart();
                        }
                    }
                    BatchRemoval.AddDespawnMs(timer.Elapsed.TotalMilliseconds);
                }
                finally { BatchRemoval.End(); }
            }
            finally { SnapshotScope.Exit(); }
            // Process delayed deregistration before the same comps can join a different map.
            if (things.Any(t => t is Building b && b.GetComp<CompPower>() != null))
                map.powerNetManager.UpdatePowerNetsAndConnections_First();
        }

        static void DespawnDroppedInCells(Map map, ThingGrid tg, HashSet<IntVec3> cells, HashSet<Thing> seen, Dictionary<IntVec3, ChunkSnapshot> owner)
        {
            // A despawning pawn's job ends and can drop what it carried into these cells after capture.
            var dropped = new HashSet<Thing>(ReferenceEqualityComparer.Instance);
            foreach (var c in cells) foreach (var t in tg.ThingsListAtFast(c))
                if (cells.Contains(t.Position) && !Window.PlayerPawn(t) && (seen == null || !seen.Contains(t)) && !(t is Fire) && t.def.category != ThingCategory.Mote && !MapScoped(t) && dropped.Add(t))
                    owner[t.Position].Things.Add(t);
            if (dropped.Count > 0)
                using (new SnapshotScope())
                    BatchRemoval.Run(map, dropped, () => { foreach (var t in dropped) if (t.Spawned) { map.reservationManager.ReleaseAllForTarget(t); t.DeSpawn(DestroyMode.Vanish); } });
        }

        public static IEnumerable<bool> ClearCellsToVoidSteps(Map map, IList<ChunkSnapshot> snapshots)
            => ClearVoidStepsImpl(map, snapshots, null);

        public static IEnumerable<bool> ClearRectsToVoidSteps(Map map, IEnumerable<CellRect> rects)
            => ClearVoidStepsImpl(map, null, rects);

        static IEnumerable<bool> ClearVoidStepsImpl(Map map, IList<ChunkSnapshot> snapshots, IEnumerable<CellRect> rects)
        {
            var voidDef = DefDatabase<TerrainDef>.GetNamed("OpenWorld_Void");
            var tg = map.terrainGrid; var tgUnder = under(tg); var tgTemp = temp(tg); var tgWater = water(tg);
            var fg = fog(map.fogGrid); var ci = map.cellIndices;
            var rg = map.roofGrid; var sg = map.snowGrid; var gg = map.gasGrid;
            var gasArr = gg.CalculateGasEffects ? gasDensity(gg) : null;
            var pGrids = pathContexts(map.pathing).Values.Select(c => c.pathGrid)
                .Where(pg => !pg.def.flying || !voidDef.forcePassableByFlyingPawns).Select(pg => pg.Grid_Unsafe).ToArray();
            var flyGrids = pathContexts(map.pathing).Values.Select(c => c.pathGrid)
                .Where(pg => pg.def.flying && voidDef.forcePassableByFlyingPawns).ToArray();
            var md = map.pathFinder.MapData;
            var timer = System.Diagnostics.Stopwatch.StartNew();
            if (snapshots != null)
            {
                foreach (var s in snapshots)
                {
                    if (s.Cells.Count == 0) continue;
                    for (int n = 0; n < s.Cells.Count; n++)
                    {
                        var c = s.Cells[n];
                        ClearCellToVoidFast(map, c, ci.CellToIndex(c), voidDef, tg, tgUnder, tgTemp, tgWater, fg, rg, sg, gg, gasArr, pGrids, flyGrids);
                    }
                    var rect = s.BoundsRect();
                    md.Notify_CellDelta(rect);
                    DirtyVoidSections(map, rect);
                    if (LoadBudget.Over(timer, 6)) { yield return true; timer.Restart(); }
                }
            }
            if (rects != null)
            {
                foreach (var rect in rects)
                {
                    for (int z = rect.minZ; z <= rect.maxZ; z++)
                        for (int x = rect.minX; x <= rect.maxX; x++)
                            ClearCellToVoidFast(map, new IntVec3(x, 0, z), ci.CellToIndex(x, z), voidDef, tg, tgUnder, tgTemp, tgWater, fg, rg, sg, gg, gasArr, pGrids, flyGrids);
                    md.Notify_CellDelta(rect);
                    DirtyVoidSections(map, rect);
                    if (LoadBudget.Over(timer, 6)) { yield return true; timer.Restart(); }
                }
            }
            tg.Drawer.SetDirty(); map.fertilityGrid.Drawer.SetDirty(); rg.Drawer.SetDirty(); map.mapTemperature.Drawer.SetDirty();
        }

        internal CellRect BoundsRect()
        {
            if (customCells == null) return new CellRect(OriginX, OriginZ, GlobalGrid.ChunkSize, GlobalGrid.ChunkSize);
            int minX = int.MaxValue, minZ = int.MaxValue, maxX = int.MinValue, maxZ = int.MinValue;
            for (int n = 0; n < customCells.Count; n++)
            {
                var c = customCells[n];
                if (c.x < minX) minX = c.x; if (c.x > maxX) maxX = c.x;
                if (c.z < minZ) minZ = c.z; if (c.z > maxZ) maxZ = c.z;
            }
            return new CellRect(minX, minZ, maxX - minX + 1, maxZ - minZ + 1);
        }

        internal static List<(int x, int z, bool edge)> DirtySectionPoints(CellRect rect, int mapSizeX, int mapSizeZ, int sectionSize)
        {
            var points = new List<(int x, int z, bool edge)>();
            int maxX = Math.Min(rect.maxX, mapSizeX - 1), maxZ = Math.Min(rect.maxZ, mapSizeZ - 1);
            // A slot can start partway through a section. Include the far edge on every
            // row and column, and let MapMeshDirty handle neighbours across the wrap.
            static int Next(int cell, int last, int step) => cell == last ? last + 1 : Math.Min(cell + step, last);
            for (int z = rect.minZ; z <= maxZ; z = Next(z, maxZ, sectionSize))
                for (int x = rect.minX; x <= maxX; x = Next(x, maxX, sectionSize))
                    points.Add((x, z, x == rect.minX || x == maxX || z == rect.minZ || z == maxZ));
            return points;
        }

        internal static void DirtySections(Map map, CellRect rect, ulong? customFlags = null)
        {
            ulong flags = customFlags ?? ((ulong)MapMeshFlagDefOf.Terrain | (ulong)MapMeshFlagDefOf.FogOfWar | (ulong)MapMeshFlagDefOf.Things);
            foreach (var (x, z, edge) in DirtySectionPoints(rect, map.Size.x, map.Size.z, Section.Size))
                map.mapDrawer.MapMeshDirty(new IntVec3(x, 0, z), flags, regenAdjacentCells: edge, regenAdjacentSections: false);
        }

        static void DirtyVoidSections(Map map, CellRect rect)
        {
            FrozenChunks.SuppressVersionBump = true;
            try { DirtySections(map, rect); }
            finally { FrozenChunks.SuppressVersionBump = false; }
        }

        static void ClearCellToVoidFast(Map map, IntVec3 c, int i, TerrainDef voidDef, TerrainGrid tg, TerrainDef[] tgUnder, TerrainDef[] tgTemp, HashSet<IntVec3> tgWater, NativeBitArray fg, RoofGrid rg, SnowGrid sg, GasGrid gg, uint[] gasArr, NativeArray<int>[] pGrids, Verse.AI.PathGrid[] flyGrids)
        {
            var oldTop = tg.topGrid[i];
            if (oldTop == voidDef && tgUnder[i] == null && tgTemp[i] == null && tg.foundationGrid[i] == null && tg.colorGrid[i] == null && fg.IsSet(i))
                return;
            map.TemperatureVacuumCache.ResetCachedCellInfo(c);
            if (oldTop?.glowRadius > 0f) map.glowGrid.DeregisterTerrain(c);
            if (oldTop?.waterBodyType != voidDef.waterBodyType) map.waterBodyTracker?.Notify_TerrainChanged(c, oldTop, voidDef);
            tgUnder[i] = null; tgTemp[i] = null; tg.foundationGrid[i] = null; tg.colorGrid[i] = null;
            if (oldTop?.IsWater == true) tgWater.Remove(c);
            tg.topGrid[i] = voidDef;
            if (rg.RoofAt(c) != null) rg.SetRoof(c, null);
            if (sg.GetDepth(c) != 0f) sg.SetDepth(c, 0f);
            if (gasArr != null && gasArr[i] != 0u) gg.SetDirect(c, 0u);
            if (!fg.IsSet(i))
            {
                fg.Set(i, true);
                map.events.Notify_CellFogChanged(c, true);
            }
            for (int k = 0; k < pGrids.Length; k++) pGrids[k][i] = Verse.AI.PathGrid.ImpassableCost;
            for (int k = 0; k < flyGrids.Length; k++) { bool n = false; flyGrids[k].RecalculatePerceivedPathCostAt(c, ref n); }
            if (oldTop == null || oldTop.passability != Traversability.Impassable)
                dirty(map.regionDirtyer, c, false);
        }

        void UnloadMetadata(Map map)
        {
            foreach (var d in Designations) map.designationManager.RemoveDesignation(d);
            // Keep even empty zones registered: vanilla saves their identity and settings exactly once.
            foreach (var m in Zones)
            {
                var zone = map.zoneManager.AllZones.First(z => z.ID == m.Id);
                foreach (int n in m.Cells)
                {
                    var c = Cells[n]; zone.cells.Remove(c); zoneGrid(map.zoneManager)[map.cellIndices.CellToIndex(c)] = null;
                    if (zone is Zone_Stockpile stockpile) stockpile.slotGroup.Notify_LostCell(c);
                    map.mapDrawer.MapMeshDirty(c, MapMeshFlagDefOf.Zone);
                }
            }
            foreach (var m in Areas)
            {
                var area = map.areaManager.AllAreas.First(a => a.ID == m.Id);
                foreach (int n in m.Cells) area[Cells[n]] = false;
            }
        }

        void UnloadPlans(Map map)
        {
            foreach (var m in Plans)
            {
                var plan = map.planManager.AllPlans.First(p => planId(p) == m.Id);
                foreach (int n in m.Cells)
                {
                    var c = Cells[n]; planCells(plan).Remove(c); planGrid(map.planManager)[map.cellIndices.CellToIndex(c)] = null;
                    map.mapDrawer.MapMeshDirty(c, MapMeshFlagDefOf.Plan);
                }
            }
        }

        public static void ClearCell(Map map, IntVec3 c)
        {
            map.TemperatureVacuumCache.ResetCachedCellInfo(c);
            int i = map.cellIndices.CellToIndex(c); var tg = map.terrainGrid;
            under(tg)[i] = null; temp(tg)[i] = null; tg.foundationGrid[i] = null; tg.colorGrid[i] = null;
            tg.SetTerrain(c, TerrainDefOf.Soil);
            map.roofGrid.SetRoof(c, null); map.snowGrid.SetDepth(c, 0f); map.gasGrid.SetDirect(c, 0u);
        }

        public void Rebase(CellRect rect)
        {
            int oldX = customCells == null ? OriginX : customCells.Min(c => c.x);
            int oldZ = customCells == null ? OriginZ : customCells.Min(c => c.z);
            var delta = new IntVec3(rect.minX - oldX, 0, rect.minZ - oldZ);
            if (delta == IntVec3.Zero) return;
            cachedIndices = cachedThings = cachedDesignations = null;
            OriginX += delta.x; OriginZ += delta.z;
            foreach (var t in Things) t.Position += delta;
            foreach (var d in Designations) if (!d.target.HasThing) d.target = new LocalTargetInfo(d.target.Cell + delta);
            if (customCells != null) for (int n = 0; n < customCells.Count; n++) customCells[n] += delta;
        }

        public void Restore(Map map, bool metadata = true)
        {
            foreach (var step in RestoreSteps(map, metadata)) { }
        }

        // Caller must suspend the map until the last batch, catch-up and edge sealing finish.
        // Never retain SnapshotScope across a yield: its patches are process-wide.
        public IEnumerable<string> RestoreSteps(Map map, bool metadata = true)
        {
            var sample = ExpeditionMetrics.StartSample();
            using (new SnapshotScope()) { RemapMembership(map); RemapBills(map); }
            var values = new int[CellCount * 8];
            DataSerializeUtility.LoadInt(Grids, values.Length, (i, v) => values[i] = v);
            sample?.End("snapshotDecode");
            var terrains = new TerrainDef[Palette.Count + 1];
            var colors = new ColorDef[Palette.Count + 1];
            var roofs = new RoofDef[Palette.Count + 1];
            var thingDefs = new ThingDef[Palette.Count + 1];
            for (int k = 0; k < Palette.Count; k++)
            {
                string name = Palette[k];
                terrains[k + 1] = DefDatabase<TerrainDef>.GetNamedSilentFail(name);
                colors[k + 1] = DefDatabase<ColorDef>.GetNamedSilentFail(name);
                roofs[k + 1] = DefDatabase<RoofDef>.GetNamedSilentFail(name);
                thingDefs[k + 1] = DefDatabase<ThingDef>.GetNamedSilentFail(name);
            }
            foreach (var step in RestoreGrids(map, values, terrains, colors, roofs)) yield return "grids";
            if (PackedRocks != null && PackedRocks.Length > 0)
            {
                foreach (var step in BulkRock.RestoreRocksSteps(map, this, thingDefs, colors)) yield return step;
            }
            var nonItems = new List<Thing>();
            var items = new List<Thing>();
            for (int i = 0; i < Things.Count; i++)
            {
                var t = Things[i];
                if (t.def.category == ThingCategory.Item) items.Add(t);
                else nonItems.Add(t);
            }
            nonItems.Sort((a, b) => (a is Building ? 0 : 1).CompareTo(b is Building ? 0 : 1));
            foreach (var step in SpawnThingsSliced(map, nonItems)) yield return step;
            SnapshotTransfer.Current.Restore(map);
            if (PackedPlants != null && PackedPlants.Length > 0)
            {
                int plantNext = 0;
                while (plantNext < PackedPlants.Length)
                {
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    using (new SnapshotScope())
                    do
                    {
                        ref readonly var pp = ref PackedPlants[plantNext++];
                        var def = thingDefs[pp.DefIndex];
                        if (def == null) continue;
                        var pos = CellAt(pp.CellIndex);
                        Rand.PushState(0);
                        Plant plant;
                        try
                        {
                            plant = (Plant)ThingMaker.MakeThing(def);
                            plant.Growth = pp.Growth;
                            plant.Age = pp.Age;
                            plantUnlitTicks(plant) = pp.UnlitTicks;
                            plantMadeLeaflessTick(plant) = pp.MadeLeaflessTick;
                            GenSpawn.Spawn(plant, pos, map, Rot4.North, WipeMode.Vanish, respawningAfterLoad: true);
                        }
                        finally { Rand.PopState(); }
                    }
                    while (plantNext < PackedPlants.Length && !LoadBudget.Over(timer, 6));
                    yield return "things";
                }
            }
            foreach (var step in SpawnThingsSliced(map, items)) yield return step;
            // SpawnSetup clears snow beneath edifices; restore exact non-zero snow cells afterwards.
            using (new SnapshotScope())
            {
                var sg = map.snowGrid;
                for (int n = 0; n < CellCount; n++)
                {
                    float depth = BitConverter.Int32BitsToSingle(values[n * 8 + 6]);
                    var c = CellAt(n);
                    if (depth != 0f && sg.GetDepth(c) != depth) sg.SetDepth(c, depth);
                }
                RestoreMetadata(map, metadata);
            }
            yield return "metadata";
        }

        internal static IntVec3 ClampThingInward(CellRect rect, IntVec3 position, int mapSizeX, int mapSizeZ)
        {
            int dx = rect.minX < 0 ? -rect.minX : rect.maxX >= mapSizeX ? mapSizeX - 1 - rect.maxX : 0;
            int dz = rect.minZ < 0 ? -rect.minZ : rect.maxZ >= mapSizeZ ? mapSizeZ - 1 - rect.maxZ : 0;
            return position + new IntVec3(dx, 0, dz);
        }

        static IEnumerable<string> SpawnThingsSliced(Map map, List<Thing> things)
        {
            int next = 0;
            while (next < things.Count)
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                using (new SnapshotScope())
                do
                {
                    var t = things[next++];
                    var rotation = t.Rotation;
                    // Ownership follows Position, so a multi-cell thing can reach past its chunk. In a fixed window that
                    // neighbour may be outside the map; in a torus it may sit across the map edge. Neither can hold it.
                    var position = ClampThingInward(t.OccupiedRect(), t.Position, map.Size.x, map.Size.z);
                    if (position != t.Position)
                        Log.Message($"[OpenWorld] Shifted {t.ThingID} inward from {t.Position} to {position} to fit window {map.uniqueID}.");
                    bool randomRotation = t.def.randomizeRotationOnSpawn;
                    try
                    {
                        t.def.randomizeRotationOnSpawn = false;
                        if (t is SignalAction_Incident incident && incident.incidentParms != null && incident.incidentParms.target == null)
                            incident.incidentParms.target = map;
                        GenSpawn.Spawn(t, position, map, rotation, WipeMode.Vanish, respawningAfterLoad: true);
                        // DeSpawn discards the pather; load-style SpawnSetup deliberately does not reset it.
                        // This is a live transfer, so there is no saved path state for PostMapInit to resume.
                        if (t is Pawn pawn) pawn.pather.ResetToCurrentPosition();
                    }
                    finally { t.def.randomizeRotationOnSpawn = randomRotation; }
                }
                while (next < things.Count && !LoadBudget.Over(timer, 6));
                yield return "things";
            }
        }

        void RestoreMetadata(Map map, bool metadata)
        {
            if (metadata)
            {
                foreach (var d in Designations) map.designationManager.AddDesignation(d);
                foreach (var m in Zones)
                {
                    var zone = map.zoneManager.AllZones.FirstOrDefault(z => z.ID == m.Id);
                    if (zone == null) { Log.Warning("[OpenWorld] Deleted zone cannot be restored: " + m.Id); continue; }
                    foreach (int n in m.Cells)
                    {
                        var c = Cells[n]; if (!zone.cells.Contains(c)) zone.cells.Add(c);
                        zoneGrid(map.zoneManager)[map.cellIndices.CellToIndex(c)] = zone;
                        if (zone is Zone_Stockpile stockpile) stockpile.slotGroup.Notify_AddedCell(c);
                        map.mapDrawer.MapMeshDirty(c, MapMeshFlagDefOf.Zone);
                    }
                }
                foreach (var m in Areas)
                {
                    var area = map.areaManager.AllAreas.FirstOrDefault(a => a.ID == m.Id);
                    if (area != null) foreach (int n in m.Cells) area[Cells[n]] = true;
                }
            }
            foreach (var m in Plans)
            {
                var plan = map.planManager.AllPlans.FirstOrDefault(p => planId(p) == m.Id);
                if (plan == null) continue;
                foreach (int n in m.Cells)
                {
                    var c = Cells[n]; if (!planCells(plan).Contains(c)) planCells(plan).Add(c);
                    planGrid(map.planManager)[map.cellIndices.CellToIndex(c)] = plan;
                    map.mapDrawer.MapMeshDirty(c, MapMeshFlagDefOf.Plan);
                }
            }
            foreach (var m in TerrainTimers) map.tempTerrain.QueueRemoveTerrain(Cells[m.Cells[0]], Find.TickManager.TicksGame + m.Id);
        }

        public void RemapMembership(Map map)
        {
            foreach (var m in Zones)
            {
                if (map.zoneManager.AllZones.Any(z => z.ID == m.Id)) continue;
                var source = Find.Maps.SelectMany(m => m.zoneManager.AllZones).FirstOrDefault(z => z.ID == m.Id);
                if (source != null && Twin(source, map) is Zone twin) m.Id = twin.ID;
            }
            foreach (var m in Areas)
            {
                if (map.areaManager.AllAreas.Any(a => a.ID == m.Id)) continue;
                var source = Find.Maps.SelectMany(m => m.areaManager.AllAreas).FirstOrDefault(a => a.ID == m.Id);
                if (source != null) { var twin = Twin(source, map); if (twin != null) m.Id = twin.ID; }
            }
        }
        void RemapBills(Map map)
        {
            ISlotGroup Group(ISlotGroup group) => group is SlotGroup slot && slot.parent is Zone_Stockpile zone && zone.Map != map
                ? ((Zone_Stockpile)Twin(zone, map)).slotGroup : group;
            bool changed = false;
            foreach (var giver in Things.OfType<IBillGiver>())
                foreach (var bill in giver.BillStack.Bills.OfType<Bill_Production>())
                {
                    var store = bill.GetSlotGroup(); var twin = Group(store);
                    if (store != twin) { bill.SetStoreMode(bill.GetStoreMode(), twin); changed = true; }
                    var include = bill.GetIncludeSlotGroup(); var includeTwin = Group(include);
                    if (include != includeTwin) { bill.SetIncludeGroup(includeTwin); changed = true; }
                }
            if (changed) cachedThings = null;
        }
        public static Zone Twin(Zone source, Map map)
        {
            var twin = map.zoneManager.AllZones.FirstOrDefault(z => z.GetType() == source.GetType() && z.RenamableLabel == source.RenamableLabel);
            if (twin != null) return twin;
            if (source is Zone_Stockpile stock)
            {
                var created = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager);
                created.settings.CopyFrom(stock.settings); twin = created;
            }
            else if (source is Zone_Growing growing)
            {
                var created = new Zone_Growing(map.zoneManager); created.SetPlantDefToGrow(growing.GetPlantDefToGrow()); created.allowSow = growing.allowSow; created.allowCut = growing.allowCut; twin = created;
            }
            else if (source is Zone_Fishing) twin = new Zone_Fishing(map.zoneManager);
            else
            {
                // Modded zones follow the vanilla (ZoneManager) constructor convention; their settings aren't copied.
                try { twin = (Zone)Activator.CreateInstance(source.GetType(), map.zoneManager); }
                catch (Exception e)
                {
                    Log.WarningOnce($"[OpenWorld] Zone type {source.GetType()} cannot follow its chunk into another window, so its cells lose the zone: {e.Message}", source.GetType().GetHashCode());
                    return null;
                }
            }
            twin.label = source.RenamableLabel; twin.color = source.color; map.zoneManager.RegisterZone(twin); return twin;
        }
        public static Area Twin(Area source, Map map)
        {
            var twin = map.areaManager.AllAreas.FirstOrDefault(a => a.GetType() == source.GetType() && (!(a is Area_Allowed) || a.Label == source.Label));
            if (twin == null && source is Area_Allowed && map.areaManager.TryMakeNewAllowed(out var allowed)) { allowed.SetLabel(source.Label); allowed.SetColor(source.Color); twin = allowed; }
            return twin;
        }
        public static void RewriteStore(Map from, Map to)
        {
            var zones = from.zoneManager.AllZones.Select(z => (source: z, twin: Twin(z, to))).Where(p => p.twin != null).ToDictionary(p => p.source.ID, p => p.twin.ID);
            var areas = from.areaManager.AllAreas.Select(a => (source: a, twin: Twin(a, to))).Where(p => p.twin != null).ToDictionary(p => p.source.ID, p => p.twin.ID);
            foreach (var snapshot in ChunkStore.Current.Snapshots)
            {
                foreach (var m in snapshot.Zones) if (zones.TryGetValue(m.Id, out int id)) m.Id = id;
                foreach (var m in snapshot.Areas) if (areas.TryGetValue(m.Id, out int id)) m.Id = id;
                snapshot.RemapBills(to);
                snapshot.Plans.RemoveAll(m => !to.planManager.AllPlans.Any(p => planId(p) == m.Id));
            }
        }

        // TerrainRemoveTick is internal in 1.7, so box queue entries only while unloading a chunk.
        static readonly System.Reflection.FieldInfo terrainQueue = AccessTools.Field(typeof(TempTerrainManager), "terrainToRemove");
        static List<(IntVec3 cell, int tick)> PendingTerrain(Map map)
        {
            var result = new List<(IntVec3, int)>();
            var queue = terrainQueue.GetValue(map.tempTerrain);
            foreach (var pair in (System.Collections.IEnumerable)queue.GetType().GetProperty("UnorderedItems").GetValue(queue))
            {
                var entry = pair.GetType().GetField("Item1").GetValue(pair);
                result.Add(((IntVec3)entry.GetType().GetField("cell").GetValue(entry), (int)entry.GetType().GetField("tick").GetValue(entry)));
            }
            return result;
        }
        // Vanilla keeps the controller at map.Center, but its spread sources belong to the
        // departing terrain. GetNextCell checks only neighbors, even after the slot is reused.
        static readonly AccessTools.FieldRef<Flood, HashSet<IntVec3>[]> floodSources =
            AccessTools.FieldRefAccess<Flood, HashSet<IntVec3>[]>("openCellWeights");

        static readonly AccessTools.FieldRef<TorrentialRainFlood, Dictionary<IntVec3, int>> rainCells =
            AccessTools.FieldRefAccess<TorrentialRainFlood, Dictionary<IntVec3, int>>("floodedCells");

        static void RemoveFloodSources(Map map, HashSet<IntVec3> cells)
        {
            foreach (var thing in map.thingGrid.ThingsListAtFast(map.Center))
                if (thing is Flood flood)
                    {
                    foreach (var sources in floodSources(flood)) sources.RemoveWhere(cells.Contains);
                    if (flood is TorrentialRainFlood rain)
                        foreach (var cell in cells) rainCells(rain).Remove(cell);
                }
        }

        static void RemovePendingTerrain(Map map, HashSet<IntVec3> cells)
        {
            var entries = PendingTerrain(map);
            if (!entries.Any(e => cells.Contains(e.cell))) return;
            var queue = terrainQueue.GetValue(map.tempTerrain);
            queue.GetType().GetMethod("Clear").Invoke(queue, null);
            foreach (var e in entries) if (!cells.Contains(e.cell)) map.tempTerrain.QueueRemoveTerrain(e.cell, e.tick);
        }

        // An edge stash is captured before its slot is revealed; the wall standing on each cell has
        // tracked reveals since. Adopt the live fog so lifting the edge doesn't refog a revealed line.
        public void AdoptFog(Map map)
        {
            cachedGrids = null;
            var values = new int[Cells.Count * 8]; DataSerializeUtility.LoadInt(Grids, values.Length, (i, v) => values[i] = v);
            for (int n = 0; n < Cells.Count; n++) values[n * 8 + 7] = map.fogGrid.IsFogged(Cells[n]) ? 1 : 0;
            Grids = DataSerializeUtility.SerializeInt(values);
        }
        IEnumerable<bool> RestoreGrids(Map map, int[] values, TerrainDef[] terrains, ColorDef[] colors, RoofDef[] roofs)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            for (int start = 0; start < CellCount; start += Loading.CellsPerStep)
            {
                using (new SnapshotScope()) RestoreRange(map, values, terrains, colors, roofs, start, Math.Min(start + Loading.CellsPerStep, CellCount));
                if (LoadBudget.Over(timer, 6)) { yield return true; timer.Restart(); }
            }
            if (CellCount > 0)
            {
                int minX = int.MaxValue, minZ = int.MaxValue, maxX = int.MinValue, maxZ = int.MinValue;
                for (int n = 0; n < CellCount; n++)
                {
                    var c = CellAt(n);
                    if (c.x < minX) minX = c.x; if (c.x > maxX) maxX = c.x;
                    if (c.z < minZ) minZ = c.z; if (c.z > maxZ) maxZ = c.z;
                }
                DirtySections(map, new CellRect(minX, minZ, maxX - minX + 1, maxZ - minZ + 1));
            }
            map.terrainGrid.Drawer.SetDirty(); map.fertilityGrid.Drawer.SetDirty(); map.roofGrid.Drawer.SetDirty(); map.mapTemperature.Drawer.SetDirty();
        }

        void RestoreRange(Map map, int[] values, TerrainDef[] terrains, ColorDef[] colors, RoofDef[] roofs, int start, int end)
        {
            var tg = map.terrainGrid; var tgUnder = under(tg); var tgTemp = temp(tg); var tgWater = water(tg);
            var fg = fog(map.fogGrid); var ci = map.cellIndices;
            var rg = map.roofGrid; var sg = map.snowGrid;
            for (int n = start; n < end; n++)
            {
                var c = Cells[n]; int i = ci.CellToIndex(c), p = n * 8;
                var oldTop = tg.topGrid[i];
                if (oldTop?.glowRadius > 0f) map.glowGrid.DeregisterTerrain(c);
                var newTop = terrains[values[p]];
                tg.topGrid[i] = newTop; tgUnder[i] = terrains[values[p + 1]];
                // Direct grid writes bypass SetTerrain; keep Odyssey's water bodies in step (a stale body throws on a later SetTerrain).
                if (oldTop?.waterBodyType != newTop?.waterBodyType) map.waterBodyTracker?.Notify_TerrainChanged(c, oldTop, newTop);
                tg.foundationGrid[i] = terrains[values[p + 2]]; tgTemp[i] = terrains[values[p + 3]]; tg.colorGrid[i] = colors[values[p + 4]];
                if (newTop?.IsWater == true) tgWater.Add(c); else tgWater.Remove(c);
                if (newTop?.glowRadius > 0f) map.glowGrid.RegisterTerrain(c);
                var roof = roofs[values[p + 5]];
                if (roof != null || rg.RoofAt(c) != null) rg.SetRoof(c, roof);
                float snow = BitConverter.Int32BitsToSingle(values[p + 6]);
                if (snow != 0f || sg.GetDepth(c) != 0f) sg.SetDepth(c, snow);
                bool fogged = values[p + 7] != 0;
                if (fg.IsSet(i) != fogged)
                {
                    fg.Set(i, fogged);
                    map.events.Notify_CellFogChanged(c, fogged);
                }
                map.pathing.RecalculatePerceivedPathCostAt(c);
                dirty(map.regionDirtyer, c, newTop?.passability != Traversability.Impassable);
            }
        }

        public ulong ContentHash(Func<Thing, bool> normalizeId = null)
        {
            ulong h = 14695981039346656037;
            foreach (string line in ContentLines(normalizeId)) { foreach (char c in line) { h ^= c; h *= 1099511628211; } h ^= 255; h *= 1099511628211; }
            return h;
        }

        /// <summary>The content compared by <see cref="ContentHash"/>, one line per item, for diagnosing mismatches.</summary>
        public List<string> ContentLines(Func<Thing, bool> normalizeId = null)
        {
            var lines = new List<string>();
            var values = new int[CellCount * 8]; DataSerializeUtility.LoadInt(Grids, values.Length, (i, v) => values[i] = v);
            for (int n = 0; n < CellCount; n++)
                lines.Add($"cell {CellAt(n)} " + string.Join(",", Enumerable.Range(0, 8).Select(k => k < 6 && values[n * 8 + k] != 0 ? Palette[values[n * 8 + k] - 1] : values[n * 8 + k].ToString())));
            var thingLines = Things.OrderBy(t => t.thingIDNumber).Select(t =>
                normalizeId?.Invoke(t) == true
                    ? $"thing compressed:{t.def.defName}:{t.Position}:-:{t.stackCount}:{t.HitPoints}:{(t is Plant p ? p.Growth : 0)}"
                    : $"thing {t.ThingID}:{t.def.defName}:{t.Position}:{(normalizeId != null && t is Pawn ? "-" : t.Rotation.AsInt.ToString())}:{t.stackCount}:{t.HitPoints}:{(t is Plant plant ? plant.Growth : 0)}");
            // Vanilla regenerates IDs and rotations of unreferenced compressible map things on load
            // (MapFileCompressor.ThingsToSpawnAfterLoad saves only def and cell), and pawns re-face on spawn (Pawn_RotationTracker.Notify_Spawned).
            // Sort their records independently of those IDs only for loaded-map comparisons.
            lines.AddRange(normalizeId == null ? thingLines : thingLines.OrderBy(line => line, StringComparer.Ordinal));
            if (PackedRocks != null && PackedRocks.Length > 0)
                lines.AddRange(PackedRocks
                    .Select(r => (r.CellIndex, def: Palette[r.DefIndex - 1], paint: r.PaintColorIndex > 0 ? Palette[r.PaintColorIndex - 1] : "-", canChange: (r.Flags & 1) != 0))
                    .OrderBy(x => x.CellIndex).ThenBy(x => x.def, StringComparer.Ordinal)
                    .Select(x => $"packedRock {x.def}:{CellAt(x.CellIndex)}:{x.paint}:{x.canChange}"));
            if (PackedPlants != null && PackedPlants.Length > 0)
                lines.AddRange(PackedPlants
                    .Select(p => (p.CellIndex, def: Palette[p.DefIndex - 1], p.Growth, p.Age, p.UnlitTicks, p.MadeLeaflessTick))
                    .OrderBy(x => x.CellIndex).ThenBy(x => x.def, StringComparer.Ordinal)
                    .Select(x => $"packedPlant {x.def}:{CellAt(x.CellIndex)}:{x.Growth}:{x.Age}:{x.UnlitTicks}:{x.MadeLeaflessTick}"));
            foreach (var d in Designations.OrderBy(d => d.def.defName).ThenBy(d => d.target.Cell.z).ThenBy(d => d.target.Cell.x)) lines.Add($"designation {d.def.defName}:{d.target.Cell}:{d.target.Thing?.ThingID}:{d.colorDef?.defName}");
            foreach (var m in Zones.OrderBy(m => m.Id)) lines.Add($"zone {m.Id}: " + string.Join(",", m.Cells));
            foreach (var m in Areas.OrderBy(m => m.Id)) lines.Add($"area {m.Id}: " + string.Join(",", m.Cells));
            foreach (var m in Plans.OrderBy(m => m.Id)) lines.Add($"plan {m.Id}: " + string.Join(",", m.Cells));
            foreach (var m in TerrainTimers.OrderBy(m => m.Cells[0])) lines.Add($"timer {m.Id}: " + string.Join(",", m.Cells));
            return lines;
        }
    }

    // All suppression is scoped to synchronous unload/restore; ordinary vanilla behavior is unchanged.
    public sealed class SnapshotScope : IDisposable
    {
        static int depth;
        public static bool Active => depth > 0;
        internal static void Enter() => depth++;
        internal static void Exit() => depth--;
        public SnapshotScope() { depth++; }
        public void Dispose() { depth--; }
    }
    [HarmonyPatch(typeof(GenConstruct), nameof(GenConstruct.GetAttachedBuildings))]
    static class Patch_SnapshotAttachments
    {
        static bool Prefix(ref List<Thing> __result)
        {
            if (!SnapshotScope.Active) return true;
            __result = new List<Thing>(); return false;
        }
    }
    [HarmonyPatch(typeof(CompWakeUpDormant), nameof(CompWakeUpDormant.Activate))]
    static class Patch_SnapshotMechWake { static bool Prefix() => !SnapshotScope.Active; }
    [HarmonyPatch(typeof(CompCanBeDormant), nameof(CompCanBeDormant.WakeUp))]
    static class Patch_SnapshotDormancy { static bool Prefix() => !SnapshotScope.Active; }
    [HarmonyPatch(typeof(FogGrid), nameof(FogGrid.Notify_FogBlockerRemoved))]
    static class Patch_SnapshotFog { static bool Prefix() => !SnapshotScope.Active; }
    [HarmonyPatch(typeof(RoofCollapseCellsFinder), nameof(RoofCollapseCellsFinder.Notify_RoofHolderDespawned))]
    static class Patch_SnapshotRoof { static bool Prefix() => !SnapshotScope.Active; }
    [HarmonyPatch(typeof(CompAssignableToPawn), nameof(CompAssignableToPawn.PostDeSpawn))]
    static class Patch_SnapshotOwners { static bool Prefix() => !SnapshotScope.Active; }
    // A reliquary drops its relic when it despawns; a stored chunk keeps the relic inside.
    [HarmonyPatch(typeof(CompThingContainer), nameof(CompThingContainer.PostDeSpawn))]
    static class Patch_SnapshotContainer { static bool Prefix() => !SnapshotScope.Active; }
    [HarmonyPatch(typeof(Building_Bed), nameof(Building_Bed.DeSpawn))]
    static class Patch_SnapshotBed
    {
        static bool Prefix(Building_Bed __instance, DestroyMode mode)
        {
            if (!SnapshotScope.Active) return true;
            BaseDespawn(__instance, mode); return false;
        }
        [HarmonyReversePatch, HarmonyPatch(typeof(Building), nameof(Building.DeSpawn))]
        static void BaseDespawn(Building instance, DestroyMode mode) => throw new NotImplementedException("Harmony reverse patch");
    }

    // Vanilla RemoveCellFromExistingBody, two changes on window maps:
    // - A removed root moves to a neighbour in the same body. Vanilla scans bodiesByCell.Keys, which also walks every
    //   slot already freed, so clearing a large ocean chunk by chunk grew to ~0.8 s per chunk.
    // - Odyssey can keep a body whose cell count outlived its cells (a cell remapped to another body without
    //   decrementing the old one); a body with no cells left is dropped instead of throwing in First().
    [HarmonyLib.HarmonyPatch(typeof(RimWorld.WaterBodyTracker), "RemoveCellFromExistingBody")]
    static class Patch_StaleWaterBody
    {
        static bool Prefix(IntVec3 c, Map ___map, Dictionary<IntVec3, WaterBody> ___bodiesByCell, List<WaterBody> ___bodies)
        {
            if (!Windows.IsWindow(___map)) return true;
            if (c.GetZone(___map) is Zone_Fishing fishing) fishing.RemoveCell(c);
            if (c.GetWaterBodyType(___map) != WaterBodyType.None || !___bodiesByCell.TryGetValue(c, out var body)) return false;
            ___bodiesByCell.Remove(c); body.cells.Remove(c); body.CellCount--;
            if (body.CellCount <= 0 || body.cells.Count == 0)
            {
                if (body.CellCount > 0) Log.Message($"[OpenWorld] stale water body at {c} (count {body.CellCount + 1}); dropping it");
                ___bodies.Remove(body);
            }
            else if (body.rootCell == c)
            {
                var root = IntVec3.Invalid;
                foreach (var d in GenAdj.CardinalDirections) if (body.cells.Contains(c + d)) { root = c + d; break; }
                body.rootCell = root.IsValid ? root : body.cells.First();
            }
            return false;
        }
    }
}
