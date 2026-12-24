using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;
using Keen.Game2.Client.GameSystems.PlayerControl;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.Physics.Data;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Collections;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Multiplayer.SecureIds;
using Keen.VRage.Render.Contracts;
using Keen.VRage.Voxels.Client.Components;
using Keen.VRage.Voxels.Client.Storage.Planet.PlanetEnvironment;
using Keen.VRage.Voxels.Components.Flora;
using Keen.VRage.Voxels.Definitions.Flora;
using Keen.VRage.Voxels.Storage.Planet.PlanetEnvironment;
using SE2Core;
using Vector3 = Keen.VRage.Library.Mathematics.Vector3;
using Vector3D = Keen.VRage.Library.Mathematics.Vector3D;

namespace SE2FloraController.Game;

/// <summary>
/// The live preview (user's design 2026-12-22). The slider and Solid / Soft / Both only PREVIEW; nothing is real
/// until Activate. While Show Preview or Overhead View is on for the block, plants vanish or come back live.
/// Pictures: the renderer's own add/remove calls on this PC. STEP 2 (collision, Game\Collision.cs): a hidden plant's
/// collider goes too and a returned one's comes back, in both worlds' copies. Nothing here is saved or sent.
/// Plants given back on Activate come back live (ReturnLive): off the destroyed lists, picture and collider back. Leaving the ring starts a 30 s
/// countdown (toast); at 0 the preview ends and everything is back to the last Activated setting.
///
/// Two threads: the server world's step keeps the preview itself (ServerTick); the client world's step changes
/// the pictures and runs the countdown (ClientTick).
/// </summary>
internal static class Preview
{
    internal static FieldInfo? Sectors, RenderSector;   // PlanetFloraComponent._sectors, LogicalFloraClientSector._renderSector
    internal static MethodInfo? MakePicture;            // LogicalFloraClientSectorObjectBuilder.SpawnInstance
    internal static FieldInfo? Pictures;                // the same builder's _renderInstances

    /// <summary>A plant's picture. The game makes none for a plant that was on the removed list when its sector loaded (a world
    /// load, or flying back to the place), so it is made here the game's own way.</summary>
    private static bool PictureOf(LogicalFloraClientSector sector, short index, out FloraSectorEntity.FloraInstance picture, out bool made)
    {
        made = false;
        foreach (FloraSectorEntity.FloraInstance r in sector.Builder.RenderInstances)
            if (r.InstanceId == index)
            {
                picture = r;
                return true;
            }
        picture = default;
        foreach (FloraItemInstance item in sector.Builder.Instances)
            if (item.Index == index)
            {
                if (!float.IsFinite(item.Scale) || item.Scale <= 0)
                    return false;
                picture = (FloraSectorEntity.FloraInstance)MakePicture!.Invoke(sector.Builder, [item, Clearing.GetDefinition!.Invoke(sector.Builder, [item])])!;
                return made = true;
            }
        return false;
    }

    /// <summary>The game only takes a picture away (plant cut down) when it is in its own list.</summary>
    private static void KeepPicture(LogicalFloraClientSector sector, FloraSectorEntity.FloraInstance picture)
    {
        var list = (Keen.VRage.Library.Memory.Buffer<FloraSectorEntity.FloraInstance>)Pictures!.GetValue(sector.Builder)!;
        list.Add(picture);
        Pictures.SetValue(sector.Builder, list);
    }

    internal static FieldInfo? ClientRemoved;           // PlanetFloraClientComponent._removedItems (step 2)

    // ------------------------------------------------------------ step 2: collision (both worlds) and live returns

    /// <summary>A collider change for the server world's copy. Guard: skip if the game has removed the plant meanwhile.</summary>
    private readonly record struct Op(SectorId Sector, short Index, bool Show, bool Guard);
    private static readonly ConcurrentQueue<Op> _serverOps = new();
    private static readonly ConcurrentQueue<FloraItemId> _returns = new(), _clientReturns = new();

    /// <summary>Plants Clearing has taken off the destroyed list (engine thread): collision and pictures come back in the worlds' steps.</summary>
    public static void ReturnLive(List<FloraItemId> ids)
    {
        foreach (FloraItemId id in ids)
            _returns.Enqueue(id);
    }

