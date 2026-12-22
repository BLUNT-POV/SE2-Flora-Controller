using System.Reflection;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Voxels.Components;
using Keen.VRage.Voxels.Components.Flora;
using Keen.VRage.Voxels.Storage.Planet.PlanetEnvironment;
using SE2Core;

namespace SE2FloraController.Game;

/// <summary>
/// The undo. Every plant a Flora Controller clears is listed here and kept out of the game's
/// "destroyed" list whenever the world is saved. So a loaded world has all of them standing, and
/// each block clears again what it still covers; whatever it no longer covers (smaller range, Off,
/// block gone) is simply back. Plants destroyed by anyone else stay on the game's list.
/// A plant held back (a station block or a Flora Controller block inside its column, 0 m gap) waits: it
/// stays on the game's list, next to a marker that says it is ours, and goes back at the first save that
/// finds its column free. Vehicles and players never hold anything back (rules agreed 2026-12-22).
/// Every plant is on the list of one block: the one that covers it. A block that no longer covers it
/// keeps it as "coming back"; when the block is gone, the plant is on nobody's list and simply returns.
/// The running world is left alone: changing it live would leave trees that are solid but invisible.
/// </summary>
internal static class GiveBack
{
    internal static FieldInfo? DestroyedItems, DeletedEntities;

    /// <summary>Where a cleared plant stood, to see whether a zone still covers it.</summary>
    public readonly record struct Spot(Vector3D Center, Vector3 Half, bool Solid);

    private sealed class Plant
    {
        public required Spot Spot;
        public required Obstacles.Column Column;
        public object? Block;      // whose list it is on; null: no block's (that block is gone, or it waited through a reload)
        public bool Covered;
    }

    /// <summary>One block's list: plants it keeps away, and plants it let go that come back on the next load.</summary>
    public readonly record struct Counts(int Cleared, int Returning);

    /// <summary>
    /// The marker of a waiting plant: the same sector with a negative number. The game counts its
    /// plants from 0, so a marker never matches one; it only travels along in the saved list.
    /// </summary>
    private static FloraItemId Marker(FloraItemId id) => id with { ItemId = (short)~id.ItemId };

    public static bool Waits(PlanetFloraServerComponent flora, FloraItemId id) => flora.DestroyedFloraItems.Contains(Marker(id));

    public static int CountWaiting(PlanetFloraServerComponent flora)
    {
        int n = 0;
        foreach (FloraItemId id in flora.DestroyedFloraItems)
            if (id.ItemId < 0)
                n++;
        return n;
    }

    private static Vector3D _low, _high;
    private static bool _any;

    /// <summary>The box around every cleared plant.</summary>
    public static bool Bounds(out Vector3D low, out Vector3D high)
    {
        lock (_lock) { low = _low; high = _high; return _any; }
    }

    private sealed class Boulder
    {
        public required PlanetEnvironmentServerComponent Environment;
        public required object Id;
        public required Vector3D Center;
        public required Obstacles.Column Column;
        public required bool Return;
    }

    /// <summary>Big boulders a save let come back, for moving players out of them after loading. Kept across loads.</summary>
    private static readonly HashSet<object> _returnedBoulders = new();

    public static bool BoulderCameBack(object id)
    {
        lock (_lock) return _returnedBoulders.Contains(id);
    }

    private static readonly object _lock = new();   // saving may run on another thread
    private static readonly Dictionary<PlanetFloraServerComponent, Dictionary<FloraItemId, Plant>> _plants = new();
    private static readonly Dictionary<object, Counts> _counts = new();
    private static readonly List<Boulder> _boulders = new();

    public static Counts CountsOf(object block)
    {
        lock (_lock) return _counts.GetValueOrDefault(block);
    }

    /// <summary>Cleared plants on no block's list.</summary>
    public static int Ownerless { get; private set; }

    /// <summary>Only when another world starts: the old one may still be saving while it closes.</summary>
    public static void Reset()
    {
        lock (_lock) { _plants.Clear(); _boulders.Clear(); _counts.Clear(); Ownerless = 0; _any = false; Obstacles.Reset(); }
    }

    public static bool Has(PlanetFloraServerComponent flora, FloraItemId id)
    {
        lock (_lock) return _plants.TryGetValue(flora, out var list) && list.ContainsKey(id);
    }

