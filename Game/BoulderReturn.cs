using System.Collections;
using System.Reflection;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.ObjectBuilders;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Voxels.Components;
using Keen.VRage.Voxels.Storage.Planet.PlanetEnvironment;
using SE2Core;
using Vector3 = Keen.VRage.Library.Mathematics.Vector3;
using Vector3D = Keen.VRage.Library.Mathematics.Vector3D;

namespace SE2FloraController.Game;

/// <summary>
/// Deleted big boulders come back live (user go 2026-12-22, second version). Who deleted a boulder is not saved
/// anywhere, so nobody asks: while a preview waits, any deleted big boulder whose middle is within the block's
/// maximum range (125 m) comes back when neither the preview ring nor another block covers it and nothing stands
/// in its column. It goes again when the preview ends; Activate brings it back for real. (Also one that was dug
/// away by hand: the game's list does not say who did it. The user knows.)
/// The game's own way, server world only (this PC gets the boulder by replication): back = its id off the
/// deleted list + PlanetEnvironmentComponent.AddToHierarchy with its recipe (EntityObjectBuilder), as when its
/// sector loads; gone = the game's delete handler, as Clearing.RemoveBoulders. Recipes are kept when we clear a
/// boulder (GiveBack) or when the game skips a deleted one as its sector loads (SpawnPrefix).
/// </summary>
internal static class BoulderReturn
{
    internal static FieldInfo? EntityOb, EntitiesById, Sectors, SectorStorage, ManualStorage, DeletedSet, SectorOwnStorage, ObParentPlanet;
    internal static MethodInfo? AddToHierarchy, PotentialId, IsDeleted;
    internal static PropertyInfo? Spawner;

    /// <summary>Two planets can use the same id, so a boulder is its planet's environment + its id.</summary>
    private readonly record struct Key(PlanetEnvironmentServerComponent Environment, PlanetEntityId Id);

    private sealed record Rock(Key Key, EntityObjectBuilder? Recipe, Vector3D Center, float Size);

    private static readonly object _lock = new();   // sectors may load, and saving may run, on another thread
    private static readonly Dictionary<Key, Rock> _seen = new();   // deleted before their sector loaded
    private static readonly HashSet<Key> _live = new();            // standing in the preview now
    private static readonly HashSet<Key> _failed = new();          // not tried again until the preview changes
    private static long _stepMs;
    private static (object? Block, float Distance, bool Solid) _last;

    public static bool IsLive(PlanetEntityId id)
    {
        lock (_lock)
        {
            foreach (Key k in _live)
                if (k.Id == id)
                    return true;
            return false;
        }
    }

    /// <summary>Boulders that only stand in a preview: a save must still list them as deleted.</summary>
    public static List<PlanetEntityId> LiveIn(PlanetEnvironmentServerComponent environment)
    {
        lock (_lock) return _live.Where(k => ReferenceEquals(k.Environment, environment)).Select(k => k.Id).ToList();
    }

    // ------------------------------------------------------------ boulders that wait for their spot (user go 2026-12-24)

    /// <summary>
    /// The marker of a waiting boulder, as GiveBack.Marker for plants: the same sector with a negative number. The game
    /// counts its boulders from 0 and only looks for exact ids, so it never matches one; it only travels along in the save.
    /// </summary>
    public static PlanetEntityId Marker(PlanetEntityId id) => id with { EntityId = ~id.EntityId };

    public sealed record Waiter(PlanetEnvironmentServerComponent Environment, PlanetEntityId Id, Vector3D Center, Obstacles.Column Column);

    private static volatile Waiter[] _waiting = [];   // the last look reached all around these

    /// <summary>The marked boulders whose sector has loaded, and the points to look around them. Engine thread.</summary>
    public static Waiter[] FindWaiting(List<Vector3D> points)
    {
        if (!Hooks.BoulderReturns.On)
            return [];
        List<Rock> seen;
        lock (_lock) seen = _seen.Values.ToList();
        var found = new List<Waiter>();
        foreach (Rock r in seen)
        {
            if (DeletedOf(r.Key.Environment) is not { } deleted || !deleted.Contains(Marker(r.Key.Id)))
                continue;
            found.Add(new(r.Key.Environment, r.Key.Id, r.Center, ColumnOf(r)));
            points.Add(r.Center - new Vector3D(r.Size, r.Size, r.Size));
            points.Add(r.Center + new Vector3D(r.Size, r.Size, r.Size));
        }
        return found.ToArray();
    }

