using System.Diagnostics;
using System.Reflection;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Physicss;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;
using Keen.VRage.Multiplayer.SecureIds;
using Keen.VRage.Physics.Data;
using Keen.VRage.Voxels.Components;
using Keen.VRage.Voxels.Components.Flora;
using Keen.VRage.Voxels.Definitions.Flora;
using Keen.VRage.Voxels.Storage.Planet.PlanetEnvironment;
using SE2Core;

namespace SE2FloraController.Game;

/// <summary>
/// Finds the Flora Controller blocks that are switched on and wipes all procedural flora around them with
/// the game's own removal calls - the same ones that run when a player destroys a tree - so the
/// result is saved and synced by the game itself. Flora appears in sectors as the player gets
/// near; every sector is wiped once when it appears and again whenever the zones change.
/// Everything here runs on the engine thread against the SERVER session.
/// </summary>
internal static class Clearing
{
    private static readonly TimeSpan StepInterval = TimeSpan.FromMilliseconds(100);
    private const double StepBudgetMs = 4;

    internal static MethodInfo? CalculateBoundingBox, RemoveFloraForInstance, RemoveFloraInstance, RemoveFloraPrefab, BoulderDeleted, GetDefinition, KnownRemoved;
    private static int _oldDebris, _loggedOldDebris;
    internal static FieldInfo? ItemDefinitions;

    private sealed class PanelState
    {
        public required FunctionalBlockComponent Block;
        public ClearSettings Settings;
        public string Signature = "";
        public Zone? Zone;
        public string Problem = "";
        public int Cleared, Boulders, Adopted;
        public bool Seen;
    }

    /// <summary>For the terminal page.</summary>
    internal readonly record struct PanelInfo(bool IsPanel, ClearSettings Settings, string Status);

    private static readonly Dictionary<FunctionalBlockComponent, PanelState> _panels = new();
    private static PanelState[] _active = [];
    private static int _version;
    private static readonly Dictionary<Entity, int> _swept = new();
    private static readonly Queue<Entity> _queue = new();
    private static Entity? _current;
    private static int _nextIndex;
    private static int _loggedCleared;
    private static bool _stepping, _stopped;
    private static Session? _session, _deadServer;
    private static readonly HashSet<FloraItemId> _wiped = new();
    private static int _adoptedWaiting;
    private static string _loggedLists = "";
    private static readonly HashSet<FunctionalBlockComponent> _blocks = new();   // every Flora Controller in the world, also when Off
    private static bool _waiting;   // the loaded world has plants that wait for their spot to be free
    private static readonly HashSet<PlanetFloraServerComponent> _searched = new();
    private static long _lastWork;

    private static bool WorldAlive(out Session server)
    {
        server = Sessions.Server!;
        return !_stopped && server != null && !ReferenceEquals(server, _deadServer);
    }

    /// <summary>Harmony prefix: Exit to Windows. Never touch the world again.</summary>
    public static void OnExitGame() { _stopped = true; Reset(); RangePreview.Stop(); TopView.Stop(); }

    /// <summary>Harmony prefix: the world is about to be destroyed.</summary>
    public static void OnUnloadAllScenes() { _deadServer = Sessions.Server; Reset(); RangePreview.Stop(); TopView.Stop(); }

    private static void Reset()
    {
        _panels.Clear(); _known.Clear(); _active = []; _swept.Clear(); _queue.Clear();
        _current = null; _nextIndex = 0; _loggedCleared = 0; _session = null; _skippedBoulders.Clear();
        _loggedLists = ""; _blocks.Clear(); _adoptedWaiting = 0; _waiting = false; _searched.Clear();
        lock (_wiped) _wiped.Clear();
    }

    // ------------------------------------------------------------ 1 Hz: panels -> zones