    /// <summary>For the live preview: is this plant on a list (any planet), and whose. Any thread.</summary>
    public static bool Find(FloraItemId id, out Spot spot, out object? block)
    {
        lock (_lock)
            foreach (var list in _plants.Values)
                if (list.TryGetValue(id, out Plant? p))
                {
                    (spot, block) = (p.Spot, p.Block);
                    return true;
                }
        (spot, block) = (default, null);
        return false;
    }

    /// <param name="block">The block that cleared it; null for a plant that waited through a reload (the next ZonesChanged finds its block).</param>
    public static void Add(PlanetFloraServerComponent flora, FloraItemId id, Spot spot, Obstacles.Column column, object? block)
    {
        lock (_lock)
        {
            if (!_plants.TryGetValue(flora, out var list))
                _plants[flora] = list = new();
            if (list.TryGetValue(id, out Plant? before))
                Count(before, -1);
            Count(list[id] = new Plant { Spot = spot, Column = column, Block = block, Covered = block != null }, 1);
            Grow(spot.Center);
        }
    }

    private static void Grow(Vector3D p)
    {
        _low = _any ? Vector3D.Min(_low, p) : p;
        _high = _any ? Vector3D.Max(_high, p) : p;
        _any = true;
    }

    private static void Count(Plant p, int n)
    {
        if (p.Block == null)
        {
            Ownerless += n;
            return;
        }
        Counts c = _counts.GetValueOrDefault(p.Block);
        _counts[p.Block] = p.Covered ? c with { Cleared = c.Cleared + n } : c with { Returning = c.Returning + n };
    }

    public static void BoulderRemoved(PlanetEnvironmentServerComponent environment, object id, Vector3D center, Obstacles.Column column)
    {
        lock (_lock)
        {
            _boulders.Add(new Boulder { Environment = environment, Id = id, Center = center, Column = column, Return = false });
            _returnedBoulders.Remove(id);
            Grow(center);
        }
    }

    private static string Where(Obstacles.Column c) => $"({c.Base.X:F0}, {c.Base.Y:F0}, {c.Base.Z:F0})";

    /// <summary>
    /// After Activate (engine thread): is a vehicle within 10 m of a solid item (tree, rock, big boulder) that
    /// comes back on the next load? Then the toast text, else null. Soft flora never toasts.
    /// </summary>
    public static string? VehicleCheck()
    {
        lock (_lock)
        {
            foreach (var list in _plants.Values)
                foreach (Plant p in list.Values)
                    if (!p.Covered && p.Spot.Solid && Obstacles.HeldBy(p.Column) == null && Obstacles.VehicleNear(p.Column) is { } v)
                        return Toast(v, $"solid plant at {Where(p.Column)}");
            foreach (Boulder b in _boulders)
                if (b.Return && Obstacles.HeldBy(b.Column) == null && Obstacles.VehicleNear(b.Column) is { } v)
                    return Toast(v, $"big boulder at {Where(b.Column)}");
            Log.Write("Activate: no vehicle within 10 m of a returning solid item, no toast.");
            return null;
        }

        static string Toast(string vehicle, string what)
        {
            Log.Write($"Activate: toast, {vehicle} is within 10 m of a returning {what}.");
            return "Vehicle in the area: move it out before saving.";
        }
    }

    /// <summary>
    /// The zones changed: puts every plant on the right list. It stays with its block while that covers it,
    /// else it moves to another block that does, else it comes back. Big boulders, unlike plants, stay deleted while a block covers them: on a
    /// load they would stand in whatever was built or parked there.
    /// </summary>
    /// <param name="covers">Does this block cover the spot?</param>
    /// <param name="active">The blocks that are clearing now.</param>
    /// <param name="exists">Is this block still in the world, switched on or not?</param>
    public static void ZonesChanged(Func<object, Spot, bool> covers, IReadOnlyList<object> active, Func<object, bool> exists, Func<Vector3D, bool> boulderCovered)
    {
        lock (_lock)
        {
            _counts.Clear();
            Ownerless = 0;
            foreach (var list in _plants.Values)
                foreach (Plant p in list.Values)
                {
                    object? block = p.Block != null && covers(p.Block, p.Spot) ? p.Block : active.FirstOrDefault(b => covers(b, p.Spot));
                    p.Covered = block != null;
                    p.Block = block ?? (p.Block != null && exists(p.Block) ? p.Block : null);
                    Count(p, 1);
                }
            foreach (Boulder b in _boulders)
                b.Return = !boulderCovered(b.Center);
        }
    }