    /// <summary>Obstacles.Look has been all around them: a save may decide about them now.</summary>
    public static void Looked(Waiter[] waiting) => _waiting = waiting;

    /// <summary>Any thread.</summary>
    public static IEnumerable<Waiter> WaitingIn(PlanetEnvironmentServerComponent environment) =>
        _waiting.Where(w => ReferenceEquals(w.Environment, environment));

    /// <summary>The world is destroyed (Clearing's unload hooks): forget everything.</summary>
    public static void Reset()
    {
        lock (_lock) { _seen.Clear(); _live.Clear(); _failed.Clear(); }
        _last = default;
        _waiting = [];
    }

    // ------------------------------------------------------------ recipes

    /// <summary>Clearing.RemoveBoulders, just before the delete: the recipe the game spawned this boulder from.</summary>
    public static EntityObjectBuilder? RecipeOf(PlanetEnvironmentServerComponent environment, object id)
    {
        if (!Hooks.BoulderReturns.On || EntityOb?.GetValue(environment) is not IDictionary obs || !obs.Contains(id))
            return null;
        return (obs[id] as EntityObjectBuilder)?.DeepClone();
    }

    /// <summary>Void prefix on PlanetEnvironmentSector.SpawnEntity (never skips the game): keeps the recipe of a deleted boulder.</summary>
    public static void SpawnPrefix(object __instance, GeneratedPlanetEntity entity)
    {
        try
        {
            if (entity.Prefab is not { } prefab || !prefab.Has<PlanetEntityComponent>() || !prefab.Has<WorldTransformComponent>())
                return;
            object? storage = SectorOwnStorage!.GetValue(__instance);
            if (storage == null || Spawner!.GetValue(storage) is not PlanetEnvironmentServerComponent environment)
                return;   // this PC's own copy of the planet: the server's boulder reaches it by replication
            object id = PotentialId!.Invoke(__instance, null)!;
            if (IsDeleted!.Invoke(storage, [id]) is not true)
                return;
            var key = new Key(environment, (PlanetEntityId)id);
            lock (_lock)
                if (_seen.ContainsKey(key))
                    return;
            EntityObjectBuilder recipe = prefab.DeepClone();
            if (recipe.TryGetOB<PlanetEntityComponent, PlanetEntityComponentObjectBuilder>() is { } pob)
                ObParentPlanet!.SetValue(pob, environment.Entity);
            // The entity's own position: the middle of its voxel body, the same point as Clearing.BoulderMiddle.
            Vector3D center = recipe.OB<WorldTransformComponent, WorldTransformComponentObjectBuilder>().Transform.Position;
            BoundingBox box = entity.BoundingBox;
            float size = box == BoundingBox.Invalid ? 32 : (box.Max - box.Min).Max();
            lock (_lock) _seen[key] = new Rock(key, recipe, center, size);
        }
        catch (Exception ex) { Log.Write($"Boulder recipe on load failed: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>Every deleted boulder we know with its middle within the maximum range of this structure.</summary>
    private static List<Rock> Near(Zone structure)
    {
        var all = new Dictionary<Key, Rock>();
        lock (_lock)
            foreach (var (key, rock) in _seen)
                all[key] = rock;
        foreach (GiveBack.OwnedBoulder b in GiveBack.AllBoulders())
        {
            var key = new Key(b.Environment, (PlanetEntityId)b.Id);
            all[key] = new Rock(key, b.Recipe ?? all.GetValueOrDefault(key)?.Recipe, b.Center, b.Size);
        }
        return all.Values.Where(r => r.Key.Environment.Entity.Scene != null && !GiveBack.IsOrphan(r.Key.Environment, r.Key.Id) && Covers(structure, r.Center, ClearSettings.MaxDistance)).ToList();
    }

    private static bool Covers(Zone structure, Vector3D at, float distance) =>
        structure.MayTouch(at, distance) && structure.Contains(at, Vector3.Zero, distance);

    private static Obstacles.Column ColumnOf(Rock r) =>
        Clearing.BoulderColumn(r.Key.Environment.Entity.Get<WorldTransformComponent>().WorldTransform.Position, r.Center, r.Size);

    // ------------------------------------------------------------ the preview (server world's step)

    /// <summary>One server step. block null: no preview waits, everything that only stood in the preview goes again.</summary>
    public static void Step(object? block, Zone? structure, float distance, bool solid)
    {
        long now = Environment.TickCount64;
        bool changed = !ReferenceEquals(block, _last.Block) || distance != _last.Distance || solid != _last.Solid;
        if (now - _stepMs < (changed ? 250 : 1000))
            return;
        _stepMs = now;
        if (block == null || structure == null)
        {
            _last = default;
            List<Key> all;
            lock (_lock) { all = _live.ToList(); _failed.Clear(); }
            foreach (Key k in all)
                Hide(k);
            if (all.Count > 0)
                Log.Write($"Boulder return: {all.Count} gone again (preview ended).");
            return;
        }
        _last = (block, distance, solid);
        if (changed)
            lock (_lock) _failed.Clear();
        List<Rock> near = Near(structure);
        var want = new List<Rock>();
        var why = new List<string>();
        foreach (Rock r in near)
        {
            string state;
            if (solid && Covers(structure, r.Center, distance)) state = "inside the preview ring";
            else if (Clearing.OthersCover(block, new GiveBack.Spot(r.Center, Vector3.Zero, true))) state = "another block covers it";
            else if (Obstacles.HeldBy(ColumnOf(r)) is { } holder) state = $"held by {holder}";
            else if (r.Recipe == null) state = "no recipe";
            else { state = "comes back"; want.Add(r); }
            why.Add($"{r.Size:F0} m boulder, middle {structure.DistanceTo(structure.ToGrid(r.Center)):F0} m from the structure: {state}");
        }
        var keep = want.Select(r => r.Key).ToHashSet();
        List<Key> gone;
        lock (_lock) gone = _live.Where(k => !keep.Contains(k)).ToList();
        foreach (Key k in gone)
            Hide(k);
        int back = 0, failed = 0;
        foreach (Rock r in want)
        {
            lock (_lock)
                if (_live.Contains(r.Key) || _failed.Contains(r.Key))
                    continue;
            if (Show(r))
            {
                lock (_lock) _live.Add(r.Key);
                back++;
            }
            else
            {
                lock (_lock) _failed.Add(r.Key);
                failed++;
            }
        }
        if (changed || back + gone.Count + failed > 0)
            Log.Write($"Boulder return ({distance} m, {(solid ? "solid" : "soft only")}): {near.Count} deleted big boulders within {ClearSettings.MaxDistance} m; {back} back now, {gone.Count} gone again, {failed} failed."
                + (why.Count > 0 ? " " + string.Join("; ", why.Take(6)) + "." : ""));
    }

    // ------------------------------------------------------------ Activate (Clearing.ReturnLive)

    /// <summary>Deleted before this load, within the maximum range of a block that was just set, covered by none, held by nothing.
    /// After an Undo a vehicle holds one too: it is put down for the next save and reload, as all are with <paramref name="later"/>.</summary>
    private static List<Rock> Returning(IEnumerable<Entity> blocks, bool later)
    {
        var found = new Dictionary<Key, Rock>();
        foreach (Entity block in blocks)
        {
            if (block.Scene == null || RangePreview.OutlineNow(block) is not { } structure)
                continue;
            List<Rock> seen;
            lock (_lock) seen = _seen.Values.ToList();
            foreach (Rock r in seen)
                if (r.Key.Environment.Entity.Scene != null && !GiveBack.IsOrphan(r.Key.Environment, r.Key.Id) && Covers(structure, r.Center, ClearSettings.MaxDistance)
                    && !Clearing.BoulderCovered(r.Center) && Obstacles.HeldBy(ColumnOf(r)) == null)
                {
                    if (later || block.TryGet<FunctionalBlockComponent>() is { } fb && Clearing.IsUndone(fb) && Obstacles.VehicleIn(ColumnOf(r)) != null)
                        GiveBack.BoulderReturnsLater(new(r.Key.Environment, r.Key.Id, r.Center, r.Size, r.Recipe), ColumnOf(r), block.TryGet<FunctionalBlockComponent>());
                    else
                        found[r.Key] = r;
                }
        }
        return found.Values.ToList();
    }

    /// <summary>Would come back if this preview were Activated, held or not (Game\InTheWay.cs).</summary>
    public static List<Obstacles.Column> WouldReturn(object block, Zone structure, float distance, bool solid) =>
        Near(structure).Where(r => !(solid && Covers(structure, r.Center, distance)) && !Clearing.OthersCover(block, new GiveBack.Spot(r.Center, Vector3.Zero, true)))
            .Select(ColumnOf).ToList();

    /// <summary>Admin choice "After reload": nothing comes back now, the next save lets the boulders deleted earlier near these blocks go.</summary>
    public static void NextLoad(IEnumerable<Entity> blocks) => Returning(blocks, later: true);

    /// <summary>For real: these boulders (cleared since the load) and the ones deleted earlier near the blocks just set.</summary>
    public static void Activate(List<GiveBack.OwnedBoulder> cleared, IEnumerable<Entity> blocks)
    {
        var all = Returning(blocks, later: false).ToDictionary(r => r.Key);
        foreach (GiveBack.OwnedBoulder b in cleared)
        {
            var key = new Key(b.Environment, (PlanetEntityId)b.Id);
            EntityObjectBuilder? recipe = b.Recipe;
            lock (_lock) recipe ??= _seen.GetValueOrDefault(key)?.Recipe;
            all[key] = new Rock(key, recipe, b.Center, b.Size);
        }
        int back = 0, later = 0;
        foreach (Rock r in all.Values)
        {
            bool live;
            lock (_lock) live = _live.Remove(r.Key);
            if (live || r.Recipe != null && Show(r))
                back++;
            else
            {
                DeletedOf(r.Key.Environment)?.Remove(r.Key.Id);   // the game builds it itself on the next load
                later++;
            }
            DeletedOf(r.Key.Environment)?.Remove(Marker(r.Key.Id));   // it waits no more
            lock (_lock) _seen.Remove(r.Key);
        }
        if (all.Count > 0)
            Log.Write($"Boulder return, Activate: {back} big boulders back for real, {later} on the next load.");
    }

    // ------------------------------------------------------------ the game's two ways

    private static HashSet<PlanetEntityId>? DeletedOf(PlanetEnvironmentServerComponent environment)
    {
        object? storage = SectorStorage!.GetValue(environment);
        object? manual = storage == null ? null : ManualStorage!.GetValue(storage);
        return manual == null ? null : DeletedSet!.GetValue(manual) as HashSet<PlanetEntityId>;
    }

    /// <summary>Off the deleted list and spawned from its recipe. Sector not loaded: the game spawns it when it loads.</summary>
    private static bool Show(Rock r)
    {
        PlanetEnvironmentServerComponent environment = r.Key.Environment;
        HashSet<PlanetEntityId>? deleted = null;
        try
        {
            if (environment.Entity.Scene == null || (deleted = DeletedOf(environment)) == null)
                return false;
            object id = r.Key.Id;
            if (EntitiesById!.GetValue(environment) is IDictionary alive && alive.Contains(id))
            {
                deleted.Remove(r.Key.Id);
                return true;   // already standing
            }
            deleted.Remove(r.Key.Id);
            object sector = r.Key.Id.SectorId;
            if (Sectors!.GetValue(environment) is IDictionary sectors && sectors.Contains(sector))
                AddToHierarchy!.Invoke(environment, [sectors[sector], id, r.Recipe!.DeepClone()]);
            return true;
        }
        catch (Exception ex)
        {
            deleted?.Add(r.Key.Id);
            Log.Write($"Boulder back live failed: {(ex as TargetInvocationException)?.InnerException ?? ex}");
            return false;
        }
    }

    /// <summary>Gone again, the way Clearing.RemoveBoulders deletes it; on the deleted list either way.</summary>
    private static void Hide(Key k)
    {
        try
        {
            if (k.Environment.Entity.Scene != null)
            {
                if (EntitiesById!.GetValue(k.Environment) is IDictionary alive && alive[(object)k.Id] is Entity e)
                    Clearing.BoulderDeleted!.Invoke(k.Environment, [e, k.Id]);
                DeletedOf(k.Environment)?.Add(k.Id);
            }
        }
        catch (Exception ex) { Log.Write($"Boulder hide again failed: {(ex as TargetInvocationException)?.InnerException ?? ex}"); }
        lock (_lock) _live.Remove(k);
    }
}
