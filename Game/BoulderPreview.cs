using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Render.Contracts;
using Keen.VRage.Render.Data;
using Keen.VRage.Voxels.Client.Components;
using Keen.VRage.Voxels.Components;
using SE2Core;
using Vector3 = Keen.VRage.Library.Mathematics.Vector3;
using Vector3D = Keen.VRage.Library.Mathematics.Vector3D;

namespace SE2FloraController.Game;

/// <summary>
/// Live preview, big boulders (user go 2026-12-22): small rocks, boulders and flora are one problem, so a
/// big boulder (32 m+, a voxel body of its own) whose middle is inside the waiting preview's ring (the same
/// test as Clearing.RemoveBoulders; Solid only) vanishes too: picture (the Visible flag of its pieces, this
/// PC) and collision (VoxelPhysicsComponent, both worlds). The game builds a boulder's collider in chunks, on
/// demand, when something moving comes near (OnPredictedChunkEntered). Hide: its chunks are released the
/// game's own way (ReleaseChunk) and new ones are skipped - the prefix returns false ONLY for a hidden boulder.
/// Show: the chunks that something is near are built again (MaterializeChunk). Activate then removes it for
/// real as before. Call only from the world's step (Scene.Tick postfix).
/// </summary>
internal static class BoulderPreview
{
    internal static FieldInfo? Chunks, PendingMaterialize;   // VoxelPhysicsComponent._chunks, _pendingMaterialize
    internal static MethodInfo? Materialize, Release;        // MaterializeChunk(chunk, deadline), ReleaseChunk(chunk)
    private static FieldInfo? _refCount;                     // ChunkReference.ReferenceCounter
    private static object? _now;                             // TaskDeadline.Now

    private sealed class Held
    {
        public required Entity Entity;
        public VoxelRenderComponent? Render;
        public VoxelPhysicsComponent? Physics;
        public readonly HashSet<Vector3I> Entered = new();   // chunks something is near: built again on show
    }

    /// <summary>Hidden boulders' physics, for the prefixes (any world).</summary>
    private static readonly ConcurrentDictionary<VoxelPhysicsComponent, Held> _byPhysics = new();

    private sealed class World
    {
        public readonly Dictionary<Entity, Held> Held = new();
        public object? Zone;
        public float Distance;
        public long ScanMs;
    }
    private static readonly ConcurrentDictionary<Session, World> _worlds = new();

