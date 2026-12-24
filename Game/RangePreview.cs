using System.Collections.Concurrent;
using System.Diagnostics;
using Keen.Game2.Client.GameSystems.UI3D;
using Keen.Game2.Simulation.WorldObjects.Characters;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Physicss;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.GameSystems.Queries;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.DCS.Signals;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Memory;
using Keen.VRage.Multiplayer.SecureIds;
using Keen.VRage.Physics;
using Keen.VRage.Physics.Data;
using Keen.VRage.Physics.Queries;
using Keen.VRage.Voxels.Components;
using Keen.VRage.Voxels.Components.Flora;
using SE2Core;

namespace SE2FloraController.Game;

/// <summary>
/// Shows on the ground how far a Flora Controller reaches: a net over the area and a thick line round it.
/// For every block the player switched to Show range; it follows the slider while the terminal is open.
/// Blocks whose areas touch share one net and one border (Area). Only this player sees it; nothing is saved or sent.
///
/// Three threads: the terminal says what to show (Select, Show); the world's own step looks at the
/// structure and reads the ground, a little at a time (Tick); a worker lays the lines (RangeField.Build);
/// the client draws the finished ones every frame (Draw).
/// </summary>
internal static class RangePreview
{
    private static readonly ColorSRGB NetColor = new(0x78, 0xdc, 0xff), BorderColor = new(0x0c, 0x3f, 0x78);
    private static readonly ColorSRGB WayColor = new(0xff, 0x30, 0x30);   // vehicles and blocks in the way
    private const float NetWidth = 1.3f, BorderWidth = 5, WayWidth = 3;
    private const double StepMs = 2, HurryMs = 4;           // reading ground, per step of the world
    private const long KeepMs = 120_000;       // ground stays in memory this long after the last look

    private sealed record Selection(EntityId Id, int Distance, long AtMs);

    /// <summary>One block and the structure it is on.</summary>
    private sealed class Shown
    {
        public int Version = -1;               // of the structure's blocks
        public long LookedMs, WantedMs;
        public int Distance;
        public bool Fixed, Active;             // on a structure fixed in place; not De-Activated
        public string Name = "";
        public Task<Zone>? Outline;
        public Zone? Zone;                     // distance 0: the structure itself
    }

    /// <summary>The blocks that share one piece of ground, and the net on it.</summary>
    private sealed class Area
    {
        public required Session World;
        public required Entity[] Blocks;
        public required Shown[] Parts;
        public required Zone[] Zones;          // as the ground knows them
        public required bool[] Quiet;          // only drawn if it touches: Show Range is off
        public bool View;                      // for the view from above; Blocks[0] is the one looked at
        public double Window = double.MaxValue;
        public string Name = "";
        public long WantedMs, LoggedMs;
        public Vector3D Planet;
        public VoxelPlanetComponent? Voxels;
        public RangeField? Field;
        public Task<RangeLook>? Work;
        public bool Stale;                     // an outline changed since the last look
        public int[]? Laid;                    // the distances of the last look
        public RangeLook? Look, Logged;
        // reading the ground
        public int Square, Measured, Steps, EmptyRings, RingHits;
        public bool NoRays;
        public double ReadMs;
        public readonly List<float> Off = new();

        public int[] Distances() => Parts.Select((p, i) => !Quiet[i] ? p.Distance : p.Active ? -p.Distance : 0).ToArray();
        public bool Ready => Look != null && Work == null && !Stale && Laid!.AsSpan().SequenceEqual(Distances());
    }

    private static volatile Selection? _selected;
    // The terminal knows a block by an id that the game hands out for as long as the terminal is open, so
    // it is turned into the block itself at once.
    private static readonly ConcurrentQueue<(EntityId Id, bool On)> _asked = new();
    private static readonly ConcurrentDictionary<EntityId, bool> _states = new();   // for the buttons
    private static readonly HashSet<Entity> _on = new();                  // world step only, like the two below
    private static readonly Dictionary<Entity, Shown> _shown = new();
    private static (EntityId Id, Entity? Block) _open;
    // The look from above: asked by the terminal, opened as soon as the net lies there.
    private sealed record Ask(EntityId Id, Action<string> Say);
    private static volatile Ask? _viewAsk;
    private static volatile bool _viewClosed;
    private sealed record Wanted(int Metres, bool Solid, bool Soft);
    private static volatile Wanted? _viewWants, _viewSets;   // by the slider in the view; sets = let go
    private sealed class View
    {
        public required Entity Block;
        public required long SinceMs;
        public required Action<string> Say;
        public required Entity[] Others;       // every other Flora Controller not too far away
        public Area? Area;
        public bool Open;
    }
    private static View? _view;                                          // world step only, like the next one
    private static readonly List<Area> _areas = new();
    private static List<(Area Area, RangeLook Look)> _drawn = new();
    private static volatile Session? _dead;
    private static Session? _world;
    private static long _findMs;