    public static void Tick()
    {
        if (!WorldAlive(out Session server))
            return;
        if (!ReferenceEquals(server, _session))
        {
            Reset();
            GiveBack.Reset();
            _session = server;
        }
        FindPanels(server);
        FindWaiting(server);
        Obstacles.Look(server);
        if (_oldDebris != _loggedOldDebris)
        {
            _loggedOldDebris = _oldDebris;
            Log.Write($"Plants cleared earlier that did not break apart on loading: {_oldDebris}.");
        }
        if (HasWork)
        {
            QueueSectors(server);
            RemoveLooseFlora(server);
            Hooks.Boulders.Run(() => RemoveBoulders(server));
            int total = _active.Sum(p => p.Cleared);
            if (total != _loggedCleared && _queue.Count == 0 && _current == null)
            {
                _loggedCleared = total;
                Log.Write($"Cleared so far: {total} flora, {_active.Sum(p => p.Boulders)} big boulders.");
                LogLists();
            }
        }
        if (!_stepping && HasWork)
        {
            _stepping = true;
            Singleton<VRageCore>.Instance.UpdateQueue.Enqueue(StepLoop, StepInterval);
        }
    }

    private static bool HasWork => _active.Length > 0 || _waiting;

    /// <summary>Waiting plants have to be looked at even when no block is left; they only enter with a loaded world.</summary>
    private static void FindWaiting(Session server)
    {
        foreach (Entity e in server.GetEntitiesOfType<PlanetFloraServerComponent>())
        {
            if (e.TryGet<PlanetFloraServerComponent>() is not { } flora || !_searched.Add(flora) || GiveBack.CountWaiting(flora) is not (> 0 and var n))
                continue;
            Log.Write($"World loaded with {n} cleared plants waiting for their spot to be free.");
            _waiting = true;
            _version++;
            _queue.Clear();
            _current = null;
        }
    }

    private static void FindPanels(Session server)
    {
        foreach (PanelState p in _panels.Values)
            p.Seen = false;
        bool changed = false;
        int before = _blocks.Count;
        _blocks.Clear();
        foreach (Entity e in server.GetEntitiesOfType<FunctionalBlockComponent>())
        {
            FunctionalBlockComponent? block = e.TryGet<FunctionalBlockComponent>();
            if (block == null || block.Definition.Guid != BlockPack.BlockId)
                continue;
            _blocks.Add(block);
            ClearSettings settings = SettingsOf(block);
            if (!settings.On)
                continue;
            if (!_panels.TryGetValue(block, out PanelState? state))
                _panels[block] = state = new PanelState { Block = block };
            state.Seen = true;
            changed |= UpdateZone(block, state, settings);
        }
        foreach (FunctionalBlockComponent gone in _panels.Where(p => !p.Value.Seen).Select(p => p.Key).ToList())
        {
            _panels.Remove(gone);
            changed = true;
            Log.Write("A Flora Controller was switched off or removed.");
        }
        if (!changed)
        {
            if (_blocks.Count < before)
                CountReturning();   // a block that was Off is gone: its plants are on nobody's list now
            return;
        }
        _active = _panels.Values.Where(p => p.Zone != null).ToArray();
        CountReturning();
        _version++;
        _queue.Clear();
        _current = null;
    }

    private static void CountReturning()
    {
        GiveBack.ZonesChanged(
            (block, s) => _panels.TryGetValue((FunctionalBlockComponent)block, out PanelState? p) && p.Zone is { } z
                && z.Takes(s.Solid) && z.MayTouch(s.Center, s.Half.Length()) && z.Contains(s.Center, s.Half, z.Distance),
            _active.Select(p => p.Block).ToArray(),
            block => _blocks.Contains((FunctionalBlockComponent)block),
            c => _active.Any(p => p.Zone!.Solid && p.Zone.Contains(c, Vector3.Zero, p.Zone.Distance)));
        LogLists();
    }

    private static void LogLists()
    {
        var parts = _blocks.Select(b => (Block: b, Counts: GiveBack.CountsOf(b))).Where(x => x.Counts != default)
            .Select(x => $"block on '{x.Block.Entity.Get<CubeBlockComponent>().Grid.DisplayName}' ({(_known.GetValueOrDefault(x.Block) is { On: true } s ? $"{s.Distance} m" : "Off")}): {x.Counts.Cleared} cleared, {x.Counts.Returning} coming back").ToList();
        string text = string.Join("; ", parts.Append($"no block: {GiveBack.Ownerless}"));
        if (text == _loggedLists)
            return;
        _loggedLists = text;
        Log.Write($"Lists: {text}.");
    }

