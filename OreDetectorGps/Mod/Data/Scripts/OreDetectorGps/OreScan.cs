using System.Collections.Generic;
using System.Diagnostics;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using VRage.ModAPI;
using VRage.Voxels;
using VRageMath;

namespace OreDetectorGps
{
    // One ore found in a 32 m cell: its voxel map, the cell, the voxel material and where it is
    public struct FoundOre
    {
        public OreKey Key;
        public string Ore;
        public Vector3D Position;
    }

    // The mod's own ore scan, used when the Performance plugin doesn't serve the deposits. It is
    // the game's ore detector query (MyDepositQuery) reading only the 32 m cells within the
    // detection sphere, as the Performance plugin's query does. The constructor runs on the main
    // thread, Run on a worker thread.
    public sealed class OreScan
    {
        public const int CellSize = 32;

        // Rare voxel materials and the ore they give, by material index
        private static bool[] rare;
        private static string[] ores;

        private struct Target
        {
            public MyVoxelBase VoxelMap;

            // Through the mod API: MyVoxelBase.Storage is the game's own interface, which the mod
            // whitelist prohibits
            public IMyStorage Storage;
            public Vector3D Center;
            public Vector3I MinCell;
            public Vector3I MaxCell;
            public Vector3D Position;
            public Vector3 SizeHalf;
            public Vector3I StorageMin;
            public Quaternion Rotation;
        }

        private static readonly List<MyVoxelBase> VoxelMaps = new List<MyVoxelBase>();

        private readonly List<Target> targets = new List<Target>();
        private readonly double radius;

        public readonly List<FoundOre> Found = new List<FoundOre>();
        public int CellsRead;
        public long Ticks;

        public OreScan(Vector3D center, double radius)
        {
            this.radius = radius;
            if (rare == null)
                LoadMaterials();

            var worldSphere = new BoundingSphereD(center, radius);
            VoxelMaps.Clear();
            MyGamePruningStructure.GetAllVoxelMapsInSphere(ref worldSphere, VoxelMaps);
            foreach (var voxelMap in VoxelMaps)
            {
                // The same voxel maps as the game's ore detector: not the physics shapes of a
                // planet (MyVoxelPhysics, whose root is the planet)
                if (
                    voxelMap.RootVoxel != voxelMap
                    || ((IMyVoxelBase)voxelMap).Storage == null
                    || voxelMap.MarkedForClose
                )
                    continue;

                targets.Add(Place(voxelMap, center));
            }

            VoxelMaps.Clear();
        }

        public bool Empty => targets.Count == 0;

        // Called again by a new session, the definitions may differ
        public static void Unload()
        {
            rare = null;
            ores = null;
        }

        private static void LoadMaterials()
        {
            rare = new bool[256];
            ores = new string[256];
            foreach (var material in MyDefinitionManager.Static.GetVoxelMaterialDefinitions())
            {
                rare[material.Index] = material.IsRare;
                ores[material.Index] = material.MinedOre;
            }
        }

        // The detection sphere in the voxel map's storage voxels, with the map's rotation (the
        // game rotates every procedural asteroid), and the cells of its bounding box
        private Target Place(MyVoxelBase voxelMap, Vector3D center)
        {
            var target = new Target
            {
                VoxelMap = voxelMap,
                Storage = ((IMyVoxelBase)voxelMap).Storage,
                Position = voxelMap.PositionComp.GetPosition(),
                SizeHalf = voxelMap.SizeInMetresHalf,
                StorageMin = voxelMap.StorageMin,
                Rotation = Quaternion.CreateFromRotationMatrix(voxelMap.WorldMatrix),
            };
            target.Center =
                Vector3D.Transform(center, voxelMap.PositionComp.WorldMatrixNormalizedInv)
                + voxelMap.SizeInMetresHalf
                + voxelMap.StorageMin;

            var last = target.Storage.Size - 1;
            var min = Vector3I.Clamp(Vector3I.Floor(target.Center - radius), Vector3I.Zero, last);
            var max = Vector3I.Clamp(Vector3I.Floor(target.Center + radius), Vector3I.Zero, last);
            target.MinCell = min >> 5;
            target.MaxCell = max >> 5;
            return target;
        }

