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
/// A plant whose spot is taken (vehicle, structure, player) waits: it stays on the game's list, next
/// to a marker that says it is ours, and goes back at the first save that finds the spot free.
/// The running world is left alone: changing it live would leave trees that are solid but invisible.
/// </summary>
internal static class GiveBack
{
    internal static FieldInfo? DestroyedItems, DeletedEntities;

    /// <summary>Where a cleared plant stood, to see whether a zone still covers it.</summary>
    public readonly record struct Spot(Vector3D Center, Vector3 Half, bool Solid);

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
        public required bool Return;
    }

    private static readonly object _lock = new();   // saving may run on another thread
    private static readonly Dictionary<PlanetFloraServerComponent, Dictionary<FloraItemId, Spot>> _plants = new();
    private static readonly List<Boulder> _boulders = new();

    /// <summary>How many cleared plants no block covers any more.</summary>
    public static int Returning { get; private set; }

    /// <summary>Only when another world starts: the old one may still be saving while it closes.</summary>
    public static void Reset()
    {
        lock (_lock) { _plants.Clear(); _boulders.Clear(); Returning = 0; _any = false; Obstacles.Reset(); }
    }

    public static bool Has(PlanetFloraServerComponent flora, FloraItemId id)
    {
        lock (_lock) return _plants.TryGetValue(flora, out var list) && list.ContainsKey(id);
    }

    public static void Add(PlanetFloraServerComponent flora, FloraItemId id, Spot spot)
    {
        lock (_lock)
        {
            if (!_plants.TryGetValue(flora, out var list))
                _plants[flora] = list = new();
            list[id] = spot;
            _low = _any ? Vector3D.Min(_low, spot.Center) : spot.Center;
            _high = _any ? Vector3D.Max(_high, spot.Center) : spot.Center;
            _any = true;
        }
    }

    public static void BoulderRemoved(PlanetEnvironmentServerComponent environment, object id, Vector3D center)
    {
        lock (_lock) _boulders.Add(new Boulder { Environment = environment, Id = id, Center = center, Return = false });
    }

    /// <summary>
    /// The zones changed. Big boulders, unlike plants, stay deleted while a block covers them: on a
    /// load they would stand in whatever was built or parked there.
    /// </summary>
    public static void ZonesChanged(Func<Spot, bool> plantCovered, Func<Vector3D, bool> boulderCovered)
    {
        lock (_lock)
        {
            Returning = _plants.Values.Sum(list => list.Values.Count(s => !plantCovered(s)));
            foreach (Boulder b in _boulders)
                b.Return = !boulderCovered(b.Center);
        }
    }

    /// <summary>Harmony postfix: the game has just listed the destroyed flora for a save.</summary>
    public static void SaveFloraPostfix(PlanetFloraServerComponent __instance, PlanetFloraServerComponentObjectBuilder ob)
    {
        lock (_lock)
        {
            if (!_plants.TryGetValue(__instance, out var list) || list.Count == 0 || DestroyedItems!.GetValue(ob) is not HashSet<FloraItemId> saved)
                return;
            int waiting = 0;
            foreach (var (id, spot) in list)
                if (Obstacles.At(spot))
                {
                    saved.Add(id);
                    saved.Add(Marker(id));
                    waiting++;
                }
                else
                {
                    saved.Remove(id);
                    saved.Remove(Marker(id));
                }
            Log.Write($"World saved: {list.Count} plants cleared by a block ({Returning} covered by no block now): {list.Count - waiting} left off the destroyed list, {waiting} wait because something stands there. Others on the list: {saved.Count(i => i.ItemId >= 0) - waiting}.");
        }
    }

    /// <summary>Harmony postfix: the same for the big boulders.</summary>
    public static void SaveBouldersPostfix(PlanetEnvironmentServerComponent __instance, PlanetEnvironmentServerComponentObjectBuilder ob)
    {
        lock (_lock)
        {
            if (DeletedEntities!.GetValue(ob) is not HashSet<PlanetEntityId> saved)
                return;
            int n = 0;
            foreach (Boulder b in _boulders)
                if (b.Return && ReferenceEquals(b.Environment, __instance) && saved.Remove((PlanetEntityId)b.Id))
                    n++;
            if (n > 0)
                Log.Write($"World saved: {n} big boulders left off the deleted list.");
        }
    }
}
