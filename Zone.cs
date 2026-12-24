using Keen.VRage.Library.Mathematics;

namespace SE2FloraController;

/// <summary>
/// One area to keep clear: a set of boxes in the structure's own directions, plus a distance.
/// Anything closer than the distance to any of the boxes is inside, so the edge is rounded.
/// </summary>
internal sealed class Zone
{
    public readonly record struct Cell(Vector3 Center, Vector3 Half);

    public required Vector3D Origin;          // grid position, world
    public required Quaternion Inverse;       // world directions -> grid directions
    public required Cell[] Cells;             // grid space, metres
    public required float Distance;
    public required bool Solid;               // clear flora with a collider, and boulders
    public required bool Soft;                // clear flora without a collider
    public required Vector3D BoundCenter;     // world sphere around everything, distance included
    public required double BoundRadius;

    public bool Takes(bool solid) => solid ? Solid : Soft;

    public bool MayTouch(Vector3D center, double radius) =>
        (center - BoundCenter).LengthSquared() <= (BoundRadius + radius) * (BoundRadius + radius);

    /// <summary>Is a world-aligned box (an object's bounds) within <paramref name="distance"/> of the structure?</summary>
    public bool Contains(Vector3D center, Vector3 half, float distance)
    {
        Vector3 c = Inverse * (Vector3)(center - Origin);
        Vector3 x = Inverse * new Vector3(half.X, 0, 0), y = Inverse * new Vector3(0, half.Y, 0), z = Inverse * new Vector3(0, 0, half.Z);
        var h = new Vector3(
            MathF.Abs(x.X) + MathF.Abs(y.X) + MathF.Abs(z.X),
            MathF.Abs(x.Y) + MathF.Abs(y.Y) + MathF.Abs(z.Y),
            MathF.Abs(x.Z) + MathF.Abs(y.Z) + MathF.Abs(z.Z));
        float limit = distance * distance;
        foreach (ref readonly Cell cell in Cells.AsSpan())
        {
            float dx = MathF.Max(0, MathF.Abs(c.X - cell.Center.X) - cell.Half.X - h.X);
            float dy = MathF.Max(0, MathF.Abs(c.Y - cell.Center.Y) - cell.Half.Y - h.Y);
            float dz = MathF.Max(0, MathF.Abs(c.Z - cell.Center.Z) - cell.Half.Z - h.Z);
            if (dx * dx + dy * dy + dz * dz <= limit)
                return true;
        }
        return false;
    }

    /// <summary>Is the point within the distance of the structure when height does not count: anywhere above or below the ring?</summary>
    /// <param name="up">World direction, length 1.</param>
    public bool ContainsAnyHeight(Vector3D point, Vector3 up, float distance)
    {
        Vector3 p = ToGrid(point), u = Inverse * up;
        foreach (ref readonly Cell cell in Cells.AsSpan())
        {
            Vector3 to = cell.Center - p;
            float middle = Vector3.Dot(to, u), half = cell.Half.Length();   // the box is nearest to the upright line within half of there
            float side = (to - u * middle).Length();
            if (side <= distance)
                return true;
            if (side - half > distance)
                continue;
            float low = middle - half, high = middle + half;
            for (int i = 0; i < 24; i++)
            {
                float a = low + (high - low) / 3, b = high - (high - low) / 3;
                if (ToCell(cell, p + u * a) < ToCell(cell, p + u * b)) high = b; else low = a;
            }
            if (ToCell(cell, p + u * ((low + high) / 2)) <= distance)
                return true;
        }
        return false;

        static float ToCell(in Cell cell, Vector3 c)
        {
            float dx = MathF.Max(0, MathF.Abs(c.X - cell.Center.X) - cell.Half.X);
            float dy = MathF.Max(0, MathF.Abs(c.Y - cell.Center.Y) - cell.Half.Y);
            float dz = MathF.Max(0, MathF.Abs(c.Z - cell.Center.Z) - cell.Half.Z);
            return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
        }
    }

    public Vector3 ToGrid(Vector3D world) => Inverse * (Vector3)(world - Origin);

    /// <summary>Metres from a point (grid space) to the structure: the same measure as Contains.</summary>
    public float DistanceTo(Vector3 c)
    {
        float best = float.MaxValue;
        foreach (ref readonly Cell cell in Cells.AsSpan())
        {
            float dx = MathF.Max(0, MathF.Abs(c.X - cell.Center.X) - cell.Half.X);
            float dy = MathF.Max(0, MathF.Abs(c.Y - cell.Center.Y) - cell.Half.Y);
            float dz = MathF.Max(0, MathF.Abs(c.Z - cell.Center.Z) - cell.Half.Z);
            best = MathF.Min(best, dx * dx + dy * dy + dz * dz);
        }
        return MathF.Sqrt(best);
    }

    /// <summary>
    /// Covers the blocks with coarse cells and fills the gaps between two occupied cells in a
    /// straight line, so the inside of a hangar and the opening of a gate count as structure.
    /// Blocks are min/max corners in metres, grid space.
    /// </summary>
    public static Cell[] Cover(IReadOnlyList<(Vector3 Min, Vector3 Max)> blocks)
    {
        const int maxCells = 1000;
        for (float size = 5f; ; size *= 1.5f)
        {
            var cells = new HashSet<(int X, int Y, int Z)>();
            foreach (var (min, max) in blocks)
            {
                // Shrunk a hair so a block that ends on a cell border does not claim the next cell.
                int x1 = Floor(max.X - 0.01f, size), y1 = Floor(max.Y - 0.01f, size), z1 = Floor(max.Z - 0.01f, size);
                for (int x = Floor(min.X + 0.01f, size); x <= x1; x++)
                    for (int y = Floor(min.Y + 0.01f, size); y <= y1; y++)
                        for (int z = Floor(min.Z + 0.01f, size); z <= z1; z++)
                            cells.Add((x, y, z));
                if (cells.Count > maxCells)
                    break;
            }
            if (cells.Count > maxCells)
                continue;
            var filled = new HashSet<(int X, int Y, int Z)>(cells);
            foreach (var g in cells.GroupBy(c => (c.Y, c.Z)))
                for (int i = g.Min(c => c.X); i <= g.Max(c => c.X); i++) filled.Add((i, g.Key.Y, g.Key.Z));
            foreach (var g in cells.GroupBy(c => (c.X, c.Z)))
                for (int i = g.Min(c => c.Y); i <= g.Max(c => c.Y); i++) filled.Add((g.Key.X, i, g.Key.Z));
            foreach (var g in cells.GroupBy(c => (c.X, c.Y)))
                for (int i = g.Min(c => c.Z); i <= g.Max(c => c.Z); i++) filled.Add((g.Key.X, g.Key.Y, i));
            if (filled.Count > maxCells)
                continue;

            // A cell is usually not full: tighten the border cells to the structure's own limits.
            Vector3 low = blocks[0].Min, high = blocks[0].Max;
            foreach (var (min, max) in blocks) { low = Vector3.Min(low, min); high = Vector3.Max(high, max); }
            var result = new Cell[filled.Count];
            int n = 0;
            foreach (var (x, y, z) in filled)
            {
                Vector3 a = Vector3.Max(low, new Vector3(x * size, y * size, z * size));
                Vector3 b = Vector3.Min(high, new Vector3((x + 1) * size, (y + 1) * size, (z + 1) * size));
                result[n++] = new Cell((a + b) * 0.5f, (b - a) * 0.5f);
            }
            return result;
        }
    }

    private static int Floor(float v, float size) => (int)MathF.Floor(v / size);
}