    /// <summary>
    /// Live preview step 2: takes off the lists every plant no block covers now and nothing holds back (no station
    /// or Flora Controller block inside its column). The caller brings them back live; they are no longer ours.
    /// </summary>
    public static List<(PlanetFloraServerComponent Flora, FloraItemId Id)> TakeReturning()
    {
        var back = new List<(PlanetFloraServerComponent, FloraItemId)>();
        lock (_lock)
            foreach (var (flora, list) in _plants)
            {
                foreach (var (id, p) in list)
                    if (!p.Covered && Obstacles.HeldBy(p.Column) == null)
                        back.Add((flora, id));
                foreach (var (f, id) in back)
                    if (ReferenceEquals(f, flora) && list.Remove(id, out Plant? p))
                        Count(p, -1);
            }
        return back;
    }

    /// <summary>The waiting marker goes too when a plant comes back live.</summary>
    public static void Unmark(PlanetFloraServerComponent flora, FloraItemId id) => flora.DestroyedFloraItems.Remove(Marker(id));

    /// <summary>Harmony postfix: the game has just listed the destroyed flora for a save.</summary>
    public static void SaveFloraPostfix(PlanetFloraServerComponent __instance, PlanetFloraServerComponentObjectBuilder ob)
    {
        lock (_lock)
        {
            if (!_plants.TryGetValue(__instance, out var list) || list.Count == 0 || DestroyedItems!.GetValue(ob) is not HashSet<FloraItemId> saved)
                return;
            int waiting = 0, under = 0;
            var held = new Dictionary<string, int>();
            foreach (var (id, plant) in list)
                if (Obstacles.HeldBy(plant.Column) is { } holder)
                {
                    saved.Add(id);
                    saved.Add(Marker(id));
                    held[holder] = held.GetValueOrDefault(holder) + 1;
                    if (plant.Covered)
                        under++;   // a block clears it anyway
                    else if (++waiting <= 10)
                        Log.Write($"  Waits: {(plant.Spot.Solid ? "solid" : "soft")} plant at {Where(plant.Column)} ({plant.Column.Height:F0} m tall), held by {holder} inside its column.");
                }
                else
                {
                    saved.Remove(id);
                    saved.Remove(Marker(id));
                }
            Log.Write($"World saved: {list.Count} plants cleared by a block ({list.Values.Count(p => !p.Covered)} covered by no block now): {list.Count - waiting - under} left off the destroyed list, {waiting} wait (no block clears them; a station or Flora Controller block is inside their column), {under} held under a block that clears them anyway. Others on the list: {saved.Count(i => i.ItemId >= 0) - waiting - under}.");
            if (held.Count > 0)
                Log.Write("  Held back by: " + string.Join("; ", held.Select(h => $"{h.Key} ({h.Value})")) + ".");
        }
    }

    /// <summary>Harmony postfix: the same for the big boulders.</summary>
    public static void SaveBouldersPostfix(PlanetEnvironmentServerComponent __instance, PlanetEnvironmentServerComponentObjectBuilder ob)
    {
        lock (_lock)
        {
            if (DeletedEntities!.GetValue(ob) is not HashSet<PlanetEntityId> saved)
                return;
            int n = 0, kept = 0;
            foreach (Boulder b in _boulders)
            {
                if (!b.Return || !ReferenceEquals(b.Environment, __instance))
                    continue;
                if (Obstacles.HeldBy(b.Column) is { } holder)
                {
                    saved.Add((PlanetEntityId)b.Id);
                    _returnedBoulders.Remove(b.Id);
                    kept++;
                    Log.Write($"  Big boulder at {Where(b.Column)} stays deleted: {holder} is inside its column.");
                }
                else if (saved.Remove((PlanetEntityId)b.Id))
                {
                    _returnedBoulders.Add(b.Id);
                    n++;
                }
            }
            if (n > 0 || kept > 0)
                Log.Write($"World saved: {n} big boulders left off the deleted list, {kept} held back.");
        }
    }
}