    private static volatile RangeLook[] _pictures = [];

    // ------------------------------------------------------------ from the terminal (UI thread)

    public static void Select(EntityId id, int distance) => _selected = new(id, distance, Environment.TickCount64);

    public static void Deselect() => _selected = null;

    public static bool IsOn(EntityId id) => _states.GetValueOrDefault(id);

    public static void Show(EntityId id, bool on)
    {
        _states[id] = on;
        _asked.Enqueue((id, on));
    }

    /// <summary>Overhead View: the view from above, once the net is laid. Say: a line for the terminal (from the world's step).</summary>
    public static void AskView(EntityId id, Action<string> say) => _viewAsk = new(id, say);

    /// <summary>The slider or Solid / Soft / Both in the view from above: the net follows at once, the plants preview when
    /// it is let go. Only a preview: nothing is real until Activate in the terminal. Any thread.</summary>
    public static void ViewDistance(int metres, bool solid, bool soft, bool letGo)
    {
        _viewWants = new(Math.Max(1, metres), solid, soft);   // the net needs at least 1 m
        if (letGo)
            _viewSets = new(metres, solid, soft);
    }

    /// <summary>For the live preview: is the preview to be seen for this block (Show Preview on; Overhead View needs it on)? Server world's step.</summary>
    internal static bool ShowsPreview(Entity block) => _on.Contains(block);

    /// <summary>The blocks with Show Preview on and the structure each is on (distance 0). Any thread (Game/InTheWay.cs).</summary>
    internal static volatile (Entity Block, Zone Structure)[] Showing = [];

    /// <summary>
    /// Is the block still in this world? A deleted block keeps its Scene, its components and its grid, so Scene alone
    /// never tells; the game's own mark for "destroyed" does (EntityAllocator.DestroyEntity). World's step.
    /// </summary>
    internal static bool Alive(Entity block, Session world) => EntityInternalSignalsApi.Constructed(block) && ReferenceEquals(block.Scene, world.Scene);

    /// <summary>The structure the block is on, right now; null if it is not fixed in place or the block is deleted. Server world's step.</summary>
    internal static Zone? OutlineNow(Entity entity)
    {
        if (!EntityInternalSignalsApi.Constructed(entity))
            return null;
        CubeBlockComponent cube = entity.Get<CubeBlockComponent>();
        CubeGridComponent grid = cube.Grid;
        if (grid.Entity.TryGet<GridPhysicsComponent>()?.GridMotionType != BodyArgs.Motion.Static)
            return null;
        var blocks = new List<(Vector3, Vector3)>();
        foreach (CubeBlockComponent? b in grid.CubeBlockStorage.GetAllCubeBlocks())
            if (b != null)
                blocks.Add(Clearing.Metres(b));
        if (blocks.Count == 0)
            blocks.Add(Clearing.Metres(cube));
        return Structure(grid.GetWorldTransform(Vector3I.Zero), Zone.Cover(blocks));
    }

    /// <summary>The player is back in the normal view. Any thread.</summary>
    public static void ViewClosed() => _viewClosed = true;

    /// <summary>The world is about to be destroyed.</summary>
    public static void Stop()
    {
        _dead = Sessions.Server ?? Sessions.Client;
        _selected = null;
        _pictures = [];
        Showing = [];
        Preview.Stop();
    }

    // ------------------------------------------------------------ the world's step

    private static Scene? _scene;
    private static readonly Action _tick = Tick;
    private static readonly Action _serverPreview = () => Preview.ServerTick(_world!), _clientPreview = () => Preview.ClientTick(Sessions.Client!);

