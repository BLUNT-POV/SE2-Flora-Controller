using Keen.VRage.Library.Mathematics;

namespace SE2FloraController;

/// <summary>What is drawn for one area: pairs of world points. Distance: of the block it was asked for; Blocks: how many it covers.</summary>
internal sealed record RangeLook(int Distance, int Blocks, Vector3D[] Net, Vector3D[] Border, float Spacing, double BuildMs);

/// <summary>
/// The ground around one or more structures as a grid of heights, and for every point of it how far it is from
/// each of them. Areas that touch are one area with one net and one border. The edge of any range is then simply the line where that number equals the range, so a moved
/// slider needs no new look at the world. Heights are read from the middle outwards, ring by ring
/// (by the game side); everything else here is plain arithmetic and runs on a worker thread.
/// </summary>
internal sealed class RangeField
{
    public const float Spare = 10;   // metres the structure may grow before the ground has to be read again

    public readonly Vector3D Origin;
    public readonly Vector3 Up, RowWay, ColWay;
    public readonly float Cell, Reach;   // metres per square; metres the structures stick out from the middle, spare included
    public readonly int Rings, Side;
    public readonly float[] H;           // metres above the level plane through Origin, NaN = not known
    public volatile int RingsRead;       // rings 0 .. RingsRead-1 have their heights
    private readonly float[] _far;       // metres to the border, counted up from the innermost: the border is at the largest distance
    private readonly float[] _near;      // metres to the nearest structure
    private readonly float[][] _each;    // metres to each structure
    private readonly int[] _ringsFar;
    private readonly Zone[] _zones;
    private readonly (float R, float C, float Wide)[] _spots;   // the ground each structure can ever need, in squares

    /// <param name="middle">Null: the middle of all of them.</param>
    /// <param name="window">Nothing further from the middle than this is looked at.</param>
    public RangeField(IReadOnlyList<Zone> zones, Vector3D? middle, double window, Func<Vector3D, Vector3> up)
    {
        _zones = zones.ToArray();
        Vector3D center = zones[0].BoundCenter;
        double round = zones[0].BoundRadius;
        foreach (Zone z in zones.Skip(1))
        {
            Vector3D way = z.BoundCenter - center;
            double l = way.Length();
            if (l + z.BoundRadius <= round)
                continue;
            double wider = Math.Max(round, (round + l + z.BoundRadius) / 2);
            if (l > 0.01)
                center += way * ((wider - round) / l);
            round = wider;
        }
        Origin = middle ?? center;
        Up = up(Origin);
        RowWay = Vector3.Normalize(Vector3.Cross(Up, MathF.Abs(Up.Y) < 0.9f ? new Vector3(0, 1, 0) : new Vector3(1, 0, 0)));
        ColWay = Vector3.Cross(Up, RowWay);
        Reach = (float)zones.Max(z => (z.BoundCenter - Origin).Length() + z.BoundRadius) + Spare;
        float all = (float)Math.Min(window, Reach + ClearSettings.MaxDistance);
        Cell = MathF.Max(2, all / 250);
        Rings = (int)MathF.Ceiling(all / Cell) + 2;
        Side = 2 * Rings + 1;
        H = new float[Side * Side];
        _far = new float[Side * Side];
        _near = new float[Side * Side];
        Array.Fill(H, float.NaN);
        _each = new float[_zones.Length][];
        _ringsFar = new int[_zones.Length];
        _spots = new (float, float, float)[_zones.Length];
        for (int i = 0; i < _zones.Length; i++)
        {
            _each[i] = new float[Side * Side];
            var (r, c) = On(_zones[i].BoundCenter);
            _spots[i] = (r, c, (float)(_zones[i].BoundRadius + Spare + ClearSettings.MaxDistance) / Cell + 3);
        }
    }

    private (float R, float C) On(Vector3D point)
    {
        var from = (Vector3)(point - Origin);
        return (Rings + Vector3.Dot(from, RowWay) / Cell, Rings + Vector3.Dot(from, ColWay) / Cell);
    }