    private static readonly Dictionary<FunctionalBlockComponent, ClearSettings> _known = new();

    /// <summary>
    /// Reads the block's settings. A block without any was just placed (defaults) or just renamed
    /// (the settings it had a second ago); either way they are written back into the name.
    /// </summary>
    private static ClearSettings SettingsOf(FunctionalBlockComponent block)
    {
        if (!ClearSettings.TryRead(block.DisplayName.RawText, out ClearSettings settings))
        {
            settings = _known.GetValueOrDefault(block, ClearSettings.Default);
            block.DisplayName = settings.WriteTo(block.DisplayName.RawText);
        }
        if (_known.TryGetValue(block, out ClearSettings before) && before != settings)
            Log.Write($"Block set: {settings}.");
        _known[block] = settings;
        return settings;
    }

    /// <returns>True if the zone is new or different.</returns>
    private static bool UpdateZone(FunctionalBlockComponent block, PanelState state, ClearSettings settings)
    {
        state.Settings = settings;
        CubeBlockComponent cube = block.Entity.Get<CubeBlockComponent>();
        CubeGridComponent grid = cube.Grid;
        if (grid.Entity.TryGet<GridPhysicsComponent>()?.GridMotionType != BodyArgs.Motion.Static)
        {
            // Never on ships: they would mow down every forest they fly past.
            state.Problem = "Not clearing: this block is not on a structure fixed in place.";
            bool had = state.Zone != null;
            state.Zone = null;
            state.Signature = "";
            return had;
        }
        state.Problem = "";
        WorldTransform at = grid.GetWorldTransform(Vector3I.Zero);
        string signature = $"{settings}|{grid.CubeBlockStorage.Version}|{at.Position}|{at.Orientation}";
        if (signature == state.Signature)
            return false;
        state.Signature = signature;

        var blocks = new List<(Vector3, Vector3)>();
        foreach (CubeBlockComponent? b in grid.CubeBlockStorage.GetAllCubeBlocks())
            if (b != null)
                blocks.Add(Metres(b));
        if (blocks.Count == 0)
            blocks.Add(Metres(cube));
        Zone.Cell[] cells = Zone.Cover(blocks);
        if (state.Zone is { } old && old.Distance == settings.Distance && old.Solid == settings.Solid && old.Soft == settings.Soft && old.Origin == at.Position && old.Cells.AsSpan().SequenceEqual(cells))
            return false; // building inside the same outline changes nothing

        Vector3 low = new(float.MaxValue), high = new(float.MinValue);
        foreach (Zone.Cell c in cells) { low = Vector3.Min(low, c.Center - c.Half); high = Vector3.Max(high, c.Center + c.Half); }
        state.Zone = new Zone
        {
            Origin = at.Position,
            Inverse = Quaternion.Inverse(at.Orientation),
            Cells = cells,
            Distance = settings.Distance,
            Solid = settings.Solid,
            Soft = settings.Soft,
            BoundCenter = at.Position + (Vector3D)(at.Orientation * ((low + high) * 0.5f)),
            BoundRadius = ((high - low) * 0.5f).Length() + settings.Distance,
        };
        Log.Write($"Zone on '{grid.DisplayName}': {blocks.Count} blocks, {cells.Length} boxes, {settings.Distance} m, {(!settings.Solid ? "soft flora only" : settings.Soft ? "solid and soft flora" : "solid flora only")}.");
        return true;
    }

    /// <summary>From the slider in the view from above. World step, on the PC that runs the world.</summary>
    internal static void SetDistance(Entity entity, int metres)
    {
        if (Sessions.Server == null || entity.TryGet<FunctionalBlockComponent>() is not { } block || SettingsOf(block) is var now && now.Distance == metres)
            return;
        ClearSettings settings = now with { Distance = metres };
        block.DisplayName = settings.WriteTo(block.DisplayName.RawText);
        _known[block] = settings;
        Log.Write($"Distance set from above: {metres} m.");
    }

    internal static (Vector3, Vector3) Metres(CubeBlockComponent b)
    {
        BoundingBox box = CubeGridCoords.GridToLocal(b.AABB);
        return (box.Min, box.Max);
    }

    // ------------------------------------------------------------ 10 Hz: wipe sectors

