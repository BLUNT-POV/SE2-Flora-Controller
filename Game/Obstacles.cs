using Keen.Game2.Simulation.WorldObjects.Characters;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2FloraController.Game;

/// <summary>
/// Where vehicles, structures and players are, looked up once a second on the engine thread. A save
/// tests the cleared plants against the last look, so a plant never comes back inside one of them.
/// </summary>
internal static class Obstacles
{
    private const float Margin = 2;          // metres of air around everything
    private const double Reach = 1000;       // grids farther than this from every cleared plant are skipped

    private static readonly Dictionary<Entity, (int Version, Zone.Cell[] Cells, Vector3 Center, float Radius)> _shapes = new();
    private static readonly Dictionary<Entity, Vector3D> _before = new();
    private static volatile Zone[] _now = [];

    public static void Reset() { _shapes.Clear(); _before.Clear(); _now = []; }

    public static bool At(GiveBack.Spot spot)
    {
        double radius = spot.Half.Length();
        foreach (Zone z in _now)
            if (z.MayTouch(spot.Center, radius) && z.Contains(spot.Center, spot.Half, z.Distance))
                return true;
        return false;
    }

    public static void Look(Session server)
    {
        if (!GiveBack.Bounds(out Vector3D low, out Vector3D high))
        {
            if (_now.Length > 0)
                Reset();
            return;
        }
        low -= new Vector3D(Reach, Reach, Reach);
        high += new Vector3D(Reach, Reach, Reach);
        bool Near(Vector3D p) => p.X > low.X && p.Y > low.Y && p.Z > low.Z && p.X < high.X && p.Y < high.Y && p.Z < high.Z;

        var found = new List<Zone>();
        var seen = new HashSet<Entity>();
        foreach (Entity e in server.GetEntitiesOfType<CubeGridComponent>())
        {
            if (e.TryGet<CubeGridComponent>() is not { } grid)
                continue;
            WorldTransform at = grid.GetWorldTransform(Vector3I.Zero);
            if (!Near(at.Position))
                continue;
            int version = (int)grid.CubeBlockStorage.Version;
            if (!_shapes.TryGetValue(e, out var shape) || shape.Version != version)
            {
                var blocks = new List<(Vector3, Vector3)>();
                foreach (CubeBlockComponent? b in grid.CubeBlockStorage.GetAllCubeBlocks())
                    if (b != null)
                        blocks.Add(Clearing.Metres(b));
                Zone.Cell[] cells = blocks.Count == 0 ? [] : Zone.Cover(blocks);
                Vector3 a = new(float.MaxValue), z = new(float.MinValue);
                foreach (Zone.Cell c in cells) { a = Vector3.Min(a, c.Center - c.Half); z = Vector3.Max(z, c.Center + c.Half); }
                _shapes[e] = shape = (version, cells, cells.Length == 0 ? Vector3.Zero : (a + z) * 0.5f, cells.Length == 0 ? 0 : ((z - a) * 0.5f).Length());
            }
            if (shape.Cells.Length > 0)
                Add(e, at, shape.Cells, shape.Center, shape.Radius);
        }
        foreach (Entity e in server.GetEntitiesOfType<CharacterComponent>())
            if (e.TryGet<WorldTransformComponent>() is { } transform && Near(transform.WorldTransform.Position))
                Add(e, transform.WorldTransform, [new Zone.Cell(new Vector3(0, 1, 0), new Vector3(0.5f, 1, 0.5f))], new Vector3(0, 1, 0), 1.3f);

        _now = found.ToArray();
        foreach (Entity gone in _before.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            _before.Remove(gone);
            _shapes.Remove(gone);
        }

        void Add(Entity e, WorldTransform at, Zone.Cell[] cells, Vector3 center, float radius)
        {
            seen.Add(e);
            // Something on the move may be a little further on when the save comes.
            float moved = _before.TryGetValue(e, out Vector3D last) ? (float)(at.Position - last).Length() : 0;
            _before[e] = at.Position;
            float distance = Margin + Math.Min(moved * 1.5f, 500);
            found.Add(new Zone
            {
                Origin = at.Position,
                Inverse = Quaternion.Inverse(at.Orientation),
                Cells = cells,
                Distance = distance,
                Solid = true,
                Soft = true,
                BoundCenter = at.Position + (Vector3D)(at.Orientation * center),
                BoundRadius = radius + distance,
            });
        }
    }
}
