using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Physicss;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Physics.Data;
using SE2Core;

namespace SE2FloraController.Game;

/// <summary>
/// What may hold a cleared item back (return rules agreed 2026-12-22). Looked up once a second on the
/// engine thread, only around the cleared items (and players just after loading):
/// - a station (grid built fixed in place) holds an item back while one of its blocks is inside the item's column, 0 m gap,
///   but only while a Flora Controller stands on it that was not undone (user go 2026-12-24: block gone or Undo pressed =
///   the flora comes back inside the building too). A Flora Controller block itself always does, on anything;
/// - vehicles (every other grid, locked by landing gear or not) hold nothing back on Activate: they only
///   give a warning before it when within 10 m of a returning solid item (Game\InTheWay.cs). At a save,
///   for what comes back on the next load, one inside the column does hold it (user go 2026-12-24);
/// - players never hold anything.
/// A save tests the items against the last look.
/// </summary>
internal static class Obstacles
{
    /// <summary>Metres looked at around each item; also the vehicle warning distance.</summary>
    public const float Near = 10;

    /// <summary>Where an item stands, upright: ground point, up (away from the planet), footprint radius, height.</summary>
    public readonly record struct Column(Vector3D Base, Vector3 Up, float Radius, float Height)
    {
        public Vector3D Top => Base + (Vector3D)(Up * Height);
        public Vector3D Middle => Base + (Vector3D)(Up * (Height * 0.5f));
        public double Bound => Math.Sqrt(Radius * Radius + Height * Height * 0.25);

        /// <summary>
        /// Column from world boxes: footprint from <paramref name="foot"/>, ground to top from <paramref name="whole"/>.
        /// </summary>
        public static Column From(BoundingBoxD foot, BoundingBoxD whole, Vector3D planetCenter)
        {
            Vector3D c = foot.Center;
            Vector3 up = (Vector3)Vector3D.Normalize(c - planetCenter);
            double low = double.MaxValue, high = double.MinValue, side = 0;
            for (int i = 0; i < 8; i++)
            {
                Vector3D w = Corner(whole, i) - c;
                double h = Vector3D.Dot(w, (Vector3D)up);
                low = Math.Min(low, h);
                high = Math.Max(high, h);
                Vector3D f = Corner(foot, i) - c;
                side = Math.Max(side, (f - (Vector3D)up * Vector3D.Dot(f, (Vector3D)up)).Length());
            }
            // The box corner is ~1.4x the half width of a square footprint.
            float radius = Math.Max(0.1f, (float)(side / Math.Sqrt(2)));
            return new Column(c + (Vector3D)up * low, up, radius, (float)Math.Max(0.1, high - low));
        }

        private static Vector3D Corner(BoundingBoxD b, int i) => new(
            (i & 1) == 0 ? b.Min.X : b.Max.X, (i & 2) == 0 ? b.Min.Y : b.Max.Y, (i & 4) == 0 ? b.Min.Z : b.Max.Z);
    }

    public enum Kind { Station, FloraBlock, Vehicle }

    private sealed class Thing
    {
        public required Kind Kind;
        public required bool Holds;                 // keeps an item away for good; vehicles only at a save or an Undo
        public required string Name;
        public required Vector3D Origin;            // grid position, world
        public required Quaternion Inverse;         // world directions -> grid directions
        public required (Vector3 Min, Vector3 Max)[] Boxes;   // grid space, metres
        public required Vector3D BoundCenter;
        public required double BoundRadius;
    }

    private static readonly Dictionary<Entity, (int Version, (Vector3, Vector3)[] Boxes, Vector3 Center, float Radius)> _shapes = new();
    private static volatile Thing[] _now = [];

    /// <summary>The previewed block the last look reached all around, or null: big boulders wait for it (Game\BoulderReturn.cs).</summary>
    public static volatile object? LookedFor;

    public static void Reset() { _shapes.Clear(); _now = []; LookedFor = null; }