    private static void QueueSectors(Session server)
    {
        var alive = new HashSet<Entity>();
        bool idle = _queue.Count == 0 && _current == null;
        foreach (Entity e in server.GetEntitiesOfType<PlanetFloraSectorPhysicsComponent>())
        {
            alive.Add(e);
            if (idle && _swept.GetValueOrDefault(e) != _version)
                _queue.Enqueue(e);
        }
        if (_swept.Count > alive.Count)
            foreach (Entity e in _swept.Keys.Where(k => !alive.Contains(k)).ToList())
                _swept.Remove(e);
        if (idle && _queue.Count == 0 && _adoptedWaiting > 0)
        {
            Log.Write($"Found {_adoptedWaiting} of the waiting plants.");
            _adoptedWaiting = 0;
            CountReturning();
        }
        if (!idle || _queue.Count > 0)
            _lastWork = Stopwatch.GetTimestamp();
        else if (Stopwatch.GetElapsedTime(_lastWork).TotalSeconds > 15)
            FinishOldBlocks();   // sectors trickle in after loading
    }

    /// <summary>All quiet for a while: blocks from the older version have taken over their plants.</summary>
    private static void FinishOldBlocks()
    {
        foreach (var (block, state) in _panels)
        {
            if (!state.Settings.Old || state.Adopted == 0)
                continue;
            ClearSettings settings = state.Settings with { Old = false };
            block.DisplayName = settings.WriteTo(block.DisplayName.RawText);
            _known[block] = state.Settings = settings;
            Log.Write($"Block from the older version: took over {state.Adopted} plants that were already gone in its area.");
        }
    }

    private static void StepLoop()
    {
        try { Hooks.Main.Run(Step); }
        finally
        {
            // Only re-queue while there is work in a live world: a loop that outlives the world
            // stops the game's queue from draining on exit.
            if (VRageCore.HasValue && WorldAlive(out _) && HasWork && Hooks.Main.On)
                Singleton<VRageCore>.Instance.UpdateQueue.Enqueue(StepLoop, StepInterval);
            else
                _stepping = false;
        }
    }

