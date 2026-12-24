using System.Reflection;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Signals;
using Keen.VRage.Game.Models;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Physics.Colliders;
using Keen.VRage.Voxels.Components.Flora;
using Keen.VRage.Voxels.Definitions.Flora;
using Keen.VRage.Voxels.Storage.Planet.PlanetEnvironment;
using Keen.VRage.Voxels.Utilities;
using SE2Core;

namespace SE2FloraController.Game;

/// <summary>
/// Live preview step 2 (user go 2026-12-22): a plant's collision taken away and put back in the running world.
/// The game keeps each sector's tree and rock colliders in one compound collider plus three private lists
/// (PlanetFloraSectorPhysicsComponent: index -> sub-collider -> data; the builder: index -> physics data).
/// Hide takes a plant out of all of them. Show builds the entry again the way the game does when a sector
/// loads (LogicalFloraSectorObjectBuilder.BuildPhysicsData) and adds it to the compound, so it also works for
/// plants that were already gone when the world loaded. Both worlds have their own copy (server and this PC),
/// so the callers do both. Call only from the world's step (Scene.Tick postfix): the game changes these lists in its jobs.
/// </summary>
internal static class Collision
{
    internal static FieldInfo? PhysicsData, IndexToSub, SubToData;   // builder._instanceIdsToPhysicsData, physics._instanceIndexToSubCollider, physics._subColliderToData
    internal static FieldInfo? Materialized;                       // physics._materializedSubSectors: 16 m cells whose colliders are in the compound now
    internal static PropertyInfo? Environment;                     // builder.PlanetEnvironment (internal)
    internal static MethodInfo? InGrid, GridCell;                  // builder.IsBoundsInPhysicsGrid, GetReadOnlyPhysicsCell
    private delegate ReadOnlySpan<short> CellFn(LogicalFloraSectorObjectBuilder builder, Vector3I cell, out short count);
    private static CellFn? _cell;
    private static MethodInfo? _matContains;
    private static Type? _physicsDataType, _subDataType;
    private static MethodInfo? _mapTryGet, _mapRemove, _mapAdd, _subRemove, _subAdd, _subContains, _dataRemove, _dataAdd;

    public static bool Ready()
    {
        if (_mapAdd != null)
            return true;
        if (PhysicsData == null || IndexToSub == null || SubToData == null || Materialized == null || InGrid == null || GridCell == null)
            return false;
        _cell = GridCell.CreateDelegate<CellFn>();
        _matContains = Materialized.FieldType.GetMethod("ContainsKey");
        Type map = PhysicsData.FieldType, sub = IndexToSub.FieldType, data = SubToData.FieldType;
        _physicsDataType = map.GetGenericArguments()[1];
        _subDataType = data.GetGenericArguments()[1];
        _mapTryGet = map.GetMethod("TryGetValue");
        _mapRemove = map.GetMethods().First(m => m.Name == "Remove" && m.GetParameters().Length == 1);
        _subRemove = sub.GetMethods().First(m => m.Name == "Remove" && m.GetParameters().Length == 2);
        _subContains = sub.GetMethod("ContainsKey");
        _subAdd = sub.GetMethod("Add");
        _dataRemove = data.GetMethods().First(m => m.Name == "Remove" && m.GetParameters().Length == 1);
        _dataAdd = data.GetMethod("Add");
        _mapAdd = map.GetMethod("Add");
        return true;
    }

    /// <summary>Takes the plant's collider out. False when it had none here (soft plant, already gone, sector not built).</summary>
    public static bool Hide(PlanetFloraSectorPhysicsComponent physics, short index)
    {
        if (!Ready() || physics.Builder is not { } builder || physics.Collider is not ICompoundCollider compound)
            return false;
        bool had = false;
        object map = PhysicsData!.GetValue(builder)!;   // Map is a struct: change the boxed copy, write it back
        if ((bool)_mapRemove!.Invoke(map, [index])!)
        {
            PhysicsData.SetValue(builder, map);
            had = true;
        }
        object sub = IndexToSub!.GetValue(physics)!;
        object?[] args = [(int)index, 0u];
        if ((bool)_subRemove!.Invoke(sub, args)!)
        {
            IndexToSub.SetValue(physics, sub);
            uint key = (uint)args[1]!;
            object data = SubToData!.GetValue(physics)!;
            _dataRemove!.Invoke(data, [key]);
            SubToData.SetValue(physics, data);
            compound.RemoveSubColliderList([key]);
            had = true;
        }
        return had;
    }