    /// <summary>Harmony postfix on Scene.Tick: the one place where the world may be read and asked for ground.</summary>
    public static void ScenePostfix(Scene __instance)
    {
        if (Sessions.Client is { } client && ReferenceEquals(__instance, client.Scene) && !ReferenceEquals(client, _dead))
            Hooks.Preview.Run(_clientPreview);   // the pictures are this PC's
        Session? world = Sessions.Server ?? Sessions.Client;
        if (world == null || ReferenceEquals(world, _dead) || !ReferenceEquals(__instance, world.Scene))
            return;
        _scene = __instance;
        _world ??= world;
        if (!ReferenceEquals(world, _world))
        {
            _world = world;
            _on.Clear();
            _shown.Clear();
            _areas.Clear();
            _drawn.Clear();
            _asked.Clear();
            _states.Clear();
            _open = default;
            _selected = null;
            _pictures = [];
            Showing = [];
            _view = null;
            _viewAsk = null;
            _viewClosed = false;
            _viewWants = _viewSets = null;
            Preview.Stop();
        }
        Hooks.Preview.Run(_serverPreview);
        if (_selected != null || _view != null || !_asked.IsEmpty || _on.Count > 0 || _shown.Count > 0)
            Hooks.Range.Run(_tick);
    }

    private static void Tick()
    {
        Session world = _world!;
        long now = Environment.TickCount64;
        Selection? selected = _selected;
        if (selected != null && now - selected.AtMs > 3000)
            _selected = selected = null;   // the terminal was closed

        while (_asked.TryDequeue(out var ask))
            if (Find(world, ask.Id) is { } block)
            {
                if (ask.On) _on.Add(block); else _on.Remove(block);
            }
        if (_on.RemoveWhere(b => !Alive(b, world)) > 0)   // deleted or ground down: all it shows goes at once
            InTheWay.Clear();
        if (_open.Block is { } was && !Alive(was, world))
            _open = default;
        if (selected == null)
            _open = default;
        else if (_open.Block == null || !_open.Id.Equals(selected.Id))
        {
            _open = (selected.Id, Find(world, selected.Id));
            if (_open.Block != null)
                _states[selected.Id] = _on.Contains(_open.Block);
        }

        StartView(now);
        Entity? above = _view?.Block;
        if (above != null)   // the slider decides: the one in the view, before that the one in the terminal
            Want(above, _viewWants?.Metres ?? (_open.Block == above ? selected?.Distance : null) ?? _shown.GetValueOrDefault(above)?.Distance);

        if (now - _findMs > 1000)
        {
            _findMs = now;
            foreach (Entity old in _shown.Where(s => now - s.Value.WantedMs > KeepMs).Select(s => s.Key).ToList())
                _shown.Remove(old);
            foreach (Entity block in _on)
                if (block != _open.Block && block != above)
                    Want(block, null);
            _areas.RemoveAll(a => now - a.WantedMs > KeepMs);
            if (_view != null)
                foreach (Entity other in _view.Others)
                    if (!_on.Contains(other) && Alive(other, world))
                        Want(other, null);
        }
        if (_open.Block is { } open && open != above && _on.Contains(open))
            Want(open, selected!.Distance);
        foreach (Shown s in _shown.Values)
            if (s.Outline is { IsCompleted: true } outline)
            {
                s.Outline = null;
                Zone zone = outline.GetAwaiter().GetResult();
                if (s.Zone is not { } old || old.Origin != zone.Origin || !old.Cells.AsSpan().SequenceEqual(zone.Cells))
                    s.Zone = zone;
            }
        Showing = _on.Where(b => _shown.GetValueOrDefault(b) is { Fixed: true, Zone: not null }).Select(b => (b, _shown[b].Zone!)).ToArray();
        try
        {
            WatchView(world, now);
        }
        catch (Exception ex)
        {
            Log.Write($"Top view failed: {ex}");
            Action<string>? say = _view?.Say;
            StopView();
            TopView.Close("failed");
            say?.Invoke("This did not work, see the plugin's log.");
        }

        double left = _view is { Open: false } ? HurryMs : StepMs;
        List<Area> areas = _view is { Open: true, Area: { } seen } ? [seen] : Grouped(world, now);
        if (_view is { Open: false, Area: { } soon })
            Advance(soon, now, ref left);
        var drawn = new List<(Area Area, RangeLook Look)>();
        foreach (Area area in areas)
        {
            Advance(area, now, ref left);
            if (area.Look is { } look)
                drawn.Add((area, look));
            else   // blocks were added or taken away: what was there stays until the new net lies
                foreach (var old in _drawn)
                    if (!old.Area.View && !areas.Contains(old.Area) && old.Area.Blocks.Intersect(area.Blocks).Any() && !drawn.Contains(old))
                        drawn.Add(old);
        }
        _drawn = drawn;
        if (!drawn.Select(d => d.Look).SequenceEqual(_pictures, ReferenceEqualityComparer.Instance))
            _pictures = drawn.Select(d => d.Look).ToArray();

        void Want(Entity block, int? distance)
        {
            if (!_shown.TryGetValue(block, out Shown? s))
                _shown[block] = s = new Shown();
            s.WantedMs = now;
            if (distance is { } d)
                s.Distance = d;
            if (s.LookedMs == 0 || now - s.LookedMs > 1000)
            {
                s.LookedMs = now;
                LookAt(block, s, readDistance: distance == null, now);
            }
        }
    }