    public static bool Ready()
    {
        if (_now != null)
            return true;
        if (Chunks == null || PendingMaterialize == null || Materialize == null || Release == null)
            return false;
        Type chunkRef = Chunks.FieldType.GetGenericArguments()[1];
        _refCount = chunkRef.GetField("ReferenceCounter", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Type deadline = Materialize.GetParameters()[1].ParameterType;
        const BindingFlags s = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        _now = deadline.GetProperty("Now", s)?.GetValue(null) ?? deadline.GetField("Now", s)?.GetValue(null);
        if (_refCount == null || _now == null)
            Log.Write("Preview boulders: game code changed (ReferenceCounter / TaskDeadline.Now not found), boulders stay.");
        return _refCount != null && _now != null;
    }

    // ------------------------------------------------------------ the picture

    internal static FieldInfo? Clipmap, LowClipmap;                         // VoxelRenderComponent._clipmap, _lowResClipmap (its copy for the light)
    internal static FieldInfo? ClipmapLock, Parts;                          // VoxelClipmap._lock, _parts (every VoxelCell: a piece of the picture)
    internal static FieldInfo? CellClipmap, CellVisible, CellModel, CellGrass;   // VoxelCell._voxel, _visible, _modelEntity, _grassEntity
    private static bool _pictureFailed;

    /// <summary>Clipmaps of hidden boulders, for ApplyPostfix.</summary>
    private static readonly ConcurrentDictionary<object, byte> _hiddenClipmaps = new();

    /// <summary>
    /// A boulder's picture off or on: the Visible flag of each piece, as VoxelCell.ApplyTransition sets it. The
    /// game's own VoxelRenderComponent.SetVisible does not do: it crashes on empty cells, and it only notes a wish
    /// that is applied when a piece gets a new mesh, never for a boulder that just stands there (seen 2026-12-22).
    /// The clipmap keeps working as always; pieces it swaps while hidden go off in ApplyPostfix.
    /// Returns how many pieces it switched, -1: failed.
    /// </summary>
    private static int SetPicture(VoxelRenderComponent render, bool on)
    {
        try
        {
            int n = 0;
            foreach (FieldInfo field in new[] { Clipmap!, LowClipmap! })
            {
                if (field.GetValue(render) is not { } clipmap)
                    continue;
                if (on)
                    _hiddenClipmaps.TryRemove(clipmap, out _);
                else
                    _hiddenClipmaps[clipmap] = 0;
                var gate = (System.Threading.Lock)ClipmapLock!.GetValue(clipmap)!;
                lock (gate)
                    foreach (object cell in (IEnumerable)Parts!.GetValue(clipmap)!)
                        if (CellVisible!.GetValue(cell) is true && SetCell(cell, on))   // not shown by the game yet: ApplyTransition does it
                            n++;
            }
            return n;
        }
        catch (Exception ex)
        {
            if (!_pictureFailed)
                Log.Write($"Preview boulder picture {(on ? "on" : "off")} failed: {ex}");
            _pictureFailed = true;
            return -1;
        }
    }

    private static bool SetCell(object cell, bool on)
    {
        if (CellGrass!.GetValue(cell) is GrassEntity { IsValid: true } grass)
            grass.SetOpacity(on ? 1 : 0);
        if (CellModel!.GetValue(cell) is not ModelEntity { IsValid: true } model)
            return false;
        model.SetRenderFlagsState(RenderFlags.Visible, on);
        return true;
    }

    /// <summary>Postfix on VoxelCell.ApplyTransition: a piece the game just switched on for a hidden boulder goes off in the same frame.</summary>
    public static void ApplyPostfix(object __instance)
    {
        if (_hiddenClipmaps.IsEmpty)
            return;
        try
        {
            if (CellClipmap!.GetValue(__instance) is { } clipmap && _hiddenClipmaps.ContainsKey(clipmap))
                SetCell(__instance, false);
        }
        catch (Exception ex)
        {
            if (!_pictureFailed)
                Log.Write($"Preview boulder picture (new piece) failed: {ex}");
            _pictureFailed = true;
        }
    }

    // ------------------------------------------------------------ the game's chunk triggers

    /// <summary>Prefix on VoxelPhysicsComponent.OnPredictedChunkEntered: skips ONLY for a boulder we hide.</summary>
    public static bool EnterPrefix(VoxelPhysicsComponent __instance, Vector3I chunk)
    {
        if (_byPhysics.IsEmpty || !_byPhysics.TryGetValue(__instance, out Held? h))
            return true;
        lock (h) h.Entered.Add(chunk);
        return false;
    }

    /// <summary>Void prefix on OnPredictedChunkExited: nothing is near that chunk any more.</summary>
    public static void ExitPrefix(VoxelPhysicsComponent __instance, Vector3I chunk)
    {
        if (!_byPhysics.IsEmpty && _byPhysics.TryGetValue(__instance, out Held? h))
            lock (h) h.Entered.Remove(chunk);
    }

    // ------------------------------------------------------------ the world's step

    /// <summary>
    /// One world's step. zone null: no preview waits (or Soft only, or 0 m) - everything back.
    /// label: "this PC" or "server world", for the log.
    /// </summary>
    public static void Tick(Session world, Zone? zone, float distance, string label)
    {
        if (!Ready())
            return;
        World w = _worlds.GetOrAdd(world, _ => new World());
        if (zone == null)
        {
            if (w.Held.Count > 0)
                ShowAll(w, label);
            w.Zone = null;
            return;
        }
        // Something may have built a chunk another way (the game's preloading): release it again.
        foreach (Held h in w.Held.Values)
            if (h.Physics != null && Chunks!.GetValue(h.Physics) is IDictionary { Count: > 0 })
                ReleaseChunks(h);
        long now = Environment.TickCount64;
        if (ReferenceEquals(zone, w.Zone) && distance == w.Distance && now - w.ScanMs < 1000)
            return;
        bool report = !ReferenceEquals(zone, w.Zone) || distance != w.Distance;
        w.Zone = zone;
        w.Distance = distance;
        w.ScanMs = now;
        Scan(world, w, zone, distance, label, report);
    }

    private static void Scan(Session world, World w, Zone zone, float distance, string label, bool report)
    {
        var wanted = new HashSet<Entity>();
        int total = 0, manual = 0, dirty = 0, noId = 0, noVoxels = 0;
        var near = report ? new List<(double Away, string Text)>() : null;
        foreach (Entity e in world.GetEntitiesOfType<PlanetEntityComponent>())
        {
            if (e.TryGet<PlanetEntityComponent>() is not { } boulder)
                continue;
            total++;
            var voxels = e.TryGet<VoxelStorageComponentBase>();
            if (boulder.Id is { } bid && BoulderReturn.IsLive(bid))
                continue;   // ours, back live in this preview (Game\BoulderReturn.cs)
            string? skip = boulder.IsManual ? "placed by hand" : boulder.IsDirty ? "dug into" : boulder.Id == null ? "no id"
                : voxels is not { Storage: not null } ? "no voxel body" : null;
            if (skip != null)
            {
                switch (skip) { case "placed by hand": manual++; break; case "dug into": dirty++; break; case "no id": noId++; break; default: noVoxels++; break; }
                if (near != null && voxels is { Storage: not null } v)
                {
                    Vector3D c = Clearing.BoulderMiddle(v);
                    near.Add(((c - zone.BoundCenter).Length(), $"{v.Storage.Size.X * v.VoxelSize:F0} m at {(c - zone.BoundCenter).Length():F0} m from the block area's middle, skipped: {skip}"));
                }
                continue;
            }
            Vector3D center = Clearing.BoulderMiddle(voxels!);
            // The preview's outline is the structure itself (distance 0): the distance must be added here.
            bool inside = zone.MayTouch(center, distance) && zone.Contains(center, Vector3.Zero, distance);
            if (inside)
                wanted.Add(e);
            near?.Add(((center - zone.BoundCenter).Length(), $"{voxels.Storage!.Size.X * voxels.VoxelSize:F0} m at {(center - zone.BoundCenter).Length():F0} m from the block area's middle, middle {(inside ? "inside" : "outside")} the ring"));
        }
        if (near != null)
            Log.Write($"Preview boulder scan ({label}, {distance} m): {total} big boulders in the world, {wanted.Count} with the middle inside; skipped {manual} placed by hand, {dirty} dug into, {noId} without id, {noVoxels} without voxel body. Nearest: "
                + (near.Count == 0 ? "none" : string.Join("; ", near.OrderBy(n => n.Away).Take(3).Select(n => n.Text))) + ".");
        int hidden = 0, pictures = 0, solid = 0, shown = 0;
        foreach (Entity e in wanted)
        {
            if (w.Held.ContainsKey(e))
                continue;
            var h = new Held { Entity = e, Render = e.TryGet<VoxelRenderComponent>(), Physics = e.TryGet<VoxelPhysicsComponent>() };
            w.Held[e] = h;
            hidden++;
            if (h.Render != null)
            {
                int pieces = SetPicture(h.Render, false);
                if (pieces > 0) pictures += pieces;
            }
            if (h.Physics != null)
            {
                _byPhysics[h.Physics] = h;
                ReleaseChunks(h);
                solid++;
            }
        }
        foreach (Entity e in w.Held.Keys.Where(k => !wanted.Contains(k)).ToList())
        {
            Show(w.Held[e]);
            w.Held.Remove(e);
            shown++;
        }
        if (hidden + shown > 0)
            Log.Write($"Preview boulders ({label}): {hidden} hidden ({pictures} picture pieces off, {solid} colliders), {shown} shown again, {w.Held.Count} hidden now.");
    }

    /// <summary>The boulder's collider chunks go, the way the game lets go of a chunk nothing is near.</summary>
    private static void ReleaseChunks(Held h)
    {
        VoxelPhysicsComponent physics = h.Physics!;
        if (Chunks!.GetValue(physics) is IDictionary chunks && chunks.Count > 0)
        {
            var keys = new List<Vector3I>();
            foreach (object k in chunks.Keys)
                keys.Add((Vector3I)k);
            foreach (Vector3I k in keys)
            {
                lock (h) h.Entered.Add(k);
                _refCount!.SetValue(chunks[k], 1);   // one release takes it whatever held it
                Release!.Invoke(physics, [k]);
            }
        }
        if (PendingMaterialize!.GetValue(physics) is IDictionary { Count: > 0 } pending)
        {
            foreach (object k in pending.Keys)
                lock (h) h.Entered.Add((Vector3I)k);
            pending.Clear();
        }
    }

    private static void Show(Held h)
    {
        try
        {
            if (h.Physics != null)
                _byPhysics.TryRemove(h.Physics, out _);
            if (h.Entity.Scene == null)
            {
                if (h.Render != null)   // gone meanwhile (Activate removed it), its pieces with it
                    foreach (FieldInfo field in new[] { Clipmap!, LowClipmap! })
                        if (field.GetValue(h.Render) is { } clipmap)
                            _hiddenClipmaps.TryRemove(clipmap, out _);
                return;
            }
            if (h.Render != null)
                SetPicture(h.Render, true);
            if (h.Physics != null)
            {
                List<Vector3I> chunks;
                lock (h) chunks = h.Entered.ToList();
                foreach (Vector3I c in chunks)
                    Materialize!.Invoke(h.Physics, [c, _now]);
            }
        }
        catch (Exception ex) { Log.Write($"Preview boulder show failed: {ex.GetType().Name}: {ex.Message}"); }
    }

    private static void ShowAll(World w, string label)
    {
        int n = w.Held.Count;
        foreach (Held h in w.Held.Values)
            Show(h);
        w.Held.Clear();
        Log.Write($"Preview boulders ({label}): {n} shown again (preview ended).");
    }

    /// <summary>The world is about to be destroyed: forget everything (the boulders die with it).</summary>
    public static void Reset()
    {
        _byPhysics.Clear();
        _hiddenClipmaps.Clear();
        _worlds.Clear();
    }
}