    /// <summary>Puts the plant's collider back. False when it has none (soft plant) or it is already there.</summary>
    public static bool Show(PlanetFloraSectorPhysicsComponent physics, FloraItemInstance item)
    {
        if (!Ready() || physics.Builder is not { } builder || physics.Collider is not ICompoundCollider compound)
            return false;
        var definition = (FloraItemDefinition)Clearing.GetDefinition!.Invoke(builder, [item])!;
        if (!definition.HasCollider)
            return false;
        object sub = IndexToSub!.GetValue(physics)!;
        if ((bool)_subContains!.Invoke(sub, [(int)item.Index])!)
            return false;
        IPhysicsCollider? collider = definition.GetModelDefinition().GetNonBreakableCollider(true);
        if (collider == null)
            return false;

        // Where it stands, as the game works it out (BuildPhysicsData), relative to the sector's body.
        WorldTransform planet = builder.Flora.Entity.Get<WorldTransformComponent>().WorldTransform;
        Vector3D position = WorldTransform.Transform((Vector3D)item.Transform.Position, planet);
        Vector3 up = FloraHelper.GetInstanceUpNormal(in item, UseVs41(builder));
        WorldTransform world = FloraHelper.ComputeWorldTransform(position, up, item.Angle);
        WorldTransform body = physics.Entity.Get<WorldTransformComponent>().WorldTransform;
        RelativeTransform local = (RelativeTransform)WorldTransform.GetRelativeTransform(world, body);

        var handle = new ColliderHandle(collider);
        object subData = Activator.CreateInstance(_subDataType!)!;
        _subDataType!.GetField("Instance")!.SetValue(subData, item);
        _subDataType.GetField("Transform")!.SetValue(subData, local);
        _subDataType.GetField("ColliderHandle")!.SetValue(subData, handle);

        object map = PhysicsData!.GetValue(builder)!;
        object?[] got = [item.Index, null];
        if (!(bool)_mapTryGet!.Invoke(map, got)!)
        {
            BoundingBox box = collider.GetBoundingBox(local.Orientation).Translate(local.Position).GetScaledToCenter(Vector3.One * item.Scale);
            Vector3I cell = Vector3I.Floor(local.Position / 16f);
            object physicsData = Activator.CreateInstance(_physicsDataType!, cell, box, subData)!;
            _mapAdd!.Invoke(map, [item.Index, physicsData]);
            PhysicsData.SetValue(builder, map);
        }

        // A plant that still has its place in the game's 16 m cell (cleared during this session) is added by the game
        // itself when that cell comes near; adding it now as well would put it in twice. A plant cleared before
        // the world loaded has no place there: the game never adds or removes it, so it goes in now.
        Vector3I at = Vector3I.Floor(local.Position / 16f);
        bool placed = false;
        if ((bool)InGrid!.Invoke(builder, [at])!)
        {
            ReadOnlySpan<short> slots = _cell!(builder, at, out short count);
            placed = slots[..count].Contains(item.Index);
        }
        if (placed && !(bool)_matContains!.Invoke(Materialized!.GetValue(physics), [at])!)
            return true;   // the game adds it when the cell comes near

        Span<uint> keys = stackalloc uint[1];
        compound.AddSubColliderList([new ICompoundCollider.CompoundInstance((nint)handle, local.Position, local.Orientation, item.Scale * Vector3.One)], keys);
        _subAdd!.Invoke(sub, [(int)item.Index, keys[0]]);
        IndexToSub.SetValue(physics, sub);
        object data = SubToData!.GetValue(physics)!;
        _dataAdd!.Invoke(data, [keys[0], subData]);
        SubToData.SetValue(physics, data);
        return true;
    }

    private static readonly Dictionary<LogicalFloraSectorObjectBuilder, bool> _vs = new();

    /// <summary>The planet's "version 4.1 fixes" flag, which changes how a plant's up direction is worked out.</summary>
    private static bool UseVs41(LogicalFloraSectorObjectBuilder builder)
    {
        if (_vs.TryGetValue(builder, out bool v))
            return v;
        try
        {
            object? env = Environment?.GetValue(builder);
            object? storage = env?.GetType().GetProperty("EnvironmentSectorStorage", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(env);
            object? version = storage?.GetType().GetProperty("VersionDefinition", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(storage);
            v = version?.GetType().GetField("UseVS41Fixes")?.GetValue(version) is true
                || version?.GetType().GetProperty("UseVS41Fixes")?.GetValue(version) is true;
        }
        catch (Exception ex) { Log.Write($"Collision: planet version flag not read ({ex.Message}); using off."); }
        if (_vs.Count > 500)
            _vs.Clear();
        return _vs[builder] = v;
    }

    // ------------------------------------------------------------ finding a sector's physics in a world

    private sealed class Index
    {
        public readonly Dictionary<SectorId, PlanetFloraSectorPhysicsComponent> Sectors = new();
        public long BuiltMs = -10000;
    }
    private static readonly Dictionary<Session, Index> _index = new();

    /// <summary>The sector's physics in this world, or null when it is not loaded here.</summary>
    public static PlanetFloraSectorPhysicsComponent? Find(Session world, SectorId id)
    {
        if (!_index.TryGetValue(world, out Index? ix))
        {
            if (_index.Count > 4)
                _index.Clear();
            _index[world] = ix = new Index();
        }
        // A sector the game has unloaded keeps its Scene; only the "destroyed" mark tells (as RangePreview.Alive).
        bool gone = false;
        if (ix.Sectors.TryGetValue(id, out var p))
        {
            if (EntityInternalSignalsApi.Constructed(p.Entity) && p.Builder != null)
                return p;
            gone = true;   // look again at once: it may have been loaded anew
        }
        long now = System.Environment.TickCount64;
        if (!gone && now - ix.BuiltMs < 1000)
            return null;
        ix.BuiltMs = now;
        ix.Sectors.Clear();
        foreach (Entity e in world.GetEntitiesOfType<PlanetFloraSectorPhysicsComponent>())
            if (e.TryGet<PlanetFloraSectorPhysicsComponent>() is { Builder: not null } c)
                ix.Sectors[c.SectorId] = c;
        return ix.Sectors.GetValueOrDefault(id);
    }

    /// <summary>The plant with this number in the sector's list.</summary>
    public static bool Item(PlanetFloraSectorPhysicsComponent physics, short index, out FloraItemInstance item)
    {
        var list = physics.Builder.Instances;
        if (index >= 0 && index < list.Count && list[index].Index == index)
        {
            item = list[index];
            return true;
        }
        foreach (FloraItemInstance i in list)
            if (i.Index == index)
            {
                item = i;
                return true;
            }
        item = default;
        return false;
    }

    public static void Reset() => _index.Clear();
}