    /// <summary>The station or Flora Controller block inside the item's column, or null. Any thread.</summary>
    public static string? HeldBy(Column c)
    {
        foreach (Thing t in _now)
            if (t.Holds && Touches(t, c, 0))
                return t.Name;
        return null;
    }

    /// <summary>Any station or Flora Controller block inside the item's column, guarding or not. Any thread.</summary>
    public static string? InsideOf(Column c)
    {
        foreach (Thing t in _now)
            if (t.Kind != Kind.Vehicle && Touches(t, c, 0))
                return t.Name;
        return null;
    }

    /// <summary>A vehicle within 10 m of the item's column, or null. Any thread.</summary>
    public static string? VehicleNear(Column c) => Vehicle(c, Near);

    /// <summary>A vehicle inside the item's column, or null. Any thread.</summary>
    public static string? VehicleIn(Column c) => Vehicle(c, 0);

    private static string? Vehicle(Column c, float gap)
    {
        foreach (Thing t in _now)
            if (t.Kind == Kind.Vehicle && Touches(t, c, gap))
                return t.Name;
        return null;
    }

    /// <summary>Is the point inside (or within <paramref name="gap"/> of) any grid block? Any thread.</summary>
    public static bool InAnyGrid(Vector3D p, float gap)
    {
        foreach (Thing t in _now)
        {
            if ((p - t.BoundCenter).LengthSquared() > (t.BoundRadius + gap) * (t.BoundRadius + gap))
                continue;
            Vector3 g = t.Inverse * (Vector3)(p - t.Origin);
            foreach (var (min, max) in t.Boxes)
                if (BoxDistance(g, min, max) <= gap)
                    return true;
        }
        return false;
    }

    /// <summary>Is the character (feet at <paramref name="feet"/>) inside the column?</summary>
    public static bool Inside(Column c, Vector3D feet)
    {
        for (float h = 0.3f; h <= 1.6f; h += 0.4f)
            if (AxisDistance(c, feet + (Vector3D)(c.Up * h)) <= c.Radius + 0.35)
                return true;
        return false;
    }

    /// <summary>Metres from a point to the column's axis, 0 inside the height; the ends count as far.</summary>
    private static double AxisDistance(Column c, Vector3D p)
    {
        double along = Vector3D.Dot(p - c.Base, (Vector3D)c.Up);
        if (along < 0 || along > c.Height)
            return double.MaxValue;
        return (p - (c.Base + (Vector3D)c.Up * along)).Length();
    }

    private static bool Touches(Thing t, Column c, float gap) => Touched(t, c, gap, 0) >= 0;

    /// <summary>
    /// Which vehicles are near these items, how many items are kept away by blocks, and an outline (12 lines) of each
    /// such vehicle as a whole and of each block in the way. Any thread.
    /// </summary>
    /// <param name="vehicles">False: only the blocks that keep something away.</param>
    public static (HashSet<string> Near, int Held, List<(Vector3D At, Vector3D[] Lines)> Boxes) Check(List<Column> items, bool vehicles)
    {
        Thing[] things = _now;
        var near = new HashSet<string>();
        int heldItems = 0;
        var marked = new HashSet<(Thing, int)>();
        var boxes = new List<(Vector3D, Vector3D[])>();
        foreach (Column c in items)
        {
            bool held = false;
            foreach (Thing t in things)
            {
                if (!t.Holds)
                    continue;
                for (int i = Touched(t, c, 0, 0); i >= 0; i = Touched(t, c, 0, i + 1))
                {
                    held = true;
                    if (marked.Add((t, i)))
                        boxes.Add(Outline(t, t.Boxes[i].Min, t.Boxes[i].Max));
                }
            }
            if (held)
            {
                heldItems++;
                continue;   // it does not come back: no danger to a vehicle
            }
            if (!vehicles)
                continue;
            foreach (Thing t in things)
                if (t.Kind == Kind.Vehicle && !marked.Contains((t, -1)) && Touches(t, c, Near))
                {
                    marked.Add((t, -1));
                    near.Add(t.Name);
                    Vector3 min = new(float.MaxValue), max = new(float.MinValue);
                    foreach (var (a, b) in t.Boxes) { min = Vector3.Min(min, a); max = Vector3.Max(max, b); }
                    boxes.Add(Outline(t, min, max));
                }
        }
        return (near, heldItems, boxes);
    }