    /// <summary>Can this square ever be inside one of the areas? Ground in between is not read.</summary>
    public bool Wants(int square)
    {
        for (int i = 0; i < _spots.Length; i++)
            if (Wants(i, square))
                return true;
        return false;
    }

    private bool Wants(int zone, int square)
    {
        var (r, c, wide) = _spots[zone];
        float y = square / Side - r, x = square % Side - c;
        return y * y + x * x <= wide * wide;
    }

    /// <summary>How many rings have to be read before these ranges can be drawn. 0 = that one is left out, below 0 = only drawn if it touches.</summary>
    public int RingsFor(int[] distances)
    {
        double far = 0;
        for (int i = 0; i < _zones.Length; i++)
            if (distances[i] != 0)
                far = Math.Max(far, (_zones[i].BoundCenter - Origin).Length() + _zones[i].BoundRadius + Spare + Math.Abs(distances[i]));
        return Math.Min(Rings + 1, (int)Math.Ceiling(far / Cell) + 2);
    }

    public Vector3D Point(float r, float c, float h) =>
        Origin + (Vector3D)(RowWay * ((r - Rings) * Cell) + ColWay * ((c - Rings) * Cell) + Up * h);

    /// <summary>Square number j of ring k, or -1 in the corners that no range reaches.</summary>
    public int Square(int k, int j)
    {
        int r, c;
        if (k == 0)
            r = c = 0;
        else
        {
            int side = j / (2 * k), at = j % (2 * k) - k;
            (r, c) = side switch { 0 => (-k, at), 1 => (at, k), 2 => (k, -at), _ => (-at, -k) };
        }
        return r * r + c * c > (Rings + 0.5f) * (Rings + 0.5f) ? -1 : (r + Rings) * Side + c + Rings;
    }

    /// <summary>A structure changed shape. False = it grew too much for this ground.</summary>
    public bool Take(int i, Zone zone)
    {
        if ((zone.BoundCenter - _zones[i].BoundCenter).Length() + zone.BoundRadius > _spots[i].Wide * Cell - ClearSettings.MaxDistance - 3 * Cell)
            return false;
        _zones[i] = zone;
        _ringsFar[i] = 0;
        return true;
    }

    // ------------------------------------------------------------ worker thread, one at a time

    public const int MaxLines = 12000;   // more than this: a wider net

    /// <param name="distances">See RingsFor.</param>
    /// <param name="first">The block it is about: the ones that are only drawn if they touch, touch this one or each other up to this one.</param>
    public RangeLook Build(int[] distances, int first, int rings)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        List<int> used = Used(distances, first);
        foreach (int i in used)
            MeasureTo(i, rings);
        int distance = used.Max(i => Math.Abs(distances[i]));
        for (int at = 0; at < _far.Length; at++)
        {
            float far = float.IsNaN(H[at]) ? float.NaN : float.MaxValue, near = far;
            foreach (int i in used)
            {
                float d = _each[i][at];
                far = MathF.Min(far, d - Math.Abs(distances[i]) + distance);
                near = MathF.Min(near, d);
            }
            (_far[at], _near[at]) = (far, near);
        }
        int reach = Math.Min(RingsFor(distances), rings) - 1;
        List<List<Spot>> edge = Contours(distance, reach);

        int inside = 0;
        for (int r = Rings - reach; r <= Rings + reach; r++)
            for (int c = Rings - reach; c <= Rings + reach; c++)
                if (_near[r * Side + c] > 0 && _far[r * Side + c] <= distance)
                    inside++;
        // Fine for a small range, 10 m for the largest; wider still around a big structure. A net of
        // triangles with sides s has about 3.5 / s2 lines per square metre.
        float s = MathF.Min(Math.Clamp(2 + 8 * (distance - 25) / 225f, 2, 10), MathF.Max(0.8f, distance / 2f));
        s = MathF.Max(s, MathF.Sqrt(3.46f * inside * Cell * Cell / 8000));
        List<Vector3D> net;
        for (int go = 0; ; go++)
        {
            net = Net(distance, reach, edge, s, used);
            if (net.Count / 2 <= MaxLines || go == 4)
                break;
            s *= 1.25f;
        }