    /// <summary>The blocks with Show Range on, those that can touch together.</summary>
    private static List<Area> Grouped(Session world, long now)
    {
        var blocks = _on.Where(b => _shown.GetValueOrDefault(b) is { Fixed: true, Zone: not null }).ToList();
        if (_on.Any(b => _shown.GetValueOrDefault(b) is { Zone: null, Outline: not null }))   // a moment: its outline is on the way
            return _drawn.Where(d => !d.Area.View && d.Area.Blocks.Any(_on.Contains)).Select(d => d.Area).ToList();
        var areas = new List<Area>();
        while (blocks.Count > 0)
        {
            var group = new List<Entity> { blocks[0] };
            blocks.RemoveAt(0);
            for (int i = 0; i < group.Count; i++)
                foreach (Entity b in blocks.Where(b => CanTouch(_shown[group[i]].Zone!, _shown[b].Zone!)).ToList())
                {
                    group.Add(b);
                    blocks.Remove(b);
                }
            Area? area = _areas.Find(a => !a.View && a.Blocks.Length == group.Count && group.All(a.Blocks.Contains));
            if (area == null)
                _areas.Add(area = NewArea(world, group, false));
            area.WantedMs = now;
            areas.Add(area);
        }
        return areas;
    }

    private static bool CanTouch(Zone a, Zone b) =>
        (a.BoundCenter - b.BoundCenter).Length() <= a.BoundRadius + b.BoundRadius + 2 * ClearSettings.MaxDistance;

    private static Area NewArea(Session world, List<Entity> blocks, bool view)
    {
        Shown[] parts = blocks.Select(b => _shown[b]).ToArray();
        return new Area
        {
            World = world, Blocks = blocks.ToArray(), Parts = parts, Zones = parts.Select(p => p.Zone!).ToArray(), View = view,
            Quiet = blocks.Select((b, i) => view && i > 0 && !_on.Contains(b)).ToArray(),
            Name = $"'{parts[0].Name}'" + (parts.Length > 1 ? $" and {parts.Length - 1} more" : ""),
        };
    }

    /// <summary>Overhead View was pressed, or the view has closed.</summary>
    private static void StartView(long now)
    {
        if (_viewSets is { } set)
        {
            _viewSets = null;
            if (_view is { Open: true } v)
                Preview.SetFor(v.Block, SettingsFor(v.Block) with { Distance = set.Metres, Solid = set.Solid, Soft = set.Soft });
        }
        if (_viewClosed)
        {
            _viewClosed = false;
            StopView();
        }
        if (_viewAsk is not { } ask || _open.Block is not { } block || !_open.Id.Equals(ask.Id))
            return;
        _viewAsk = null;
        if (_view != null)
            return;
        Vector3D here = block.Data.GetWorldTransform().Position;
        _view = new View
        {
            Block = block, SinceMs = now, Say = ask.Say,
            Others = _world!.GetEntitiesOfType<FunctionalBlockComponent>()
                .Where(e => e != block && e.TryGet<FunctionalBlockComponent>()?.Definition.Guid == BlockPack.BlockId
                    && (e.Data.GetWorldTransform().Position - here).Length() < 1500).ToArray(),
        };
        _findMs = 0;   // look at the others at once
    }

    private static void StopView()
    {
        _viewWants = null;
        _view = null;
    }