        // On a worker thread
        public void Run()
        {
            var start = Stopwatch.GetTimestamp();
            var cache = new MyStorageData(MyStorageDataTypeFlags.ContentAndMaterial);
            cache.Resize(new Vector3I(8));
            var sums = new Vector3[256];
            var counts = new int[256];
            foreach (var target in targets)
            {
                var storage = target.Storage;
                if (storage == null || target.VoxelMap.MarkedForClose)
                    continue;

                storage.PinAndExecute(() =>
                {
                    var cell = Vector3I.Zero;
                    for (cell.Z = target.MinCell.Z; cell.Z <= target.MaxCell.Z; cell.Z++)
                    for (cell.Y = target.MinCell.Y; cell.Y <= target.MaxCell.Y; cell.Y++)
                    for (cell.X = target.MinCell.X; cell.X <= target.MaxCell.X; cell.X++)
                    {
                        if (Touches(cell, target.Center, radius))
                            ReadCell(target, storage, cache, sums, counts, cell);
                    }
                });
            }

            Ticks = Stopwatch.GetTimestamp() - start;
        }

        // Whether any point of the cell is within the sphere: exact box to sphere distance, so a
        // cell with even a single voxel inside the detection range is read
        public static bool Touches(Vector3I cell, Vector3D center, double radius)
        {
            var dx = Outside(cell.X, center.X);
            var dy = Outside(cell.Y, center.Y);
            var dz = Outside(cell.Z, center.Z);
            return dx * dx + dy * dy + dz * dz <= radius * radius;
        }

        // Distance of the point from the cell's extent along one axis, 0 inside it
        private static double Outside(int cell, double point)
        {
            var low = (double)cell * CellSize;
            var high = low + CellSize;
            return point < low ? low - point
                : point > high ? point - high
                : 0.0;
        }

        // MyDepositQuery.ProcessCell: the cell at LOD2 (8 x 8 x 8 voxels of 4 m), the average
        // position of each rare material in it
        private void ReadCell(
            Target target,
            IMyStorage storage,
            MyStorageData cache,
            Vector3[] sums,
            int[] counts,
            Vector3I cell
        )
        {
            CellsRead++;
            var min = cell << 3;
            var max = min + 7;
            storage.ReadRange(cache, MyStorageDataTypeFlags.Content, 2, min, max);
            if (!cache.ContainsVoxelsAboveIsoLevel())
                return;

            var flags = MyVoxelRequestFlags.PreciseOrePositions;
            storage.ReadRange(cache, MyStorageDataTypeFlags.Material, 2, min, max, ref flags);
            var p = Vector3I.Zero;
            for (p.Z = 0; p.Z < 8; p.Z++)
            for (p.Y = 0; p.Y < 8; p.Y++)
            for (p.X = 0; p.X < 8; p.X++)
            {
                var index = cache.ComputeLinear(ref p);
                if (cache.Content(index) <= 127)
                    continue;

                var material = cache.Material(index);
                sums[material] += (p + min) * 4f + 2f;
                counts[material]++;
            }

            for (var i = 0; i < 256; i++)
            {
                if (counts[i] == 0)
                    continue;

                if (rare[i])
                {
                    // The same float math as the game's, so the positions match it to the last
                    // digit
                    Vector3 local = Vector3D.Transform(
                        sums[i] / counts[i] - target.SizeHalf,
                        target.Rotation
                    );
                    Found.Add(
                        new FoundOre
                        {
                            Key = new OreKey(target.VoxelMap.EntityId, cell.X, cell.Y, cell.Z, i),
                            Ore = ores[i],
                            Position = target.Position - (Vector3D)target.StorageMin + local,
                        }
                    );
                }

                sums[i] = Vector3.Zero;
                counts[i] = 0;
            }
        }
    }
}
