using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace OreDetectorGps
{
    // The latest unique ore positions an ore detector found, as GPS lines.
    //
    // A position is unique per voxel map, 32 m cell and ore material, which is how the game's
    // ore detector reports them. A new one goes to the end and the oldest drop off past
    // Capacity. One found again keeps its place, so a detector standing in a rich field doesn't
    // shuffle its list on every scan.
    public sealed class OreGpsList
    {
        public const int MaxCapacity = 100;

        private struct Entry
        {
            public OreKey Key;
            public string Ore;
            public double X;
            public double Y;
            public double Z;
        }

        // Oldest first
        private readonly List<Entry> entries = new List<Entry>();

        public int Capacity { get; private set; }

        public OreGpsList(int capacity)
        {
            SetCapacity(capacity);
        }

        // Returns whether the list changed
        public bool SetCapacity(int capacity)
        {
            Capacity = Clamp(capacity);
            return Trim();
        }

        public static int Clamp(int capacity)
        {
            return capacity < 0 ? 0
                : capacity > MaxCapacity ? MaxCapacity
                : capacity;
        }

        // Returns whether the list changed
        public bool Add(OreKey key, string ore, double x, double y, double z)
        {
            if (Capacity == 0)
                return false;

            var entry = new Entry
            {
                Key = key,
                Ore = ore,
                X = x,
                Y = y,
                Z = z,
            };
            for (var i = 0; i < entries.Count; i++)
            {
                var old = entries[i];
                if (!old.Key.Equals(key))
                    continue;

                if (old.X == x && old.Y == y && old.Z == z && old.Ore == ore)
                    return false;

                entries[i] = entry;
                return true;
            }

            entries.Add(entry);
            Trim();
            return true;
        }

        private bool Trim()
        {
            var excess = entries.Count - Capacity;
            if (excess <= 0)
                return false;

            entries.RemoveRange(0, excess);
            return true;
        }

        // One GPS line per position in the game's clipboard format, newest last. Empty when there
        // are none.
        public string Text()
        {
            var text = new StringBuilder();
            foreach (var entry in entries)
                text.Append("GPS:")
                    .Append(entry.Ore)
                    .Append(':')
                    .Append(entry.X.ToString("F2", CultureInfo.InvariantCulture))
                    .Append(':')
                    .Append(entry.Y.ToString("F2", CultureInfo.InvariantCulture))
                    .Append(':')
                    .Append(entry.Z.ToString("F2", CultureInfo.InvariantCulture))
                    .Append(":\n");

            return text.ToString();
        }
    }

    // A voxel map, a 32 m cell of it and an ore material
    public struct OreKey
    {
        public readonly long VoxelMap;
        public readonly int X;
        public readonly int Y;
        public readonly int Z;
        public readonly int Material;

        public OreKey(long voxelMap, int x, int y, int z, int material)
        {
            VoxelMap = voxelMap;
            X = x;
            Y = y;
            Z = z;
            Material = material;
        }

        public bool Equals(OreKey other)
        {
            return VoxelMap == other.VoxelMap
                && X == other.X
                && Y == other.Y
                && Z == other.Z
                && Material == other.Material;
        }
    }
}