    private static void WatchView(Session world, long now)
    {
        if (_view is not { } view)
            return;
        Shown? s = _shown.GetValueOrDefault(view.Block);
        if (view.Open)
        {
            if (!Alive(view.Block, world) || s is not { Fixed: true })
                TopView.Close("the block is gone or no longer fixed in place");
            return;
        }
        string? no = _open.Block != view.Block ? ""   // the terminal was closed first
            : s is { LookedMs: > 0, Fixed: false } ? "No net here: the block is not on something fixed in place."
            : view.Area is { Voxels: null, Parts.Length: > 0, Stale: true } ? "No net here: there is no planet."
            : now - view.SinceMs > 15_000 ? "The net did not get ready, please try again." : null;
        if (no != null)
        {
            Log.Write($"Top view not opened: {(no == "" ? "the terminal was closed first" : no)}");
            StopView();
            if (no != "")
                view.Say(no);
        }
        else if (view.Area == null)
        {
            if (s is { Zone: { } zone } && (now - view.SinceMs > 5000 || view.Others.All(o => !Alive(o, world) || _shown.GetValueOrDefault(o) is { LookedMs: > 0, Outline: null })))
                view.Area = AreaFor(view, zone);
        }
        else if (view.Area.Ready)
        {
            view.Open = true;
            RangeLook look = view.Area.Look!;
            Log.Write($"Top view: net ready {now - view.SinceMs} ms after the button; {view.Area.Parts.Length} block(s) near enough to touch, {look.Blocks} drawn.");
            TopView.Open(From(s!, view.Area, look));
        }

        Area AreaFor(View view, Zone zone)
        {
            var near = new List<Entity> { view.Block };
            double wide = Sideways(zone, Middle(view.Block));
            double window = TopView.Sees(Sessions.Client!, wide);
            var others = view.Others.Where(o => Alive(o, world) && _shown.GetValueOrDefault(o) is { Fixed: true, Zone: { } z } part && (part.Active || _on.Contains(o))
                && (z.BoundCenter - zone.BoundCenter).Length() - z.BoundRadius - part.Distance < window).ToList();
            for (int i = 0; i < near.Count; i++)
                foreach (Entity o in others.Where(o => _on.Contains(o) || CanTouch(_shown[near[i]].Zone!, _shown[o].Zone!)).ToList())
                {
                    near.Add(o);
                    others.Remove(o);
                }
            Area area = NewArea(world, near, true);
            area.Window = window;
            area.WantedMs = now;
            if (_areas.Find(a => a.View && a.Blocks.SequenceEqual(area.Blocks) && Math.Abs(a.Window - window) < 1) is { } known)
            {   // looked at a moment ago: its ground is still known
                known.WantedMs = now;
                if (!known.Quiet.AsSpan().SequenceEqual(area.Quiet))
                    known.Stale = known.Stale || known.Field != null;
                area.Quiet.CopyTo(known.Quiet, 0);
                return known;
            }
            _areas.Add(area);
            return area;
        }

        static double Sideways(Zone zone, Vector3D block) => zone.BoundRadius + (zone.BoundCenter - block).Length();

        static Vector3D Middle(Entity block)
        {
            CubeBlockComponent cube = block.Get<CubeBlockComponent>();
            WorldTransform at = cube.Grid.GetWorldTransform(Vector3I.Zero);
            var (low, high) = Clearing.Metres(cube);
            return at.Position + (Vector3D)(at.Orientation * ((low + high) * 0.5f));
        }

        static TopView.Target From(Shown on, Area area, RangeLook look)
        {
            Vector3D block = Middle(area.Blocks[0]);
            Vector3 up = Vector3.Normalize((Vector3)(block - area.Planet));
            Zone zone = on.Zone!;
            Vector3 x = zone.Inverse * up;   // up as the structure sees it
            float top = zone.Cells.Max(c => Vector3.Dot(x, c.Center) + Math.Abs(x.X) * c.Half.X + Math.Abs(x.Y) * c.Half.Y + Math.Abs(x.Z) * c.Half.Z);
            ClearSettings now = SettingsFor(area.Blocks[0]);
            return new(on.Name, block, up, top + Vector3.Dot((Vector3)(zone.Origin - block), up), Sideways(zone, block), look, now.Distance, now.Solid, now.Soft);
        }
    }

    /// <summary>The preview waiting for the block, else what it is set to.</summary>
    internal static ClearSettings SettingsFor(Entity block) =>
        Preview.PendingOf(block) ?? (block.TryGet<FunctionalBlockComponent>() is { } b && ClearSettings.TryRead(b.DisplayName.RawText, out ClearSettings set) ? set : ClearSettings.Default);