    private static (Vector3D At, Vector3D[] Lines) Outline(Thing t, Vector3 min, Vector3 max)
    {
        Quaternion turn = Quaternion.Inverse(t.Inverse);
        min -= new Vector3(0.05f);   // just outside its faces
        max += new Vector3(0.05f);
        Vector3D Corner(int i) => t.Origin + (Vector3D)(turn * new Vector3((i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z));
        var lines = new List<Vector3D>(24);
        for (int i = 0; i < 8; i++)
            for (int bit = 1; bit <= 4; bit <<= 1)
                if ((i & bit) == 0) { lines.Add(Corner(i)); lines.Add(Corner(i | bit)); }
        return (t.Origin + (Vector3D)(turn * ((min + max) * 0.5f)), lines.ToArray());
    }

    /// <summary>The first box, from this one on, inside the column (or within gap metres of it); -1: none.</summary>
    private static int Touched(Thing t, Column c, float gap, int from)
    {
        double reach = t.BoundRadius + c.Bound + gap;
        if ((c.Middle - t.BoundCenter).LengthSquared() > reach * reach)
            return -1;
        Vector3 a = t.Inverse * (Vector3)(c.Base - t.Origin), b = t.Inverse * (Vector3)(c.Top - t.Origin);
        float r = c.Radius + gap;
        Vector3 lo = Vector3.Min(a, b) - new Vector3(r), hi = Vector3.Max(a, b) + new Vector3(r);
        float length = (b - a).Length();
        float step = Math.Clamp(c.Radius, 0.25f, 1f);
        int n = Math.Min(200, (int)MathF.Ceiling(length / step));
        for (int k = from; k < t.Boxes.Length; k++)
        {
            var (min, max) = t.Boxes[k];
            if (max.X < lo.X || max.Y < lo.Y || max.Z < lo.Z || min.X > hi.X || min.Y > hi.Y || min.Z > hi.Z)
                continue;
            for (int i = 0; i <= n; i++)
                if (BoxDistance(n == 0 ? a : Vector3.Lerp(a, b, (float)i / n), min, max) <= r)
                    return k;
        }
        return -1;
    }

    private static float BoxDistance(Vector3 p, Vector3 min, Vector3 max)
    {
        float dx = MathF.Max(0, MathF.Max(min.X - p.X, p.X - max.X));
        float dy = MathF.Max(0, MathF.Max(min.Y - p.Y, p.Y - max.Y));
        float dz = MathF.Max(0, MathF.Max(min.Z - p.Z, p.Z - max.Z));
        return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <param name="floraBlocks">Every Flora Controller in the world, on or off, station or vehicle.</param>
    /// <param name="people">Players to look around too (just after loading); may be empty.</param>
    public static void Look(Session server, IEnumerable<FunctionalBlockComponent> floraBlocks, IReadOnlyList<Vector3D> people)
    {
        bool any = GiveBack.Bounds(out Vector3D low, out Vector3D high);
        foreach (Vector3D p in people)
        {
            low = any ? Vector3D.Min(low, p) : p;
            high = any ? Vector3D.Max(high, p) : p;
            any = true;
        }
        if (!any)
        {
            if (_now.Length > 0)
                Reset();
            return;
        }
        // The tallest trees are well under 60 m: an item's column reaches at most that far from its middle.
        double pad = Near + 60;
        low -= new Vector3D(pad, pad, pad);
        high += new Vector3D(pad, pad, pad);
        bool Close(Vector3D c, double radius) =>
            c.X + radius > low.X && c.Y + radius > low.Y && c.Z + radius > low.Z && c.X - radius < high.X && c.Y - radius < high.Y && c.Z - radius < high.Z;

        var guarded = new HashSet<Entity>();   // structures with a Flora Controller that was not undone
        foreach (FunctionalBlockComponent block in floraBlocks)
            if (!Clearing.IsUndone(block) && block.Entity.TryGet<CubeBlockComponent>()?.Grid is { } on)
                guarded.Add(on.Entity);
        var found = new List<Thing>();
        var seen = new HashSet<Entity>();
        foreach (Entity e in server.GetEntitiesOfType<CubeGridComponent>())
        {
            if (e.TryGet<CubeGridComponent>() is not { } grid)
                continue;
            seen.Add(e);
            WorldTransform at = grid.GetWorldTransform(Vector3I.Zero);
            if (!Close(at.Position, 250))   // quick skip before reading its blocks; no grid is that big
                continue;
            int version = (int)grid.CubeBlockStorage.Version;
            if (!_shapes.TryGetValue(e, out var shape) || shape.Version != version)
            {
                var boxes = new List<(Vector3, Vector3)>();
                foreach (CubeBlockComponent? b in grid.CubeBlockStorage.GetAllCubeBlocks())
                    if (b != null)
                        boxes.Add(Clearing.Metres(b));
                Vector3 a = new(float.MaxValue), z = new(float.MinValue);
                foreach (var (min, max) in boxes) { a = Vector3.Min(a, min); z = Vector3.Max(z, max); }
                _shapes[e] = shape = (version, boxes.ToArray(), boxes.Count == 0 ? Vector3.Zero : (a + z) * 0.5f, boxes.Count == 0 ? 0 : ((z - a) * 0.5f).Length());
            }
            if (shape.Boxes.Length == 0)
                continue;
            Vector3D center = at.Position + (Vector3D)(at.Orientation * shape.Center);
            if (!Close(center, shape.Radius))
                continue;
            bool station = e.TryGet<GridPhysicsComponent>()?.GridMotionType == BodyArgs.Motion.Static;
            found.Add(new Thing
            {
                Kind = station ? Kind.Station : Kind.Vehicle,
                Holds = station && guarded.Contains(e),
                Name = $"{(station ? "station" : "vehicle")} '{grid.DisplayName}'",
                Origin = at.Position,
                Inverse = Quaternion.Inverse(at.Orientation),
                Boxes = shape.Boxes,
                BoundCenter = center,
                BoundRadius = shape.Radius,
            });
        }
        // A Flora Controller holds back what is under it on any grid; a guarded station already does.
        foreach (FunctionalBlockComponent block in floraBlocks)
        {
            if (block.Entity.TryGet<CubeBlockComponent>() is not { } cube || cube.Grid is not { } grid
                || guarded.Contains(grid.Entity) && grid.Entity.TryGet<GridPhysicsComponent>()?.GridMotionType == BodyArgs.Motion.Static)
                continue;
            var (min, max) = Clearing.Metres(cube);
            WorldTransform at = grid.GetWorldTransform(Vector3I.Zero);
            Vector3D center = at.Position + (Vector3D)(at.Orientation * ((min + max) * 0.5f));
            float radius = ((max - min) * 0.5f).Length();
            if (!Close(center, radius))
                continue;
            found.Add(new Thing
            {
                Kind = Kind.FloraBlock,
                Holds = true,
                Name = $"Flora Controller on '{grid.DisplayName}'",
                Origin = at.Position,
                Inverse = Quaternion.Inverse(at.Orientation),
                Boxes = [(min, max)],
                BoundCenter = center,
                BoundRadius = radius,
            });
        }
        _now = found.ToArray();
        if (_shapes.Count > seen.Count)
            foreach (Entity gone in _shapes.Keys.Where(k => !seen.Contains(k)).ToList())
                _shapes.Remove(gone);
    }
}
