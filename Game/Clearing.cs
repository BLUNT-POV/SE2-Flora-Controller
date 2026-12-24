using System.Diagnostics;
using System.Reflection;
using Keen.Game2.Simulation.WorldObjects.Characters;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Physicss;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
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
    internal readonly record struct PanelInfo(bool IsPanel, ClearSettings Settings, string Status, ClearSettings? Pending = null, bool Held = false, bool Later = false);   // Pending: a preview waiting for Activate; Held: blocks keep flora away (Show Preview on); Later: the Admin choice "After reload"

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

    private static bool _later;   // Admin (user go 2026-12-24): what comes back waits for a save and reload, so no forest drops into a fight

    /// <summary>Undo was pressed on this block and nothing Activated since. Engine thread, or a save.</summary>
    internal static bool IsUndone(object block) =>
        block is FunctionalBlockComponent b && ClearSettings.TryRead(b.DisplayName.RawText, out ClearSettings s) && s.Undone;

    /// <summary>The Admin page: one choice for the whole world, saved with it. Engine thread, on the PC that runs the world.</summary>
    internal static void SetLater(bool later)
    {
        if (!WorldAlive(out Session server) || !ReferenceEquals(server, _session) || later == _later)
            return;
        _later = later;
        foreach (Entity e in server.GetEntitiesOfType<PlanetFloraServerComponent>())
            if (e.TryGet<PlanetFloraServerComponent>() is { } flora)
                GiveBack.SetReturnsLater(flora, later);
        Log.Write($"Admin: flora returns {(later ? "after a save and reload" : "right away")}.");
        if (!later)
            CountReturning(release: true);   // what was waiting for the reload may come now
    }

    private static bool WorldAlive(out Session server)
    {
        server = Sessions.Server!;
        return !_stopped && server != null && !ReferenceEquals(server, _deadServer);
    }

    /// <summary>Harmony prefix: Exit to Windows. Never touch the world again.</summary>
    public static void OnExitGame() { _stopped = true; Reset(); BoulderReturn.Reset(); InTheWay.Clear(); RangePreview.Stop(); TopView.Stop(); }

    /// <summary>Harmony prefix: the world is about to be destroyed.</summary>
    public static void OnUnloadAllScenes() { _deadServer = Sessions.Server; Reset(); BoulderReturn.Reset(); InTheWay.Clear(); RangePreview.Stop(); TopView.Stop(); }

    private static void Reset()
    {
        _panels.Clear(); _known.Clear(); _active = []; _swept.Clear(); _queue.Clear();
        _current = null; _nextIndex = 0; _loggedCleared = 0; _session = null;
        _loggedLists = ""; _blocks.Clear(); _justSet.Clear(); _adoptedWaiting = 0; _waiting = false; _searched.Clear(); _later = false;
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
            _loadedAt = Stopwatch.GetTimestamp();
            _unstickSectors.Clear();
            _unstickBoulders.Clear();
        }
        FindPanels(server);
        FindWaiting(server);
        var people = People(server);
        LookAround(server);
        Preview.LookInTheWay();
        Unstick(server, people);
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

    /// <summary>Stations and vehicles around the cleared items, just loaded players, a waiting preview and blocks just set.</summary>
    private static void LookAround(Session server)
    {
        var points = People(server).Select(p => p.At.Position).ToList();
        object? previewed = Preview.Reach(points);
        foreach (Entity block in _justSet)
            if (block.Scene != null && block.TryGet<WorldTransformComponent>() is { } at && RangePreview.OutlineNow(block) is { } structure)
                Preview.AddReach(structure, points);
        foreach (var (_, structure) in RangePreview.Showing)
            Preview.AddReach(structure, points);
        var boulders = BoulderReturn.FindWaiting(points);
        Obstacles.Look(server, _blocks, points);
        BoulderReturn.Looked(boulders);
        Obstacles.LookedFor = previewed;
    }

    private static bool HasWork => _active.Length > 0 || _waiting;

    /// <summary>Waiting plants have to be looked at even when no block is left; they only enter with a loaded world.</summary>
    private static void FindWaiting(Session server)
    {
        foreach (Entity e in server.GetEntitiesOfType<PlanetFloraServerComponent>())
        {
            if (e.TryGet<PlanetFloraServerComponent>() is not { } flora || !_searched.Add(flora))
                continue;
            if (GiveBack.ReturnsLater(flora) && !_later)
            {
                _later = true;
                Log.Write("Admin: flora returns after a save and reload (saved with this world).");
            }
            if (GiveBack.CountWaiting(flora) is not (> 0 and var n))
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
        var before = _blocks.ToList();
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
        bool blockGone = before.Exists(b => !_blocks.Contains(b));
        if (!changed)
        {
            if (blockGone || _justSet.Count > 0)
                CountReturning(blockGone);   // a block that was Off is gone: its plants are on nobody's list now
            return;
        }
        _active = _panels.Values.Where(p => p.Zone != null).ToArray();
        CountReturning(blockGone);
        _version++;
        _queue.Clear();
        _current = null;
    }

    /// <param name="release">Bring back what nothing holds any more, also when no block was just set.</param>
    private static void CountReturning(bool blockGone = false, bool release = false)
    {
        GiveBack.ZonesChanged(
            (block, s) => _panels.TryGetValue((FunctionalBlockComponent)block, out PanelState? p) && p.Zone is { } z
                && z.Takes(s.Solid) && z.MayTouch(s.Center, s.Half.Length()) && z.Contains(s.Center, s.Half, z.Distance),
            _active.Select(p => p.Block).ToArray(),
            block => _blocks.Contains((FunctionalBlockComponent)block),
            c => BoulderCoveredBy(c)?.Block, blockGone);
        ReturnLive(release);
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
    private static readonly List<Entity> _justSet = new();   // blocks whose setting changed since the last ReturnLive

    /// <summary>
    /// Reads the block's settings. A block without any was just placed (defaults) or just renamed
    /// (the settings it had a second ago); either way they are written back into the name.
    /// </summary>
    private static ClearSettings SettingsOf(FunctionalBlockComponent block)
    {
        if (!ClearSettings.TryRead(block.DisplayName.RawText, out ClearSettings settings))
        {
            if (!_known.TryGetValue(block, out settings))
            {
                settings = ClearSettings.Default;
                ShowGps(block, "just placed");
            }
            block.DisplayName = settings.WriteTo(block.DisplayName.RawText);
        }
        else if (!settings.On && ClearSettings.NeedsGps(block.DisplayName.RawText))
        {   // De-Activated and placed before new blocks came with a marker: findable again. Once; the player may switch it off.
            ShowGps(block, "De-Activated, placed earlier");
            block.DisplayName = settings.WriteTo(block.DisplayName.RawText);
        }
        if (_known.TryGetValue(block, out ClearSettings before) && before != settings)
        {
            Log.Write($"Block set: {settings}.");
            _justSet.Add(block.Entity);   // deleted boulders near it may come back (ReturnLive)
        }
        _known[block] = settings;
        return settings;
    }

    /// <summary>The game's own Show On HUD switch, so the player finds the block again (user go 2026-12-24).</summary>
    private static void ShowGps(FunctionalBlockComponent block, string why)
    {
        if (block.ShowOnHud)
            return;
        block.ShowOnHud = true;
        Log.Write($"GPS marker switched on for a Flora Controller ({why}).");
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
            state.Problem = "This block is not on a structure fixed in place.";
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

    /// <summary>What the block is really set to, no preview; De-Activated covers nothing.</summary>
    internal static ClearSettings RealSettings(FunctionalBlockComponent block) =>
        SettingsOf(block) is { On: true } settings ? settings : SettingsOf(block) with { Distance = 0, Solid = false, Soft = false };

    /// <summary>For the live preview: does an Activated block other than this one keep the spot clear? Any thread (zones never change once made).</summary>
    internal static bool OthersCover(object block, GiveBack.Spot s)
    {
        foreach (PanelState p in _active)
            if (!ReferenceEquals(p.Block, block) && p.Zone is { } z && z.Takes(s.Solid) && z.MayTouch(s.Center, s.Half.Length()) && z.Contains(s.Center, s.Half, z.Distance))
                return true;
        return false;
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
            CountReturning(release: true);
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
            FloraItemDefinition? definition = null;
            FloraItemDefinition Definition() => definition ??= (FloraItemDefinition)GetDefinition!.Invoke(builder, [item])!;
            bool Solid() => Definition().HasCollider;
            // Soft flora (bushes, ferns, flowers) has no collider: nothing to crash into.
            bool Covers(Zone z) => z.Contains(box.Center, half, z.Distance) && (z.Solid && z.Soft || z.Takes(Solid()));
            Obstacles.Column Column() => ColumnOf(Definition(), item, planet, box);
            if (waits)
            {
                GiveBack.Add(flora, id, new GiveBack.Spot(box.Center, half, Solid()), Column(), null);
                _adoptedWaiting++;
                return;
            }
            foreach (PanelState p in _active)
            {
                if (destroyed && !p.Settings.Old || !Covers(p.Zone!))
                    continue;
                // Listed before it is destroyed: a save in between must not count it as someone else's.
                GiveBack.Add(flora, id, new GiveBack.Spot(box.Center, half, Solid()), Column(), p.Block);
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

    /// <summary>
    /// The item's column (return rules 2026-12-22), ground to top. Trees, palms, cactus (a trunk collider with a
    /// crown above it): the trunk's width, so a crown hanging over a block does not count. Everything else
    /// (rocks, stones, bushes, ferns, grass): its own footprint.
    /// </summary>
    private static Obstacles.Column ColumnOf(FloraItemDefinition definition, FloraItemInstance item, WorldTransform planet, BoundingBoxD whole)
    {
        BoundingBoxD foot = whole;
        BoundingBox top = definition.TopColliderBoundingBox;
        if (definition.HasCollider && top.Max.X > top.Min.X && top.Max.Y > top.Min.Y && top.Max.Z > top.Min.Z)
        {
            BoundingBox trunk = definition.BottomColliderBoundingBox;
            trunk.Scale(item.Scale);
            trunk = trunk.Transform(in item.Transform.Position, in item.Transform.Orientation);
            foot = trunk.Transform((MatrixD)planet);
        }
        return Obstacles.Column.From(foot, whole, planet.Position);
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

    /// <summary>
    /// The largest boulders (32 m and up) are not flora but small voxel bodies of their own. One is
    /// removed when its middle is inside a zone, also when the structure touches it: a new game
    /// re-rolls where boulders are, so keeping one never keeps the one the builder saw.
    /// </summary>
    private static void RemoveBoulders(Session server)
    {
        List<(Entity Entity, PlanetEntityComponent Boulder, PanelState Panel, float Size, Vector3D Center)>? hits = null;
        foreach (Entity e in server.GetEntitiesOfType<PlanetEntityComponent>())
        {
            if (e.TryGet<PlanetEntityComponent>() is not { } boulder || boulder.IsDirty || boulder.IsManual || boulder.Id == null
                || e.TryGet<VoxelStorageComponentBase>() is not { Storage: not null } voxels
                || BoulderReturn.IsLive(boulder.Id.Value))   // ours, standing in a waiting preview
                continue;
            Vector3D center = BoulderMiddle(voxels);
            float size = voxels.Storage.Size.X * voxels.VoxelSize;
            if (BoulderCoveredBy(center) is { } p)
                (hits ??= new()).Add((e, boulder, p, size, center));
        }
        if (hits == null)
            return;
        foreach (var (entity, boulder, panel, size, center) in hits)
        {
            if (boulder.ParentPlanet?.TryGet<PlanetEnvironmentServerComponent>() is not { } environment)
                continue;
            // The game's own handler for a boulder that was dug away completely: deletes it,
            // saves that it is gone, tells the clients.
            var recipe = BoulderReturn.RecipeOf(environment, boulder.Id!.Value);   // before the delete forgets it
            BoulderDeleted!.Invoke(environment, [entity, boulder.Id!.Value]);
            GiveBack.BoulderRemoved(environment, boulder.Id!.Value, center, BoulderColumn(boulder, center, size), size, recipe, panel.Block);
            panel.Boulders++;
            Log.Write($"Removed a {size:F0} m boulder.");
        }
    }

    /// <summary>A big boulder's column: its own footprint (the voxel body's size), ground to top.</summary>
    private static Obstacles.Column BoulderColumn(PlanetEntityComponent boulder, Vector3D center, float size) =>
        BoulderColumn(boulder.ParentPlanet?.TryGet<WorldTransformComponent>()?.WorldTransform.Position ?? Vector3D.Zero, center, size);

    /// <summary>The block whose area (Solid) has this boulder middle inside, or null.</summary>
    private static PanelState? BoulderCoveredBy(Vector3D center)
    {
        foreach (PanelState p in _active)
            if (p.Zone!.Solid && p.Zone.MayTouch(center, 0) && p.Zone.Contains(center, Vector3.Zero, p.Zone.Distance))
                return p;
        return null;
    }

    internal static bool BoulderCovered(Vector3D center) => BoulderCoveredBy(center) != null;

    /// <summary>
    /// The middle of a boulder: its entity's position. Not ComputeCenteredTransform: despite its name that is
    /// where voxel 0,0,0 is, the corner of the body (28 m off for a 32 m boulder).
    /// </summary>
    internal static Vector3D BoulderMiddle(VoxelStorageComponentBase voxels) => voxels.Entity.Get<WorldTransformComponent>().WorldTransform.Position;

    internal static Obstacles.Column BoulderColumn(Vector3D planet, Vector3D center, float size)
    {
        Vector3 up = (Vector3)Vector3D.Normalize(center - planet);
        return new Obstacles.Column(center - (Vector3D)(up * (size * 0.5f)), up, size * 0.5f, size);
    }

    // ------------------------------------------------------------ Activate

    /// <summary>Live preview step 2: plants no block covers any more come back now, visible and solid, unless held back. Only when a
    /// block was just set (Activate, Undo) or with <paramref name="release"/>: never because one was deleted or destroyed.</summary>
    private static void ReturnLive(bool release)
    {
        if (!Hooks.Collide.On || _justSet.Count == 0 && !release)
            return;
        LookAround(_session!);   // the last look may be from before the preview reached this far, or before an Undo
        if (_later)
        {
            if (Hooks.BoulderReturns.On)
                Hooks.BoulderReturns.Run(() => BoulderReturn.NextLoad(_justSet));
            _justSet.Clear();
            return;
        }
        if (Hooks.BoulderReturns.On)
            Hooks.BoulderReturns.Run(() => BoulderReturn.Activate(GiveBack.TakeReturningBoulders(), _justSet));
        _justSet.Clear();
        var back = GiveBack.TakeReturning();
        if (back.Count == 0)
            return;
        foreach (var (flora, id) in back)
        {
            flora.DestroyedFloraItems.Remove(id);
            GiveBack.Unmark(flora, id);
        }
        Preview.ReturnLive(back.Select(b => b.Id).ToList());
        Log.Write($"Given back live: {back.Count} plants off the destroyed list (collision and pictures follow in the world's step).");
    }

    // ------------------------------------------------------------ players after loading

    private const double UnstickSeconds = 120;
    private static long _loadedAt;
    private static readonly HashSet<Entity> _unstickSectors = new(), _unstickBoulders = new();

    /// <summary>Players, only in the first minutes after loading.</summary>
    private static List<(Entity Entity, WorldTransform At)> People(Session server)
    {
        var people = new List<(Entity Entity, WorldTransform At)>();
        if (Stopwatch.GetElapsedTime(_loadedAt).TotalSeconds > UnstickSeconds)
            return people;
        foreach (Entity e in server.GetEntitiesOfType<CharacterComponent>())
            if (e.TryGet<WorldTransformComponent>() is { } t)
                people.Add((e, t.WorldTransform));
        return people;
    }

    /// <summary>
    /// After loading, a player standing inside something that came back (a solid plant or a big boulder) is moved
    /// gently beside it: standing still, no damage. Each flora sector and boulder is looked at once, when it appears.
    /// </summary>
    private static void Unstick(Session server, List<(Entity Entity, WorldTransform At)> people)
    {
        people.RemoveAll(p => Obstacles.InAnyGrid(p.At.Position, 0.3f));   // in a seat or inside a structure: left alone
        if (people.Count == 0)
            return;
        foreach (Entity sector in server.GetEntitiesOfType<PlanetFloraSectorPhysicsComponent>())
        {
            if (_unstickSectors.Contains(sector) || sector.TryGet<PlanetFloraSectorPhysicsComponent>()?.Builder is not { } builder
                || sector.TryGet<FloraSectorComponent>()?.PlanetFlora is not PlanetFloraServerComponent flora)
                continue;
            _unstickSectors.Add(sector);
            WorldTransform planet = flora.Entity.Get<WorldTransformComponent>().WorldTransform;
            object? definitions = ItemDefinitions!.GetValue(flora);
            var instances = builder.Instances;
            for (int i = 0; i < instances.Count; i++)
            {
                FloraItemInstance item = instances[i];
                Vector3D position = WorldTransform.Transform((Vector3D)item.Transform.Position, planet);
                if (!people.Any(p => (p.At.Position - position).LengthSquared() < 30 * 30))
                    continue;
                FloraItemId id = item.FloraItemId;
                if (builder.RemovedInstances.Contains(item.Index) || flora.DestroyedFloraItems.Contains(id) || flora.SpawnedFloraPrefabs.Contains(id))
                    continue;
                var definition = (FloraItemDefinition)GetDefinition!.Invoke(builder, [item])!;
                if (!definition.HasCollider)
                    continue;   // soft flora: nothing to be stuck in
                BoundingBoxD box = ((BoundingBox)CalculateBoundingBox!.Invoke(item, [definitions])!).Transform((MatrixD)planet);
                Vector3 half = (Vector3)(box.Max - box.Min) * 0.5f;
                if (_active.Any(p => p.Zone!.Solid && p.Zone.Contains(box.Center, half, p.Zone.Distance)))
                    continue;   // a block clears it again in a moment
                Obstacles.Column column = ColumnOf(definition, item, planet, box);
                for (int k = 0; k < people.Count; k++)
                    if (Obstacles.Inside(column, people[k].At.Position))
                        people[k] = (people[k].Entity, MoveAside(people[k].Entity, people[k].At, column, "a plant that came back"));
            }
        }
        foreach (Entity e in server.GetEntitiesOfType<PlanetEntityComponent>())
        {
            if (_unstickBoulders.Contains(e) || e.TryGet<PlanetEntityComponent>() is not { Id: not null } boulder
                || e.TryGet<VoxelStorageComponentBase>() is not { Storage: not null } voxels)
                continue;
            _unstickBoulders.Add(e);
            if (!GiveBack.BoulderCameBack(boulder.Id.Value))
                continue;
            Obstacles.Column column = BoulderColumn(boulder, BoulderMiddle(voxels), voxels.Storage.Size.X * voxels.VoxelSize);
            for (int k = 0; k < people.Count; k++)
                if (Obstacles.Inside(column, people[k].At.Position))
                    people[k] = (people[k].Entity, MoveAside(people[k].Entity, people[k].At, column, "a big boulder that came back"));
        }
    }

    /// <summary>Sets the player down on the nearest free spot beside the column (no grid there), standing still.</summary>
    private static WorldTransform MoveAside(Entity person, WorldTransform at, Obstacles.Column c, string what)
    {
        var up = (Vector3D)c.Up;
        Vector3D axis = c.Base + up * Vector3D.Dot(at.Position - c.Base, up);
        Vector3D away = at.Position - axis;
        away -= up * Vector3D.Dot(away, up);
        if (away.LengthSquared() < 1e-4)
            away = Vector3D.Cross(up, Math.Abs(up.X) < 0.9 ? new Vector3D(1, 0, 0) : new Vector3D(0, 0, 1));
        var dir = (Vector3)Vector3D.Normalize(away);
        foreach (int degrees in (int[])[0, 45, -45, 90, -90, 135, -135, 180])
        {
            Vector3 turned = Quaternion.CreateFromAxisAngle(c.Up, degrees * MathF.PI / 180) * dir;
            // Half a metre up, so the feet are not in the ground; the drop does no harm.
            Vector3D spot = axis + (Vector3D)(turned * (c.Radius + 0.8f)) + up * 0.5;
            if (Obstacles.InAnyGrid(spot, 0.5f))
                continue;
            try
            {
                person.Data.Teleport(new WorldTransform(spot, at.Orientation));
                person.Data.TryWrite<RigidBodyData>(default);
                Log.Write($"Moved a player out of {what}: {(spot - at.Position).Length():F1} m to the side, standing still.");
                return new WorldTransform(spot, at.Orientation);
            }
            catch (Exception ex)
            {
                Log.Write($"Could not move a player out of {what}: {ex.Message}");
                return at;
            }
        }
        Log.Write($"A player is inside {what}, but there is no free spot beside it: left where it is.");
        return at;
    }

    // ------------------------------------------------------------ terminal page

    private static Entity? Find(EntityId id) =>
        WorldAlive(out Session server)
            ? server.SessionComponents.Components.OfType<ISecureEntityIds>().FirstOrDefault()?.TryGetEntity(id, null)
            : null;

    public static PanelInfo Read(EntityId id)
    {
        Entity? entity = Find(id);
        PanelInfo info = ReadState(entity?.TryGet<FunctionalBlockComponent>());
        return info.IsPanel ? info with { Pending = Preview.PendingOf(entity!), Held = InTheWay.HeldAt(entity!.TryGet<FunctionalBlockComponent>()), Later = _later } : info;
    }

    private static PanelInfo ReadState(FunctionalBlockComponent? block)
    {
        if (block == null || block.Definition.Guid != BlockPack.BlockId)
            return default;
        ClearSettings settings = SettingsOf(block);
        GiveBack.Counts counts = GiveBack.CountsOf(block);
        int coming = counts.Returning + GiveBack.BouldersComing(block);
        string returning = coming == 0 ? settings.Undone ? "\nUndone: the flora is back." : ""
            : _later ? $"\nComes back after a save and reload: {coming}."
            : settings.Undone ? $"\nWaiting for a free spot: {coming}."
            : $"\nWaiting for a free spot (a block stands where they grew): {coming}.";
        if (!settings.On)
            return new(true, settings, "Status: Not active" + returning);
        if (!_panels.TryGetValue(block, out PanelState? state))
            return new(true, settings, "Status: Starting...");
        if (state.Problem.Length > 0)
            return new(true, settings, "Status: Not clearing\n" + state.Problem);
        // User 2026-12-22: status, then a list by kind; big boulders are Solid.
        string busy = _queue.Count > 0 || _current != null ? "Status: Clearing..." : "Status: Active";
        return new(true, settings, $"{busy}\nCleared within {settings.Distance} m:\n• Solid: {counts.Solid + state.Boulders}\n• Soft: {counts.Cleared - counts.Solid}\n• Total: {counts.Cleared + state.Boulders}" + returning);
    }
}