    private static void Step()
    {
        if (!WorldAlive(out Session server) || !ReferenceEquals(server, _session))
            return;
        // New sectors right away, not at the next 1 Hz tick: racing ships fly fast.
        if (_queue.Count == 0 && _current == null)
            QueueSectors(server);
        long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < StepBudgetMs)
        {
            if (_current == null)
            {
                if (!_queue.TryDequeue(out _current))
                    return;
                _nextIndex = 0;
            }
            if (_current.Scene == null || SweepSome(_current, start))
            {
                if (_current.Scene != null)
                    _swept[_current] = _version;
                _current = null;
            }
        }
    }

    /// <returns>True when the sector is finished; false when out of time (continues next step).</returns>
    private static bool SweepSome(Entity sector, long start)
    {
        PlanetFloraSectorPhysicsComponent? physics = sector.TryGet<PlanetFloraSectorPhysicsComponent>();
        if (physics?.Builder is not { } builder || sector.TryGet<FloraSectorComponent>()?.PlanetFlora is not PlanetFloraServerComponent flora)
            return true;
        WorldTransform planet = flora.Entity.Get<WorldTransformComponent>().WorldTransform;
        object? definitions = ItemDefinitions!.GetValue(flora);
        var instances = builder.Instances;
        for (; _nextIndex < instances.Count; _nextIndex++)
        {
            if ((_nextIndex & 63) == 63 && Stopwatch.GetElapsedTime(start).TotalMilliseconds >= StepBudgetMs)
            {
                _nextIndex++;
                // the instance at the old index still has to be looked at
                CheckInstance(instances[_nextIndex - 1]);
                return false;
            }
            CheckInstance(instances[_nextIndex]);
        }
        return true;

        void CheckInstance(FloraItemInstance item)
        {
            Vector3D position = WorldTransform.Transform((Vector3D)item.Transform.Position, planet);
            FloraItemId id = item.FloraItemId;
            bool destroyed = flora.DestroyedFloraItems.Contains(id), near = false;
            foreach (PanelState p in _active)
                near |= p.Zone!.MayTouch(position, 60);   // the tallest trees are well under 60 m
            bool waits = destroyed && _waiting && !GiveBack.Has(flora, id) && GiveBack.Waits(flora, id);
            if (!near && !waits)
                return;
            if (destroyed && !waits)
            {
                if (!_active.Any(p => p.Settings.Old) || GiveBack.Has(flora, id))
                    return;
            }
            else if (!destroyed && (builder.RemovedInstances.Contains(item.Index) || flora.SpawnedFloraPrefabs.Contains(id)))
                return;
            BoundingBoxD box = ((BoundingBox)CalculateBoundingBox!.Invoke(item, [definitions])!).Transform((MatrixD)planet);
            Vector3 half = (Vector3)(box.Max - box.Min) * 0.5f;
            bool? known = null;
            bool Solid() => known ??= ((FloraItemDefinition)GetDefinition!.Invoke(builder, [item])!).HasCollider;
            // Soft flora (bushes, ferns, flowers) has no collider: nothing to crash into.
            bool Covers(Zone z) => z.Contains(box.Center, half, z.Distance) && (z.Solid && z.Soft || z.Takes(Solid()));
            if (waits)
            {
                GiveBack.Add(flora, id, new GiveBack.Spot(box.Center, half, Solid()), null);
                _adoptedWaiting++;
                return;
            }
            foreach (PanelState p in _active)
            {
                if (destroyed && !p.Settings.Old || !Covers(p.Zone!))
                    continue;
                // Listed before it is destroyed: a save in between must not count it as someone else's.
                GiveBack.Add(flora, id, new GiveBack.Spot(box.Center, half, Solid()), p.Block);
                if (destroyed)
                {
                    p.Adopted++;
                    return;
                }
                lock (_wiped) _wiped.Add(id);
                Wipe(physics, builder, flora, item);
                p.Cleared++;
                return;
            }
        }
    }

    /// <summary>The same two steps the game takes when it clears flora in an area.</summary>
    private static void Wipe(PlanetFloraSectorPhysicsComponent physics, LogicalFloraSectorObjectBuilder builder, PlanetFloraServerComponent flora, FloraItemInstance item)
    {
        // Takes the collider out; does nothing for flora that has none.
        RemoveFloraForInstance!.Invoke(physics, [item.Index, null]);
        // Marks it destroyed (saved with the world) and tells the clients to stop drawing it.
        RemoveFloraInstance!.Invoke(flora, [item.SectorId, item, null, false]);
    }

    /// <summary>
    /// Harmony prefix on the client's "this flora item is gone" handler. Told that the item became
    /// an object of its own, the handler skips the break-apart effect; hundreds of trees bursting
    /// at once would litter the base with debris. Only for items this plugin wiped.
    /// </summary>
    public static void SkipDebris(object __instance, FloraItemInstance instance, ref bool spawnPrefab)
    {
        if (spawnPrefab)
            return;
        lock (_wiped)
            if (_wiped.Remove(instance.FloraItemId))
            {
                spawnPrefab = true;
                return;
            }
        // Each time a sector loads, the game reports every plant destroyed earlier once more. The
        // client already knows those are gone; without this they all break apart on entering the world.
        if (KnownRemoved!.Invoke(__instance, [instance.FloraItemId]) is true)
        {
            spawnPrefab = true;
            Interlocked.Increment(ref _oldDebris);
        }
    }

    /// <summary>Trees and rocks that were knocked loose earlier are objects of their own.</summary>
    private static void RemoveLooseFlora(Session server)
    {
        List<(Entity, PanelState)>? hits = null;
        foreach (Entity e in server.GetEntitiesOfType<FloraEntityComponent>())
        {
            if (e.TryGet<WorldTransformComponent>() is not { } transform)
                continue;
            Vector3D position = transform.WorldTransform.Position;
            foreach (PanelState p in _active)
                if (p.Zone!.Solid && p.Zone.MayTouch(position, 0) && p.Zone.Contains(position, Vector3.Zero, p.Zone.Distance))
                {
                    (hits ??= new()).Add((e, p));
                    break;
                }
        }
        if (hits == null)
            return;
        IEntitySpawner spawner = server.Get<IEntitySpawner>();
        List<PlanetFloraServerComponent> planets = server.GetEntitiesOfType<PlanetFloraServerComponent>()
            .Select(e => e.TryGet<PlanetFloraServerComponent>()).OfType<PlanetFloraServerComponent>().ToList();
        foreach (var (entity, panel) in hits)
        {
            FloraItemId id = entity.Get<FloraEntityComponent>().Identifier;
            foreach (PlanetFloraServerComponent flora in planets)
                if (flora.SpawnedFloraPrefabs.Contains(id))
                    RemoveFloraPrefab!.Invoke(flora, [id]);   // or it would come back on the next load
            spawner.DeleteEntity(entity);
            panel.Cleared++;
        }
    }

    // ------------------------------------------------------------ big boulders

    private static readonly HashSet<Entity> _skippedBoulders = new();

    /// <summary>
    /// The largest boulders (32 m and up) are not flora but small voxel bodies of their own. One is
    /// removed when its middle is inside a zone. A boulder the structure touches stays: the base
    /// may be standing on it.
    /// </summary>
    private static void RemoveBoulders(Session server)
    {
        List<(Entity Entity, PlanetEntityComponent Boulder, PanelState Panel, float Size, Vector3D Center)>? hits = null;
        foreach (Entity e in server.GetEntitiesOfType<PlanetEntityComponent>())
        {
            if (e.TryGet<PlanetEntityComponent>() is not { } boulder || boulder.IsDirty || boulder.IsManual || boulder.Id == null
                || e.TryGet<VoxelStorageComponentBase>() is not { Storage: not null } voxels)
                continue;
            Vector3D center = voxels.ComputeCenteredTransform().Position;
            float size = voxels.Storage.Size.X * voxels.VoxelSize;
            foreach (PanelState p in _active)
            {
                if (!p.Zone!.Solid || !p.Zone.MayTouch(center, 0) || !p.Zone.Contains(center, Vector3.Zero, p.Zone.Distance))
                    continue;
                if (p.Zone.Contains(center, new Vector3(size * 0.5f), 0))
                {
                    if (_skippedBoulders.Add(e))
                        Log.Write($"Kept a {size:F0} m boulder: the structure touches it.");
                    break;
                }
                (hits ??= new()).Add((e, boulder, p, size, center));
                break;
            }
        }
        if (hits == null)
            return;
        foreach (var (entity, boulder, panel, size, center) in hits)
        {
            if (boulder.ParentPlanet?.TryGet<PlanetEnvironmentServerComponent>() is not { } environment)
                continue;
            // The game's own handler for a boulder that was dug away completely: deletes it,
            // saves that it is gone, tells the clients.
            BoulderDeleted!.Invoke(environment, [entity, boulder.Id!.Value]);
            GiveBack.BoulderRemoved(environment, boulder.Id!.Value, center);
            panel.Boulders++;
            Log.Write($"Removed a {size:F0} m boulder.");
        }
    }

    // ------------------------------------------------------------ terminal page

    private static Entity? Find(EntityId id) =>
        WorldAlive(out Session server)
            ? server.SessionComponents.Components.OfType<ISecureEntityIds>().FirstOrDefault()?.TryGetEntity(id, null)
            : null;

    public static PanelInfo Read(EntityId id)
    {
        FunctionalBlockComponent? block = Find(id)?.TryGet<FunctionalBlockComponent>();
        if (block == null || block.Definition.Guid != BlockPack.BlockId)
            return default;
        ClearSettings settings = SettingsOf(block);
        GiveBack.Counts counts = GiveBack.CountsOf(block);
        string returning = counts.Returning > 0 ? $" Coming back after save and reload: {counts.Returning}." : "";
        if (!settings.On)
            return new(true, settings, "De-Activated. Nothing is cleared." + returning);
        if (!_panels.TryGetValue(block, out PanelState? state))
            return new(true, settings, "Starting...");
        if (state.Problem.Length > 0)
            return new(true, settings, state.Problem);
        string busy = _queue.Count > 0 || _current != null ? "Clearing... " : "Keeping this area clear. ";
        return new(true, settings, $"{busy}Cleared by this block: {counts.Cleared}" + (state.Boulders > 0 ? $" + {state.Boulders} big boulders." : ".")
            + returning);
    }
}