        var border = new List<Vector3D>();
        foreach (List<Spot> loop in edge)
            Border(loop, border);
        return new RangeLook(Math.Abs(distances[first]), used.Count, net.ToArray(), border.ToArray(), s, System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
    }

    private List<int> Used(int[] distances, int first)
    {
        var used = new List<int>();
        var todo = new Queue<int>([first]);
        var seen = new HashSet<int> { first };
        while (todo.TryDequeue(out int a))
        {
            used.Add(a);
            for (int b = 0; b < _zones.Length; b++)
                if (distances[b] != 0 && !seen.Contains(b) && Near(_zones[a], _zones[b], Math.Abs(distances[a]) + Math.Abs(distances[b])))
                {
                    seen.Add(b);
                    todo.Enqueue(b);
                }
        }
        for (int i = 0; i < _zones.Length; i++)
            if (distances[i] > 0 && seen.Add(i))
                used.Add(i);
        return used;
    }

    /// <summary>Are two structures this close to each other? A little generous: at worst a border is shown that only just does not touch.</summary>
    private static bool Near(Zone a, Zone b, float metres)
    {
        if ((a.BoundCenter - b.BoundCenter).Length() > a.BoundRadius + b.BoundRadius + metres)
            return false;
        if (a.Cells.Length > b.Cells.Length)
            (a, b) = (b, a);
        Quaternion turn = Quaternion.Inverse(a.Inverse);
        foreach (Zone.Cell cell in a.Cells)
            if (b.DistanceTo(b.ToGrid(a.Origin + (Vector3D)(turn * cell.Center))) - cell.Half.Length() <= metres)
                return true;
        return false;
    }

    private void MeasureTo(int zone, int rings)
    {
        const float outside = 100_000;
        Zone z = _zones[zone];
        float[] far = _each[zone];
        Vector3 start = z.ToGrid(Origin), row = z.Inverse * RowWay, col = z.Inverse * ColWay, up = z.Inverse * Up;
        for (int k = _ringsFar[zone]; k < rings; k++)
            for (int j = 0; j < Math.Max(1, 8 * k); j++)
                if (Square(k, j) is >= 0 and var i)
                    far[i] = float.IsNaN(H[i]) ? float.NaN : !Wants(zone, i) ? outside
                        : z.DistanceTo(start + row * ((i / Side - Rings) * Cell) + col * ((i % Side - Rings) * Cell) + up * H[i]);
        _ringsFar[zone] = Math.Max(_ringsFar[zone], rings);
    }

    private readonly record struct Spot(float R, float C, float H);

    /// <summary>The lines on the ground that are exactly this far from the structure. A closed one ends with its first point.</summary>
    private List<List<Spot>> Contours(float level, int reach)
    {
        var spots = new Dictionary<int, Spot>();               // by the side of a square it crosses
        var links = new Dictionary<int, (int A, int B)>();
        int lo = Rings - reach, hi = Rings + reach;
        for (int r = lo; r < hi; r++)
            for (int c = lo; c < hi; c++)
            {
                int i = r * Side + c;
                float a = _far[i], b = _far[i + 1], d = _far[i + Side], e = _far[i + Side + 1];
                int kind = (a <= level ? 1 : 0) | (b <= level ? 2 : 0) | (e <= level ? 4 : 0) | (d <= level ? 8 : 0);
                if (kind is 0 or 15 || float.IsNaN(a + b + d + e))
                    continue;
                int top = 2 * i, left = 2 * i + 1, bottom = 2 * (i + Side), right = 2 * (i + 1) + 1;
                switch (kind)
                {
                    case 1 or 14: Link(top, left); break;
                    case 2 or 13: Link(top, right); break;
                    case 4 or 11: Link(right, bottom); break;
                    case 8 or 7: Link(bottom, left); break;
                    case 3 or 12: Link(left, right); break;
                    case 6 or 9: Link(top, bottom); break;
                    default:   // two opposite corners inside: the middle decides whether they touch
                        if (((a + b + d + e) / 4 <= level) == (kind == 5)) { Link(top, right); Link(bottom, left); }
                        else { Link(top, left); Link(right, bottom); }
                        break;
                }
            }

        var lines = new List<List<Spot>>();
        foreach (int end in links.Where(l => l.Value.B < 0).Select(l => l.Key).ToList())
            if (links.ContainsKey(end))
                lines.Add(Follow(end));
        while (links.Count > 0)
        {
            int first = links.First().Key;
            List<Spot> loop = Follow(first);
            loop.Add(loop[0]);
            lines.Add(loop);
        }
        return lines;

        void Link(int a, int b) { Join(a, b); Join(b, a); }
        void Join(int a, int b)
        {
            spots.TryAdd(a, Cross(a, level));
            links[a] = links.TryGetValue(a, out var l) ? (l.A, b) : (b, -1);
        }
        List<Spot> Follow(int at)
        {
            var line = new List<Spot>();
            while (links.Remove(at, out var l))
            {
                line.Add(spots[at]);
                at = links.ContainsKey(l.A) ? l.A : l.B;
            }
            return line;
        }
    }