    private static Entity? Find(Session world, EntityId id) =>
        world.SessionComponents.Components.OfType<ISecureEntityIds>().FirstOrDefault()?.TryGetEntity(id, null);

    private static long _gatheredMs;

    /// <summary>Once a second: is the block on a fixed structure, and did the structure change?</summary>
    private static void LookAt(Entity entity, Shown s, bool readDistance, long now)
    {
        s.Fixed = false;
        if (!Alive(entity, _world!))
            return;
        FunctionalBlockComponent? block = entity.TryGet<FunctionalBlockComponent>();
        if (block == null || block.Definition.Guid != BlockPack.BlockId)
            return;
        ClearSettings settings = ClearSettings.TryRead(block.DisplayName.RawText, out ClearSettings set) ? set : ClearSettings.Default;
        s.Active = settings.On;
        if (readDistance || s.Distance == 0)
            s.Distance = Math.Max(1, SettingsFor(entity).Distance);   // a preview waiting: its distance (the net needs at least 1 m)
        CubeBlockComponent cube = block.Entity.Get<CubeBlockComponent>();
        CubeGridComponent grid = cube.Grid;
        if (grid.Entity.TryGet<GridPhysicsComponent>()?.GridMotionType != BodyArgs.Motion.Static)
            return;   // a ship: it clears nothing there
        s.Fixed = true;
        int version = (int)grid.CubeBlockStorage.Version;
        if (version == s.Version || s.Outline != null || s.Zone != null && now - _gatheredMs < 5000)
            return;
        s.Version = version;
        s.Name = $"{grid.DisplayName}";
        _gatheredMs = now;
        long t0 = Stopwatch.GetTimestamp();
        var blocks = new List<(Vector3, Vector3)>();
        foreach (CubeBlockComponent? b in grid.CubeBlockStorage.GetAllCubeBlocks())
            if (b != null)
                blocks.Add(Clearing.Metres(b));
        if (blocks.Count == 0)
            blocks.Add(Clearing.Metres(cube));
        double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        if (ms > 10)
            Log.Write($"Range net: looked at {blocks.Count} blocks of '{s.Name}' in {ms:F0} ms.");
        WorldTransform at = grid.GetWorldTransform(Vector3I.Zero);
        s.Outline = Task.Run(() => Structure(at, Zone.Cover(blocks)));
    }

    private static Zone Structure(WorldTransform at, Zone.Cell[] cells)
    {
        Vector3 low = new(float.MaxValue), high = new(float.MinValue);
        foreach (Zone.Cell c in cells) { low = Vector3.Min(low, c.Center - c.Half); high = Vector3.Max(high, c.Center + c.Half); }
        return new Zone
        {
            Origin = at.Position, Inverse = Quaternion.Inverse(at.Orientation), Cells = cells, Distance = 0, Solid = true, Soft = true,
            BoundCenter = at.Position + (Vector3D)(at.Orientation * ((low + high) * 0.5f)),
            BoundRadius = ((high - low) * 0.5f).Length(),
        };
    }

    /// <summary>Reads a little ground, and has the net laid when it is time.</summary>
    private static void Advance(Area s, long now, ref double left)
    {
        if (s.Work is { IsCompleted: true } done)
        {
            s.Work = null;
            s.Look = done.GetAwaiter().GetResult();   // throws what the worker threw
        }
        if (s.Work == null)
        {
            bool fits = s.Field != null;
            for (int i = 0; i < s.Parts.Length; i++)
                if (!ReferenceEquals(s.Parts[i].Zone, s.Zones[i]))
                {
                    s.Zones[i] = s.Parts[i].Zone!;
                    s.Stale = true;
                    fits = fits && s.Field!.Take(i, s.Zones[i]);
                }
            if (!fits && (s.Voxels != null || !s.Stale || s.Laid != null))   // not again and again where there is no planet
                StartField(s);
        }
        if (s.Field is not { } field)
            return;

        int[] distances = s.Distances();
        int need = field.RingsFor(distances);
        if (left > 0 && field.RingsRead <= field.Rings)   // all of it, for when the slider moves
            Read(s, field, field.Rings + 1, ref left);
        // First as soon as the ground for these ranges is known.
        if (s.Work == null && field.RingsRead >= need && (s.Stale || s.Laid == null || !s.Laid.AsSpan().SequenceEqual(distances)))
        {
            int rings = field.RingsRead;
            s.Stale = false;
            s.Laid = distances;
            s.Work = Task.Run(() => field.Build(distances, 0, rings));
        }
        if (s.Work == null && s.Look is { } look && !ReferenceEquals(look, s.Logged) && now - s.LoggedMs > 2000)
        {
            s.LoggedMs = now;
            s.Logged = look;
            Log.Write($"Range net on {s.Name}: {look.Blocks} block(s) in one net, {look.Distance} m, {look.Net.Length / 2} net lines ({look.Spacing:F1} m apart), {look.Border.Length / 2} border lines, laid in {look.BuildMs:F0} ms; "
                + $"ground {field.Side} x {field.Side} squares of {field.Cell:F1} m.");
        }
    }