    private static bool Collides => Hooks.Collide.On && Collision.Ready();

    /// <summary>One plant's collider on this PC's copy now, and on the server's copy in its step.</summary>
    private static void Collide(Session client, Cache c, short index, bool show, bool guard)
    {
        if (!Collides)
            return;
        try
        {
            SectorId sector = c.Sector.Builder.SectorId;
            if (Collision.Find(client, sector) is { } physics)
            {
                if (!show)
                    Collision.Hide(physics, index);
                else if (Collision.Item(physics, index, out FloraItemInstance item) && !(guard && Removed(c, item)))
                    Collision.Show(physics, item);
            }
            _serverOps.Enqueue(new Op(sector, index, show, guard));
        }
        catch (Exception ex) { Fail(ex); }
    }

    private static int _failures;
    private static void Fail(Exception ex)
    {
        if (++_failures <= 5)
            Log.Write($"Giving back failed: {ex.GetType().Name}: {ex.Message}");
    }

    /// <summary>Server world's step: the server's copy of the colliders, and the live returns.</summary>
    private static void ServerCollision(Session world)
    {
        if (!Collides)
        {
            _serverOps.Clear();
            while (_returns.TryDequeue(out FloraItemId r))
                _clientReturns.Enqueue(r);   // pictures still come back; collision on the next load
            return;
        }
        long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < BudgetMs && _serverOps.TryDequeue(out Op op))
        {
            try
            {
                if (Collision.Find(world, op.Sector) is not { } physics)
                    continue;
                if (!op.Show)
                    Collision.Hide(physics, op.Index);
                else if (Collision.Item(physics, op.Index, out FloraItemInstance item)
                    && !(op.Guard && physics.Builder.Flora is PlanetFloraServerComponent f && (f.DestroyedFloraItems.Contains(item.FloraItemId) || f.SpawnedFloraPrefabs.Contains(item.FloraItemId))))
                    Collision.Show(physics, item);
            }
            catch (Exception ex) { Fail(ex); }
        }
        int solid = 0, far = 0, n = 0;
        while (_returns.TryDequeue(out FloraItemId id))
        {
            n++;
            try
            {
                if (Collision.Find(world, id.SectorId) is { } physics && Collision.Item(physics, id.ItemId, out FloraItemInstance item))
                    solid += Collision.Show(physics, item) ? 1 : 0;
                else
                    far++;
            }
            catch (Exception ex) { Fail(ex); }
            _clientReturns.Enqueue(id);
        }
        if (n > 0)
            Log.Write($"Given back live: {n} plants, {solid} solid again now in the server world, {far} in sectors not loaded (the game builds them whole when they load).");
    }

    /// <summary>Client world's step: given-back plants off this PC's removed list, picture and collider back.</summary>
    private static void ClientReturns(Session client)
    {
        if (_clientReturns.IsEmpty)
            return;
        var floras = new List<PlanetFloraClientComponent>();
        foreach (Entity e in client.GetEntitiesOfType<PlanetFloraClientComponent>())
            if (e.TryGet<PlanetFloraClientComponent>() is { } f)
                floras.Add(f);
        int pictures = 0, solid = 0, n = 0, made = 0;
        var unseen = new Dictionary<LogicalFloraClientSector, PlanetFloraClientComponent>();   // sectors the game never drew: everything in them was gone
        while (_clientReturns.TryDequeue(out FloraItemId id))
        {
            n++;
            try
            {
                foreach (PlanetFloraClientComponent flora in floras)
                {
                    if (Sectors!.GetValue(flora) is not System.Collections.IDictionary sectors || !sectors.Contains(id.SectorId))
                        continue;
                    if (ClientRemoved?.GetValue(flora) is HashSetDictionary<SectorId, short> removed)
                        removed.Remove(id.SectorId, id.ItemId);
                    if (sectors[id.SectorId] is not LogicalFloraClientSector sector)
                        continue;
                    Cache? cache = _caches.FirstOrDefault(k => ReferenceEquals(k.Sector, sector));
                    bool drawn = cache != null && cache.Shown.Remove(id.ItemId);   // the preview already shows it: it simply stays
                    if (PictureOf(sector, id.ItemId, out FloraSectorEntity.FloraInstance picture, out bool fresh))
                    {
                        if (fresh)
                        {
                            KeepPicture(sector, picture);
                            made++;
                        }
                        if (drawn)
                            pictures++;
                        else if (RenderSector!.GetValue(sector) is FloraSectorEntity { IsValid: true } render)
                        {
                            render.AddInstance(picture);
                            pictures++;
                        }
                        else if (!sector.IsSpawned)
                            unseen[sector] = flora;
                    }
                    if (Collides && Collision.Find(client, id.SectorId) is { } physics && Collision.Item(physics, id.ItemId, out FloraItemInstance item))
                        solid += Collision.Show(physics, item) ? 1 : 0;
                }
            }
            catch (Exception ex) { Fail(ex); }
        }
        foreach (var (sector, flora) in unseen)
            try
            {
                // Only the removed ones that still have a picture: the game subtracts their number to see if anything is left to draw.
                var gone = new HashSet<short>();
                foreach (FloraSectorEntity.FloraInstance r in sector.Builder.RenderInstances)
                    if (Clearing.KnownRemoved?.Invoke(flora, [new FloraItemId { SectorId = sector.Builder.SectorId, ItemId = r.InstanceId }]) is true)
                        gone.Add(r.InstanceId);
                sector.Spawn(gone);
                if (sector.IsSpawned)
                    pictures += sector.Builder.RenderInstances.Count - gone.Count;
            }
            catch (Exception ex) { Fail(ex); }
        Log.Write($"Given back live on this PC: {n} plants, {pictures} pictures back ({made} made new, {unseen.Count} sectors drawn for the first time), {solid} solid again now.");
    }
    private const int TimerSeconds = 30;
    private const float MinRing = 10;          // the ring for the countdown is never smaller than this (a preview at 0 m)
    private const double BudgetMs = 3;

    // ------------------------------------------------------------ the preview itself (server world's step)

    private sealed record Ask(EntityId? Id, Entity? Block, ClearSettings? Settings);   // Settings null: Activate was pressed
    private static readonly ConcurrentQueue<Ask> _asks = new();

    private sealed class Pending
    {
        public required Entity Block;
        public ClearSettings Settings;
        public Zone? Structure;
        public int Version = -1;
    }
    private static Pending? _pending;
    private static readonly object _lock = new();
    private static (Entity Block, ClearSettings Settings)? _readable;

    /// <summary>What the client side works from. Structure: the structure itself (distance 0).</summary>
    private sealed record Snapshot(object Block, Zone Structure, ClearSettings Settings, bool Pictures);
    private static volatile Snapshot? _snap;
    private static volatile bool _expired;

    /// <summary>The terminal changed the slider or the kind (UI thread).</summary>
    public static void Set(EntityId id, ClearSettings settings) => _asks.Enqueue(new(id, null, settings));

    /// <summary>The Overhead View bar changed it (server world's step).</summary>
    public static void SetFor(Entity block, ClearSettings settings) => _asks.Enqueue(new(null, block, settings));

    /// <summary>Activate was pressed, or the preview is back to the setting (UI thread): the pictures go back to what the game has.</summary>
    public static void Clear(EntityId id) => _asks.Enqueue(new(id, null, null));

    /// <summary>The preview waiting for this block, if any. Any thread.</summary>
    public static ClearSettings? PendingOf(Entity block)
    {
        lock (_lock)
            return _readable is { } r && r.Block == block ? r.Settings : null;
    }

    /// <summary>Is this point inside the ring of a preview that waits for Activate? Any thread (Game\NoBuild.cs).</summary>
    public static bool InsideWaitingRing(Vector3D at)
    {
        Snapshot? s = _snap;
        return s is { Pictures: true } && !ReferenceEquals(s, _ended) && s.Structure.Contains(at, Vector3.Zero, Math.Max(s.Settings.Distance, MinRing));
    }

    /// <summary>Everything a waiting preview may bring back, as points to look around. Returns its block, or null. Engine thread.</summary>
    public static object? Reach(List<Vector3D> points)
    {
        if (_snap is not { } s || ReferenceEquals(s, _ended))
            return null;
        AddReach(s.Structure, points);
        return s.Block;
    }

    public static void AddReach(Zone structure, List<Vector3D> points)
    {
        double r = structure.BoundRadius + ClearSettings.MaxDistance;
        points.Add(structure.BoundCenter - new Vector3D(r, r, r));
        points.Add(structure.BoundCenter + new Vector3D(r, r, r));
    }

    /// <summary>
    /// Vehicles and blocks in the way of what would come back, and with Show Preview on also the blocks that keep
    /// flora away after Activate (Game/InTheWay.cs). Engine thread, once a second.
    /// </summary>
    public static void LookInTheWay()
    {
        Snapshot? s = _snap;
        if (ReferenceEquals(s, _ended))
            s = null;
        var looks = new List<InTheWay.Target>();
        if (s != null)
            looks.Add(new(s.Block, s.Structure, s.Settings, true, s.Pictures));
        foreach (var (entity, structure) in RangePreview.Showing)
            if (entity.Scene != null && entity.TryGet<FunctionalBlockComponent>() is { } block && !ReferenceEquals(block, s?.Block))
                looks.Add(new(block, structure, Clearing.RealSettings(block), false, true));
        InTheWay.Look(looks, _here as Vector3D?);
    }

    private static volatile object? _here;   // this player (a boxed Vector3D), while a preview waits

    /// <summary>The world is about to be destroyed.</summary>
    public static void Stop()
    {
        _asks.Clear();
        _pending = null;
        lock (_lock) _readable = null;
        _snap = null;
        _caches.Clear();
        _counting = false;
        _serverOps.Clear();
        _returns.Clear();
        _clientReturns.Clear();
        _client = null;
        Collision.Reset();
        BoulderPreview.Reset();
    }

    /// <summary>Big boulders in the ring vanish with the plants (Game\BoulderPreview.cs): Solid only.</summary>
    private static void BoulderStep(Session world, Snapshot? s, string label)
    {
        bool waits = s is { Pictures: true } && !ReferenceEquals(s, _ended);
        // Not before the stations around it are known: no boulder on top of a base, not for a moment.
        bool looked = !waits || ReferenceEquals(Obstacles.LookedFor, s!.Block);
        // Server world: deleted big boulders near the block come back live outside the ring (Game\BoulderReturn.cs).
        if (label == "server world" && looked)
            Hooks.BoulderReturns.Run(() => BoulderReturn.Step(waits ? s!.Block : null, waits ? s!.Structure : null, waits ? s!.Settings.Distance : 0, waits && s!.Settings.Solid));
        bool active = waits && s!.Settings.Solid;
        Hooks.PreviewBoulders.Run(() => BoulderPreview.Tick(world, active ? s!.Structure : null, active ? s!.Settings.Distance : 0, label));
    }

    public static void ServerTick(Session world)
    {
        while (_asks.TryDequeue(out Ask? ask))
        {
            Entity? block = ask.Block ?? (ask.Id is { } id ? world.SessionComponents.Components.OfType<ISecureEntityIds>().FirstOrDefault()?.TryGetEntity(id, null) : null);
            if (block == null)
                continue;
            if (ask.Settings is { } s)
            {
                if (_pending?.Block != block)
                {
                    if (_pending != null)
                        Log.Write("Preview: another block's preview started, the old one ended.");
                    _pending = new Pending { Block = block };
                }
                if (_pending.Settings != s)
                    Log.Write($"Preview: {s.Distance} m, {(!s.Solid ? "soft" : s.Soft ? "solid and soft" : "solid")} (nothing real until Activate).");
                _pending.Settings = s;
            }
            else if (_pending?.Block == block)
            {
                _pending = null;
                Log.Write("Preview ended: Activate pressed, or set back to the Activated setting.");
            }
        }
        if (_expired)
        {
            _expired = false;
            if (_pending != null)
                Log.Write($"Preview ended: {TimerSeconds} s outside the ring, back to the Activated setting.");
            _pending = null;
        }
        if (_pending is { } p && !RangePreview.Alive(p.Block, world))
        {
            _pending = null;
            InTheWay.Clear();
            Log.Write("Preview ended: the block is gone.");
        }
        if (_pending is { } q)
            Outline(q);
        lock (_lock)
            _readable = _pending is { } r ? (r.Block, r.Settings) : null;
        Snapshot? snap = _pending is { Structure: { } z } t && t.Block.TryGet<FunctionalBlockComponent>() is { } fb
            ? new Snapshot(fb, z, t.Settings, RangePreview.ShowsPreview(t.Block)) : null;
        if (snap != _snap)
            _snap = snap;
        ServerCollision(world);
        if (!ReferenceEquals(world, _client))
            BoulderStep(world, _snap, "server world");
    }

    /// <summary>The structure's outline, again when it was built on. Null on a ship: nothing is cleared there.</summary>
    private static void Outline(Pending p)
    {
        CubeBlockComponent cube = p.Block.Get<CubeBlockComponent>();
        var grid = cube.Grid;
        int version = (int)grid.CubeBlockStorage.Version;
        if (version == p.Version)
            return;
        p.Version = version;
        p.Structure = RangePreview.OutlineNow(p.Block);
    }

    // ------------------------------------------------------------ pictures and countdown (client world's step)

    private readonly record struct Entry(short Index, FloraItemId Id, Vector3D Center, Vector3 Half, bool Solid, bool Ours);

    private sealed class Cache
    {
        public required LogicalFloraClientSector Sector;
        public required PlanetFloraClientComponent Flora;
        public readonly List<Entry> Entries = new();
        public readonly Dictionary<short, FloraSectorEntity.FloraInstance> Render = new();
        public readonly HashSet<short> Hidden = new(), Shown = new();
        public int Next;
        public bool Done;
    }

    private static readonly List<Cache> _caches = new();
    private static Session? _client;
    private static object? _cachedFor;          // the block the caches were made for
    private static long _sectorsMs;
    private static Snapshot? _applied;          // what the pictures show; null: what the game has
    private static int _applyCache, _applyEntry;
    private static bool _applying;
    private static int _logHidden, _logShown;

    public static void ClientTick(Session client)
    {
        Snapshot? s = _snap;
        if (ReferenceEquals(s, _ended))
            s = null;
        Countdown(client, s);
        _client = client;
        BoulderStep(client, s, "this PC");
        long start = Stopwatch.GetTimestamp();
        if (s is not { Pictures: true })
        {
            if (_applied != null || _caches.Any(c => c.Hidden.Count + c.Shown.Count > 0))
                RevertAll("preview off");
            ClientReturns(client);
            // The next preview looks at the plants afresh: an Activate in between changes which ones this block has cleared.
            _caches.Clear();
            _cachedFor = null;
            return;
        }
        ClientReturns(client);
        if (!ReferenceEquals(_cachedFor, s.Block))
        {
            RevertAll(null);
            _caches.Clear();
            _cachedFor = s.Block;
            _sectorsMs = 0;
        }
        long now = Environment.TickCount64;
        if (now - _sectorsMs > 1000)
        {
            _sectorsMs = now;
            FindSectors(client, s.Structure);
        }
        foreach (Cache c in _caches)
        {
            if (c.Done)
                continue;
            if (!Fill(c, start))
                return;   // out of time: go on next step
            _applying = false;   // new plants to look at: go over everything again
        }
        if (!ReferenceEquals(s, _applied) && (_applied == null || _applied.Settings != s.Settings || !ReferenceEquals(_applied.Structure, s.Structure)))
            _applying = false;
        _applied = s;
        if (!_applying)
        {
            _applying = true;
            _applyCache = _applyEntry = 0;
            _logHidden = _logShown = 0;
        }
        Apply(s, start);
    }

    private static void FindSectors(Session client, Zone structure)
    {
        double reach = structure.BoundRadius + ClearSettings.MaxDistance + 60;
        var alive = new HashSet<LogicalFloraClientSector>();
        foreach (Entity e in client.GetEntitiesOfType<PlanetFloraClientComponent>())
        {
            if (e.TryGet<PlanetFloraClientComponent>() is not { } flora || Sectors!.GetValue(flora) is not System.Collections.IDictionary sectors)
                continue;
            foreach (object? value in sectors.Values)
            {
                if (value is not LogicalFloraClientSector sector)
                    continue;
                BoundingBoxD box = sector.Builder.WorldBounds;
                if (box.Min.X <= box.Max.X)
                {
                    Vector3D c = structure.BoundCenter, nearest = Vector3D.Clamp(c, box.Min, box.Max);
                    if ((nearest - c).Length() > reach)
                        continue;
                }
                alive.Add(sector);
                if (!_caches.Any(k => ReferenceEquals(k.Sector, sector)))
                    _caches.Add(new Cache { Sector = sector, Flora = flora });
            }
        }
        _caches.RemoveAll(c => !alive.Contains(c.Sector));   // gone from the game: nothing left to put back
    }

    /// <summary>Looks at the sector's plants once. Returns false when out of time.</summary>
    private static bool Fill(Cache c, long start)
    {
        var builder = c.Sector.Builder;
        if (c.Next == 0)
            foreach (FloraSectorEntity.FloraInstance r in builder.RenderInstances)
                c.Render[r.InstanceId] = r;
        WorldTransform planet = c.Flora.Entity.Get<WorldTransformComponent>().WorldTransform;
        object? definitions = Clearing.ItemDefinitions!.GetValue(c.Flora);
        var instances = builder.Instances;
        for (; c.Next < instances.Count; c.Next++)
        {
            if ((c.Next & 63) == 63 && Stopwatch.GetElapsedTime(start).TotalMilliseconds >= BudgetMs)
                return false;
            FloraItemInstance item = instances[c.Next];
            FloraItemId id = item.FloraItemId;
            if (GiveBack.Find(id, out GiveBack.Spot spot, out object? owner))
            {
                if (ReferenceEquals(owner, _cachedFor))   // only this block's plants come back
                {
                    if (!c.Render.ContainsKey(item.Index) && PictureOf(c.Sector, item.Index, out var picture, out _))
                        c.Render[item.Index] = picture;
                    c.Entries.Add(new Entry(item.Index, id, spot.Center, spot.Half, spot.Solid, Ours: true));
                }
                continue;
            }
            if (Removed(c, item))
                continue;   // gone for another reason (cut down, knocked loose)
            BoundingBoxD box = ((BoundingBox)Clearing.CalculateBoundingBox!.Invoke(item, [definitions])!).Transform((MatrixD)planet);
            bool solid = ((FloraItemDefinition)Clearing.GetDefinition!.Invoke(builder, [item])!).HasCollider;
            c.Entries.Add(new Entry(item.Index, id, box.Center, (Vector3)(box.Max - box.Min) * 0.5f, solid, Ours: false));
        }
        c.Done = true;
        return true;
    }

    private static bool Removed(Cache c, FloraItemInstance item) =>
        c.Sector.Builder.RemovedInstances.Contains(item.Index) || Clearing.KnownRemoved?.Invoke(c.Flora, [item.FloraItemId]) is true;

    private static void Apply(Snapshot s, long start)
    {
        Zone z = s.Structure;
        ClearSettings set = s.Settings;
        for (; _applyCache < _caches.Count; _applyCache++, _applyEntry = 0)
        {
            Cache c = _caches[_applyCache];
            if (!c.Done)
                return;
            if (RenderOf(c) is not { } render)
                continue;
            for (; _applyEntry < c.Entries.Count; _applyEntry++)
            {
                if ((_applyEntry & 255) == 255 && Stopwatch.GetElapsedTime(start).TotalMilliseconds >= BudgetMs)
                    return;
                Entry e = c.Entries[_applyEntry];
                bool covered = z.MayTouch(e.Center, e.Half.Length() + set.Distance)
                    && z.Contains(e.Center, e.Half, set.Distance) && (set.Solid && set.Soft || (e.Solid ? set.Solid : set.Soft));
                if (e.Ours)
                {
                    bool show = !covered && !Clearing.OthersCover(s.Block, new GiveBack.Spot(e.Center, e.Half, e.Solid));
                    if (show && !c.Shown.Contains(e.Index) && c.Render.TryGetValue(e.Index, out var r))
                    {
                        c.Shown.Add(e.Index);
                        render.AddInstance(r);
                        if (e.Solid) Collide(_client!, c, e.Index, show: true, guard: false);
                    }
                    else if (!show && c.Shown.Remove(e.Index))
                    {
                        render.RemoveInstance(e.Index);
                        if (e.Solid) Collide(_client!, c, e.Index, show: false, guard: false);
                    }
                    if (show) _logShown++;
                }
                else
                {
                    if (covered && c.Hidden.Add(e.Index))
                    {
                        render.RemoveInstance(e.Index);
                        if (e.Solid) Collide(_client!, c, e.Index, show: false, guard: false);
                    }
                    else if (!covered && c.Hidden.Remove(e.Index) && c.Render.TryGetValue(e.Index, out var r))
                    {
                        render.AddInstance(r);
                        if (e.Solid) Collide(_client!, c, e.Index, show: true, guard: true);
                    }
                    if (covered) _logHidden++;
                }
            }
        }
        if (_applyCache == _caches.Count && _applyCache > 0 && _applyEntry == 0)
        {
            Log.Write($"Preview ({set.Distance} m): {_logHidden} plants hidden, {_logShown} back, {(Collides ? "with collision" : "pictures only (collision off)")}, {_caches.Count} sectors looked at.");
            _applyCache++;   // logged; stays finished until something changes
        }
    }

    private static FloraSectorEntity? RenderOf(Cache c) =>
        RenderSector!.GetValue(c.Sector) is FloraSectorEntity { IsValid: true } r ? r : null;

    /// <summary>Every picture back to what the game has. A hidden plant the game has removed since stays away.</summary>
    private static void RevertAll(string? why)
    {
        int hidden = 0, shown = 0;
        foreach (Cache c in _caches)
        {
            if (RenderOf(c) is { } render)
            {
                foreach (short i in c.Hidden)
                    if (!c.Sector.Builder.RemovedInstances.Contains(i) && c.Render.TryGetValue(i, out var r)
                        && Clearing.KnownRemoved?.Invoke(c.Flora, [new FloraItemId { SectorId = c.Sector.Builder.SectorId, ItemId = i }]) is not true)
                    {
                        render.AddInstance(r);
                        hidden++;
                        if (_client != null) Collide(_client, c, i, show: true, guard: true);
                    }
                foreach (short i in c.Shown)
                {
                    render.RemoveInstance(i);
                    shown++;
                    if (_client != null) Collide(_client, c, i, show: false, guard: false);
                }
            }
            c.Hidden.Clear();
            c.Shown.Clear();
        }
        _applied = null;
        _applying = false;
        if (why != null && hidden + shown > 0)
            Log.Write($"Preview pictures put back ({why}): {hidden} plants shown again, {shown} hidden again.");
    }

    // ------------------------------------------------------------ the countdown

    private static bool _counting;
    private static long _outsideMs;
    private static int _shownLeft;
    private static Snapshot? _ended;

    private static Zone? _upFor;
    private static Vector3? _up;

    /// <summary>Away from the nearest planet; null: there is none.</summary>
    private static Vector3? UpAt(Session client, Vector3D at)
    {
        Vector3D? planet = null;
        foreach (Entity e in client.GetEntitiesOfType<PlanetFloraClientComponent>())
            if (e.TryGet<WorldTransformComponent>() is { } t && t.WorldTransform.Position is var p && (planet is not { } best || (p - at).LengthSquared() < (best - at).LengthSquared()))
                planet = p;
        return planet is { } middle && (at - middle).Length() > 1 ? (Vector3)Vector3D.Normalize(at - middle) : null;
    }

    private static void Countdown(Session client, Snapshot? s)
    {
        if (s == null)
        {
            if (_counting)
                HideToast();   // the preview ended during the countdown: its message goes too
            _counting = false;
            return;
        }
        Vector3D? at = client.SessionComponents.Components.OfType<ClientPlayersSessionComponent>().FirstOrDefault()?.LocalPlayerController?.CameraSystem.ObservedEntity?.Data.GetWorldTransform().Position;
        if (at is not { } here)
            return;
        _here = here;
        float ring = Math.Max(s.Settings.Distance, MinRing);
        // Height does not count here (user 2026-12-24): fly up as high as you like for a better view. What is cleared still goes by the real distance.
        if (!ReferenceEquals(_upFor, s.Structure))
            (_upFor, _up) = (s.Structure, UpAt(client, s.Structure.BoundCenter));
        bool inside = _up is { } up ? s.Structure.ContainsAnyHeight(here, up, ring) : s.Structure.Contains(here, Vector3.Zero, ring);
        long now = Environment.TickCount64;
        if (inside)
        {
            if (_counting)
            {
                _counting = false;
                Toast("Back inside the ring: the preview stays.", 2);
                Log.Write("Preview countdown stopped: back inside the ring.");
            }
            return;
        }
        if (!_counting)
        {
            _counting = true;
            _outsideMs = now;
            _shownLeft = -1;
            Log.Write("Preview countdown started: outside the ring.");
        }
        int left = TimerSeconds - (int)((now - _outsideMs) / 1000);
        if (left <= 0)
        {
            _counting = false;
            _ended = s;
            _expired = true;
            RevertAll("countdown ended");
            Toast("Flora preview ended: back to the Activated setting.", 4);
            return;
        }
        if (left != _shownLeft)
        {
            _shownLeft = left;
            Toast($"Flora preview ends in {left} s. Walk back inside the ring or press Activate.", 1.5);
        }
    }

    // ------------------------------------------------------------ toast (own copy; Flora's look)

    private static TextBlock? _toast;
    private static DispatcherTimer? _toastTimer;

    internal static void Toast(string text, double seconds) => Dispatcher.UIThread.Post(() =>
    {
        try
        {
            if (_toast == null)
            {
                var top = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
                if (top == null || OverlayLayer.GetOverlayLayer(top) is not { } layer)
                    return;
                _toast = new TextBlock
                {
                    FontSize = 22, FontWeight = FontWeight.Bold, IsHitTestVisible = false, Padding = new Thickness(16, 8),
                    Foreground = new SolidColorBrush(Color.FromRgb(255, 200, 90)),
                    Background = new SolidColorBrush(Color.FromArgb(200, 20, 22, 26)),
                };
                layer.Children.Add(_toast);
                _toastTimer = new DispatcherTimer();
                _toastTimer.Tick += (_, _) => { _toastTimer!.Stop(); if (_toast != null) _toast.IsVisible = false; };
            }
            _toast.Text = text;
            // Ecosystem: messages follow GPS HUD Control's HUD size, shrunk towards their top middle.
            double size = SE2Ecosystem.HudScale.Factor;
            _toast.RenderTransformOrigin = new RelativePoint(0.5, 0, RelativeUnit.Relative);
            _toast.RenderTransform = new ScaleTransform(size, size);
            _toast.IsVisible = true;
            Center();
            Dispatcher.UIThread.Post(Center, DispatcherPriority.Background);   // laid out only after the first show
            Canvas.SetTop(_toast, 140);
            _toastTimer!.Interval = TimeSpan.FromSeconds(seconds);
            _toastTimer.Stop();
            _toastTimer.Start();
        }
        catch (Exception ex) { Log.Write($"Preview toast failed: {ex.Message}"); }
    });

    private static void HideToast() => Dispatcher.UIThread.Post(() =>
    {
        _toastTimer?.Stop();
        if (_toast != null)
            _toast.IsVisible = false;
    });

    private static void Center()
    {
        if (_toast?.Parent is Control parent)
            Canvas.SetLeft(_toast, Math.Max(0, (parent.Bounds.Width - _toast.DesiredSize.Width) / 2));
    }
}
