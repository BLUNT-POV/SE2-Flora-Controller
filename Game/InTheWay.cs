using Keen.VRage.Library.Mathematics;
using SE2Core;
using Vector3 = Keen.VRage.Library.Mathematics.Vector3;
using Vector3D = Keen.VRage.Library.Mathematics.Vector3D;

namespace SE2FloraController.Game;

/// <summary>
/// What is in the way while a changed setting waits for Activate (user go 2026-12-22): a vehicle within 10 m of a
/// tree, rock or big boulder that would come back, and station (or Flora Controller) blocks that keep one away. The
/// terminal says so in red next to Activate (FloraPanel.ShowWarning); with Show Preview on they get a red outline in
/// the world (RangePreview.Draw), the nearest ones only. Solid flora only: grass under a base would mark all of it.
/// After Activate the blocks that still keep something away stay marked while Show Preview is on (user go 2026-12-22).
/// Looked at once a second (Clearing.Tick, right after Obstacles.Look); the sums run on a worker thread, on copies.
/// </summary>
internal static class InTheWay
{
    private const int MaxMarks = 30;   // user, 2026-12-22: around a big base everything would turn red

    /// <summary>One block to look at. Waits: its changed setting waits for Activate; else only what is kept away already.</summary>
    public sealed record Target(object Block, Zone Structure, ClearSettings Settings, bool Waits, bool Marks);

    /// <summary>Vehicle, Blocks: for the change that waits. Held: the other blocks with something kept away around them. Lines: point pairs to draw.</summary>
    public sealed record Result(bool Vehicle, bool Blocks, HashSet<object> Held, Vector3D[] Lines);

    private static volatile Result? _now;
    private static volatile Task? _work;
    private static int _round;          // a result of before a Clear is thrown away
    private static string _logged = "";

    /// <summary>Null: nothing to look at. Any thread.</summary>
    public static Result? Now => _now;

    /// <summary>No change waits at this block, but blocks around it keep flora away. Any thread.</summary>
    public static bool HeldAt(object? block) => block != null && _now is { } now && now.Held.Contains(block);

    public static void Clear()
    {
        Interlocked.Increment(ref _round);
        _now = null;
        _logged = "";
    }

    /// <summary>Engine thread.</summary>
    public static void Look(List<Target> targets, Vector3D? player)
    {
        if (targets.Count == 0)
        {
            if (_now != null || _work != null)
                Clear();
            return;
        }
        if (_work is { IsCompleted: false })
            return;
        var jobs = targets.Select(t => (Target: t, Plants: t.Waits ? GiveBack.SolidOf(t.Block) : new(), Waiting: GiveBack.WaitingAround(t.Structure),
            Items: Hooks.BoulderReturns.On ? BoulderReturn.WouldReturn(t.Block, t.Structure, t.Settings.Distance, t.Settings.Solid) : new())).ToList();
        int round = Volatile.Read(ref _round);
        Vector3D from = player ?? targets[0].Structure.BoundCenter;
        _work = Task.Run(() =>
        {
            try
            {
                bool vehicle = false, blocks = false;
                var heldAt = new HashSet<object>();
                var all = new List<(Vector3D At, Vector3D[] Lines)>();
                var text = new List<string>();
                foreach (var (t, plants, waiting, items) in jobs)
                {
                    ClearSettings settings = t.Settings;
                    bool Within(GiveBack.Spot spot, float metres) =>
                        t.Structure.MayTouch(spot.Center, spot.Half.Length() + metres) && t.Structure.Contains(spot.Center, spot.Half, metres);
                    bool Covered(GiveBack.Spot spot) => settings.Solid && settings.Distance > 0 && Within(spot, settings.Distance);
                    foreach (var (spot, column) in plants)
                        if (!Covered(spot) && !Clearing.OthersCover(t.Block, spot))
                            items.Add(column);
                    foreach (var (spot, column) in waiting)
                        if (Within(spot, ClearSettings.MaxDistance) && !Covered(spot))
                            items.Add(column);
                    var (near, held, boxes) = Obstacles.Check(items, vehicles: t.Waits);
                    if (t.Waits)
                        (vehicle, blocks) = (near.Count > 0, held > 0);
                    else if (held > 0)
                        heldAt.Add(t.Block);
                    if (t.Marks)
                        all.AddRange(boxes);
                    text.Add(t.Waits
                        ? $"{settings.Distance} m waits: {items.Count} trees, rocks and big boulders would come back; {held} kept away by blocks; vehicles near: {(near.Count == 0 ? "none" : string.Join(", ", near))}; {boxes.Count} to mark"
                        : $"{settings.Distance} m is active: {held} trees, rocks and big boulders kept away by blocks; {boxes.Count} to mark");
                }
                Vector3D[] lines = all.DistinctBy(b => b.At).OrderBy(b => (b.At - from).LengthSquared()).Take(MaxMarks).SelectMany(b => b.Lines).ToArray();
                if (round != Volatile.Read(ref _round))
                    return;
                _now = new Result(vehicle, blocks, heldAt, lines);
                string said = $"{string.Join(" | ", text)}; {lines.Length / 24} marked";
                if (said != _logged)
                    Log.Write($"In the way: {_logged = said}.");
            }
            catch (Exception ex)
            {
                if (_logged != ex.Message)
                    Log.Write($"In the way failed: {ex}");
                _logged = ex.Message;
            }
        });
    }
}