    private static void StartField(Area s)
    {
        s.Field = null;
        s.Voxels = null;
        s.Stale = true;
        double best = double.MaxValue;
        Vector3D here = s.Zones[0].BoundCenter;
        foreach (Entity e in s.World.GetEntitiesOfType<VoxelPlanetComponent>())
            if (e.TryGet<VoxelPlanetComponent>() is { } p && p.Data.GetWorldTransform().Position is var at && (at - here).LengthSquared() is var d && d < best)
                (best, s.Voxels, s.Planet) = (d, p, at);
        if (s.Voxels == null)
        {
            Log.Write($"Range net on {s.Name}: no planet here, nothing to lay it on.");
            return;
        }
        Vector3D planet = s.Planet;
        s.Field = new RangeField(s.Zones, s.View ? here : null, s.Window, middle => Vector3.Normalize((Vector3)(middle - planet)));
        s.Square = s.Measured = s.Steps = s.EmptyRings = s.RingHits = 0;
        s.ReadMs = 0;
        s.NoRays = Sessions.Server == null;   // ground as it really is: only on the PC that runs the world
        s.Off.Clear();
    }

    private const float RayAbove = 40;

    /// <summary>
    /// Ground heights, from the middle outwards: the planet's height map, and near the structure, where
    /// the game has the real ground loaded, that one (dug and filled places included).
    /// </summary>
    private static void Read(Area s, RangeField field, int until, ref double left)
    {
        long t0 = Stopwatch.GetTimestamp();
        IPhysics? physics = s.NoRays ? null : s.World.Get<IPhysics>();
        VoxelPlanetComponent planet = s.Voxels!;
        int ring = field.RingsRead, work = 0;
        s.Steps++;
        while (ring < until)
        {
            if (s.Square >= Math.Max(1, 8 * ring))
            {
                field.RingsRead = ++ring;
                s.Square = 0;
                s.EmptyRings = s.RingHits > 0 ? 0 : s.EmptyRings + 1;
                s.RingHits = 0;
                if (s.EmptyRings >= 8 && physics != null && ring * field.Cell > field.Reach)
                {
                    s.NoRays = true;   // past the ground the game has loaded
                    physics = null;
                }
                if (ring == field.Rings + 1)
                    LogRead(s, field);
                continue;
            }
            int i = field.Square(ring, s.Square++);
            if (i < 0 || !field.Wants(i))
                continue;
            int r = i / field.Side, c = i % field.Side;
            float h = MapHeight(planet, field.Point(r, c, 0));
            if (physics != null && !float.IsNaN(h))
            {
                float real = RealHeight(physics, field.Point(r, c, h + RayAbove), -field.Up, h);
                if (!float.IsNaN(real))
                {
                    if (s.Off.Count < 2000)
                        s.Off.Add(real - h);
                    h = real;
                    s.RingHits++;
                    s.Measured++;
                }
            }
            field.H[i] = h;
            if ((++work & 15) == 0 && Stopwatch.GetElapsedTime(t0).TotalMilliseconds > left)
                break;
        }
        double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        s.ReadMs += ms;
        left -= ms;
    }

    private static void LogRead(Area s, RangeField field)
    {
        s.Off.Sort();
        Log.Write($"Range net on {s.Name}: ground read, {s.ReadMs:F0} ms over {s.Steps} steps, {s.Measured} squares from the real ground"
            + (s.Off.Count > 0 ? $" (real minus map: middle {s.Off[s.Off.Count / 2]:F2} m, 10-90 % {s.Off[s.Off.Count / 10]:F2} to {s.Off[s.Off.Count * 9 / 10]:F2} m)." : "."));
    }