    private Spot Cross(int side, float level)
    {
        int i = side / 2, j = side % 2 == 0 ? i + 1 : i + Side;
        float t = Math.Clamp((level - _far[i]) / (_far[j] - _far[i]), 0, 1);
        float r = i / Side, c = i % Side;
        return side % 2 == 0 ? new(r, c + t, H[i] + (H[j] - H[i]) * t) : new(r + t, c, H[i] + (H[j] - H[i]) * t);
    }

    // ------------------------------------------------------------ the net

    /// <summary>
    /// Like the net over a boulder in the Pathfinder: rings from the edge inwards, joined into triangles.
    /// Around a structure the rings split and merge, so the triangles come from the points themselves.
    /// </summary>
    private List<Vector3D> Net(float distance, int reach, List<List<Spot>> edge, float s, List<int> used)
    {
        var at = new List<Spot>();
        var ring = new List<int>();   // 0 = on the border
        for (int k = 0; ; k++)
        {
            float level = distance - k * s;
            if (k > 0 && level < 0.4f * s)
                break;
            foreach (List<Spot> line in k == 0 ? edge : Contours(level, reach))
                Spread(line, s, p => { at.Add(p); ring.Add(k); });
        }
        // The middle of every block by itself.
        var middles = new List<Spot>();
        foreach (Zone z in used.Select(i => _zones[i]).Where(z => z.BoundRadius < 5))
            if (On(z.BoundCenter) is var (y, x) && y >= 1 && x >= 1 && y < Side - 1 && x < Side - 1 && Between(H, y, x) is var middle && !float.IsNaN(middle))
                middles.Add(new(y, x, middle));
        var mids = new HashSet<int>();   // where the blocks are: only the net around them is drawn
        if (used.Count == 1)
            foreach (Spot p in middles)
            {
                mids.Add(at.Count);
                at.Add(p);
                ring.Add(1);
            }

        // Where the distance hardly changes (ground deep below a building) the rings lie far apart: fill up.
        var taken = new Dictionary<(int, int), List<Spot>>();
        float box = 0.95f * s / Cell;
        (int, int) Box(Spot p) => ((int)(p.R / box), (int)(p.C / box));
        foreach (Spot p in at)
            Put(p);
        if (used.Count > 1)
            foreach (Spot p in middles.Where(Free))
            {
                Put(p);
                mids.Add(at.Count);
                at.Add(p);
                ring.Add(1);
            }
        for (int r = Rings - reach; r <= Rings + reach; r++)
            for (int c = Rings - reach; c <= Rings + reach; c++)
                if (_near[r * Side + c] > 1 && _far[r * Side + c] < distance && new Spot(r, c, H[r * Side + c]) is var p && Free(p))
                {
                    Put(p);
                    at.Add(p);
                    ring.Add(1);
                }

        void Put(Spot p) { if (taken.TryGetValue(Box(p), out var l)) l.Add(p); else taken[Box(p)] = [p]; }
        bool Free(Spot p)
        {
            var (y, x) = Box(p);
            for (int i = y - 1; i <= y + 1; i++)
                for (int j = x - 1; j <= x + 1; j++)
                    if (taken.TryGetValue((i, j), out var l))
                        foreach (Spot q in l)
                            if ((q.R - p.R) * (q.R - p.R) + (q.C - p.C) * (q.C - p.C) < box * box)
                                return false;
            return true;
        }

        var lines = new List<Vector3D>();
        if (at.Count < 3 || mids.Count == 0)
            return lines;
        // Only a small patch where each block stands (user 2026-12-22: "where is that block" helper, the
        // rest of the net was noise): the triangle the block splits, and the triangles around it.
        var edges = Triangles.Edges(at.ConvertAll(p => (X: (double)p.R * Cell, Y: (double)p.C * Cell))).ToList();
        var corners = new HashSet<int>(mids);
        var next = new Dictionary<int, HashSet<int>>();
        foreach (var (a, b) in edges)
        {
            if (mids.Contains(a)) corners.Add(b);
            else if (mids.Contains(b)) corners.Add(a);
            (next.TryGetValue(a, out var na) ? na : next[a] = new()).Add(b);
            (next.TryGetValue(b, out var nb) ? nb : next[b] = new()).Add(a);
        }
        foreach (var (a, b) in edges)
        {
            // Spokes from the split triangle's corners, and the outer side of each triangle around
            // a corner (both ends next to the same corner), which closes the ring of triangles.
            if (!corners.Contains(a) && !corners.Contains(b) && !next[a].Any(c => corners.Contains(c) && !mids.Contains(c) && next[b].Contains(c)))
                continue;
            Spot p = at[a], q = at[b];
            float dr = (p.R - q.R) * Cell, dc = (p.C - q.C) * Cell;
            if (dr * dr + dc * dc > 2.2f * 2.2f * s * s)
                continue;   // across a building, or between two separate pieces
            float mid = Between(_far, (p.R + q.R) / 2, (p.C + q.C) / 2);
            if (!(mid <= distance) || ring[a] == 0 && ring[b] == 0 && mid > distance - 0.15f * s)
                continue;   // outside, or the border itself
            Lay(p with { H = p.H + Lift * Steep(p.R, p.C) }, q with { H = q.H + Lift * Steep(q.R, q.C) }, 0, lines);
        }
        return lines;
    }