    /// <summary>Metres above this point (below = negative) where the planet's own surface is.</summary>
    private static float MapHeight(VoxelPlanetComponent planet, Vector3D at)
    {
        if (!planet.QuerySurfacePosition(planet.WorldToLocalPosition(at), out Keen.VRage.Voxels.Storage.Planet.SampledPlanetPosition spot))
            return float.NaN;
        float h = -spot.SurfaceDepth * planet.VoxelSize;
        return float.IsFinite(h) ? h : float.NaN;
    }

    private static float RealHeight(IPhysics physics, Vector3D top, Vector3 down, float map)
    {
        using Buffer<SweepQueryHit> hits = default;
        var args = new RayCastArgs { Position = top, Direction = down * (2 * RayAbove) };
        physics.CastRay(hits, in args, CollisionPreset.Default);
        double ground = double.MaxValue;
        foreach (SweepQueryHit hit in hits.Data)
            if (hit.Fraction < ground && IsGround(Entity.TryGetFromDataEntity((Scene: _scene!, Entity: hit.Body))))
                ground = hit.Fraction;
        return ground > 1 ? float.NaN : (float)(map + RayAbove - ground * 2 * RayAbove);
    }

    private static bool IsGround(Entity? e) =>
        e == null || e.TryGet<PlanetFloraSectorPhysicsComponent>() == null && e.TryGet<FloraEntityPhysicsComponent>() == null
            && e.TryGet<GridPhysicsComponent>() == null && e.TryGet<CubeGridComponent>() == null
            && e.TryGet<CharacterComponent>() == null && e.TryGet<Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.Wheels.WheelColliderComponent>() == null;

    // ------------------------------------------------------------ the client's frame

    private static UI3DSessionComponent? _ui;
    private static readonly Action _draw = Draw;
    private static double _sumMs, _maxMs;
    private static int _frames, _lines;
    private static long _sinceMs, _lastMs;

    /// <summary>Harmony postfix on UI3DSessionComponent.UpdateTransform (the only moment when lines can be drawn in the world).</summary>
    public static void DrawPostfix(UI3DSessionComponent __instance)
    {
        if (_pictures.Length == 0 && InTheWay.Now is not { Lines.Length: > 0 })
            return;
        _ui = __instance;
        Hooks.Range.Run(_draw);
    }

    private static void Draw()
    {
        UI3DSessionComponent ui = _ui!;
        long t0 = Stopwatch.GetTimestamp();
        _lines = 0;
        // From above the trees would hide it.
        var depth = TopView.IsOpen ? UI3DSessionComponent.DepthBehavior.Both : UI3DSessionComponent.DepthBehavior.InFront;
        TopView.Check(ui.CameraTransform);
        foreach (RangeLook look in _pictures)
        {
            Lines(ui, look.Net, NetColor, NetWidth, depth);
            Lines(ui, look.Border, BorderColor, BorderWidth, depth);
        }
        if (InTheWay.Now is { } way)   // seen through everything: it has to be found
            Lines(ui, way.Lines, WayColor, WayWidth, UI3DSessionComponent.DepthBehavior.Both);
        double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long now = Environment.TickCount64;
        if (now - _lastMs > 500)
        {   // the first frame after a pause
            (_sinceMs, _frames, _sumMs, _maxMs) = (now, 0, 0, 0);
        }
        _lastMs = now;
        _frames++;
        _sumMs += ms;
        _maxMs = Math.Max(_maxMs, ms);
        if (now - _sinceMs >= 5000)
        {
            Log.Write($"Range net LOAD: {_pictures.Length} net(s), {_lines} lines, draw {_sumMs / _frames:F2} ms average / {_maxMs:F2} ms max per frame, {_frames * 1000.0 / (now - _sinceMs):F0} frames/s.");
            (_sinceMs, _frames, _sumMs, _maxMs) = (now, 0, 0, 0);
        }
    }

    private static void Lines(UI3DSessionComponent ui, Vector3D[] points, ColorSRGB color, float width, UI3DSessionComponent.DepthBehavior depth)
    {
        for (int i = 0; i + 1 < points.Length; i += 2)
            ui.DrawLine(points[i], color, points[i + 1], color, width, depth);
        _lines += points.Length / 2;
    }
}