    /// <summary>Points evenly along a line, about s metres apart.</summary>
    private void Spread(List<Spot> line, float s, Action<Spot> add)
    {
        float all = 0;
        for (int i = 1; i < line.Count; i++)
            all += Far(line[i - 1], line[i]);
        bool closed = line.Count > 3 && line[0] == line[^1];
        int n = (int)MathF.Round(all / s);
        if (n < 3)
            return;
        float step = all / n, next = 0, gone = 0;
        int left = closed ? n : n + 1;
        for (int i = 1; i < line.Count && left > 0; i++)
        {
            float l = Far(line[i - 1], line[i]);
            while (left > 0 && next <= gone + l + 0.001f)
            {
                float t = l > 0 ? Math.Clamp((next - gone) / l, 0, 1) : 0;
                var (a, b) = (line[i - 1], line[i]);
                add(new(a.R + (b.R - a.R) * t, a.C + (b.C - a.C) * t, a.H + (b.H - a.H) * t));
                next += step;
                left--;
            }
            gone += l;
        }
    }

    private float Far(Spot a, Spot b) => MathF.Sqrt((a.R - b.R) * (a.R - b.R) + (a.C - b.C) * (a.C - b.C)) * Cell;

    private const float Lift = 0.3f, Clear = 0.12f;

    /// <summary>Ground bulging up through a line would hide it: the line is bent over the worst bulge, then each half the same way.</summary>
    private void Lay(Spot a, Spot b, int depth, List<Vector3D> lines)
    {
        if (depth < 2)
        {
            int parts = Math.Clamp((int)MathF.Ceiling(Far(a, b) / Cell * 1.5f), 2, 8);
            float worst = 0;
            Spot over = default;
            for (int k = 1; k < parts; k++)
            {
                float t = (float)k / parts, r = a.R + (b.R - a.R) * t, c = a.C + (b.C - a.C) * t;
                float ground = Between(H, r, c), steep = Steep(r, c);
                float bulge = (ground - (a.H + (b.H - a.H) * t)) / steep + Clear;   // NaN is never worse
                if (bulge > worst)
                    (worst, over) = (bulge, new(r, c, ground + Lift * steep));
            }
            if (worst > 0)
            {
                Lay(a, over, depth + 1, lines);
                Lay(over, b, depth + 1, lines);
                return;
            }
        }
        lines.Add(Point(a.R, a.C, a.H));
        lines.Add(Point(b.R, b.C, b.H));
    }

    /// <summary>The border, just above the net. Points that lie on a straight line between two others are left out.</summary>
    private void Border(List<Spot> loop, List<Vector3D> lines)
    {
        if (loop.Count < 2)
            return;
        Vector3D[] p = loop.Select(q => Point(q.R, q.C, q.H + (Lift + 0.1f) * Steep(q.R, q.C))).ToArray();
        for (int a = 0; a < p.Length - 1;)
        {
            int b = a + 1;
            while (b + 1 < p.Length && b - a < 8 && Straight(a, b + 1))
                b++;
            if ((p[b] - p[a]).LengthSquared() > 0.0001)   // the game cannot draw a line without length
            {
                lines.Add(p[a]);
                lines.Add(p[b]);
            }
            a = b;
        }

        bool Straight(int a, int b)
        {
            Vector3 way = (Vector3)(p[b] - p[a]);
            float l = way.LengthSquared();
            if (l < 0.01f)
                return false;
            for (int k = a + 1; k < b; k++)
            {
                var d = (Vector3)(p[k] - p[a]);
                if ((d - way * (Vector3.Dot(d, way) / l)).LengthSquared() > 0.06f * 0.06f)
                    return false;
            }
            return true;
        }
    }

    private float Between(float[] v, float r, float c)
    {
        int r0 = Math.Clamp((int)r, 0, Side - 2), c0 = Math.Clamp((int)c, 0, Side - 2), i = r0 * Side + c0;
        float y = r - r0, x = c - c0;
        return (v[i] * (1 - x) + v[i + 1] * x) * (1 - y) + (v[i + Side] * (1 - x) + v[i + Side + 1] * x) * y;
    }

    /// <summary>How much higher a line has to be to stand as far off sloping ground as off level ground (at most 4 times).</summary>
    private float Steep(float r, float c)
    {
        float gr = Between(H, r - 1, c) - Between(H, r + 1, c), gc = Between(H, r, c - 1) - Between(H, r, c + 1);
        float s = MathF.Sqrt(1 + (gr * gr + gc * gc) / (4 * Cell * Cell));
        return float.IsNaN(s) ? 1 : Math.Min(4, s);
    }
}

/// <summary>Joins loose points into the most even triangles (Delaunay, one point at a time).</summary>
internal static class Triangles
{
    private struct Tri { public int A, B, C, Ab, Bc, Ca; public bool Gone; }   // corners in turn, and the triangle behind each side (-1 = none)

    public static List<(int A, int B)> Edges(List<(double X, double Y)> points)
    {
        int n = points.Count;
        var p = new (double X, double Y)[n + 3];
        double lx = double.MaxValue, ly = double.MaxValue, hx = double.MinValue, hy = double.MinValue;
        for (int i = 0; i < n; i++)
        {
            // Points of one ring lie on one circle, which has no single answer: nudge each by up to 1 cm.
            uint h = (uint)i * 2654435761u;
            p[i] = (points[i].X + (h & 0xFFFF) / 65535.0 * 0.01, points[i].Y + (h >> 16) / 65535.0 * 0.01);
            lx = Math.Min(lx, p[i].X); ly = Math.Min(ly, p[i].Y); hx = Math.Max(hx, p[i].X); hy = Math.Max(hy, p[i].Y);
        }
        double w = Math.Max(Math.Max(hx - lx, hy - ly), 1) * 50, mx = (lx + hx) / 2, my = (ly + hy) / 2;
        p[n] = (mx - w, my - w); p[n + 1] = (mx + w, my - w); p[n + 2] = (mx, my + w);
        var t = new List<Tri>(2 * n + 8) { new() { A = n, B = n + 1, C = n + 2, Ab = -1, Bc = -1, Ca = -1 } };
        int last = 0;
        var hole = new List<int>();
        var rim = new List<(int A, int B, int Behind)>();
        var from = new Dictionary<int, int>();
        for (int i = 0; i < n; i++)
        {
            int at = Find(i);
            if (at < 0)
                continue;
            hole.Clear(); rim.Clear(); from.Clear();
            hole.Add(at);
            Mark(at);
            for (int k = 0; k < hole.Count; k++)
            {
                Tri x = t[hole[k]];
                Look(x.A, x.B, x.Ab); Look(x.B, x.C, x.Bc); Look(x.C, x.A, x.Ca);
            }
            int first = t.Count;
            foreach (var (a, b, behind) in rim)
            {
                int me = t.Count;
                from[a] = me;
                t.Add(new Tri { A = a, B = b, C = i, Ab = behind, Bc = -1, Ca = -1 });
                if (behind >= 0)
                {
                    Tri o = t[behind];
                    if (o.A == b && o.B == a) o.Ab = me; else if (o.B == b && o.C == a) o.Bc = me; else o.Ca = me;
                    t[behind] = o;
                }
            }
            for (int k = first; k < t.Count; k++)
            {
                Tri x = t[k];
                if (!from.TryGetValue(x.B, out int next))
                    continue;
                x.Bc = next;
                t[k] = x;
                Tri o = t[next];
                o.Ca = k;
                t[next] = o;
            }
            last = t.Count - 1;

            void Look(int a, int b, int behind)
            {
                if (behind >= 0 && t[behind].Gone)
                    return;
                if (behind >= 0 && InCircle(t[behind], i)) { hole.Add(behind); Mark(behind); }
                else rim.Add((a, b, behind));
            }
        }
        var edges = new HashSet<(int, int)>();
        foreach (Tri x in t)
            if (!x.Gone) { Add(x.A, x.B); Add(x.B, x.C); Add(x.C, x.A); }
        return edges.ToList();

        void Add(int a, int b) { if (a < n && b < n) edges.Add((Math.Min(a, b), Math.Max(a, b))); }
        void Mark(int k) { Tri x = t[k]; x.Gone = true; t[k] = x; }
        double Turn(int a, int b, int c) => (p[b].X - p[a].X) * (p[c].Y - p[a].Y) - (p[b].Y - p[a].Y) * (p[c].X - p[a].X);

        int Find(int i)
        {
            int at = last;
            for (int go = 0; go < 4 * t.Count + 10; go++)
            {
                Tri x = t[at];
                int next = Turn(x.A, x.B, i) < 0 ? x.Ab : Turn(x.B, x.C, i) < 0 ? x.Bc : Turn(x.C, x.A, i) < 0 ? x.Ca : at;
                if (next == at || next < 0)
                    return next;
                at = next;
            }
            return -1;
        }

        bool InCircle(Tri x, int i)
        {
            double ax = p[x.A].X - p[i].X, ay = p[x.A].Y - p[i].Y, bx = p[x.B].X - p[i].X, by = p[x.B].Y - p[i].Y, cx = p[x.C].X - p[i].X, cy = p[x.C].Y - p[i].Y;
            return (ax * ax + ay * ay) * (bx * cy - cx * by) - (bx * bx + by * by) * (ax * cy - cx * ay) + (cx * cx + cy * cy) * (ax * by - bx * ay) > 0;
        }
    }
}
