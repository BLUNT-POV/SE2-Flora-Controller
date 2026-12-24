using SE2Core;

namespace SE2FloraController.Game;

/// <summary>The plugin's features and the game hooks/members each needs (checked before patching).</summary>
[FeatureDeclarations]
internal static class Hooks
{
    public static Feature Main = null!, Debris = null!, Boulders = null!, Panel = null!, Undo = null!, Range = null!, Above = null!, Preview = null!, Collide = null!, NoBuildRing = null!, PreviewBoulders = null!, BoulderReturns = null!;

    public static void Declare()
    {
        Main = Feature.Define("Flora clearing", f =>
        {
            const string ns = "Keen.VRage.Voxels.Components.Flora.";
            Clearing.CalculateBoundingBox = (System.Reflection.MethodInfo?)f.NeedMethod("Keen.VRage.Voxels.Storage.Planet.PlanetEnvironment.FloraItemInstance", "CalculateBoundingBox");
            Clearing.RemoveFloraForInstance = (System.Reflection.MethodInfo?)f.NeedMethod(ns + "PlanetFloraSectorPhysicsComponent", "RemoveFloraForInstance");
            Clearing.RemoveFloraInstance = (System.Reflection.MethodInfo?)f.NeedMethod(ns + "PlanetFloraServerComponent", "RemoveFloraInstance");
            Clearing.RemoveFloraPrefab = (System.Reflection.MethodInfo?)f.NeedMethod(ns + "PlanetFloraServerComponent", "RemoveFloraPrefab");
            Clearing.GetDefinition = (System.Reflection.MethodInfo?)f.NeedMethod("Keen.VRage.Voxels.Storage.Planet.PlanetEnvironment.LogicalFloraSectorObjectBuilder", "GetDefinition");
            Clearing.ItemDefinitions = f.NeedField(ns + "PlanetFloraComponent", "FloraItemDefinitionPostProcessor");
            // Stop BEFORE the game destroys the world: touching destroyed objects can crash it on exit.
            try { System.Reflection.Assembly.Load("SpaceEngineers2"); } catch { }
            f.Prefix("Keen.Game2.GameAppComponent", "ExitGame", typeof(Clearing), nameof(Clearing.OnExitGame));
            f.Prefix("Keen.Game2.Simulation.RuntimeSystems.CoreScenes.GameCoreScene", "UnloadAllScenes", typeof(Clearing), nameof(Clearing.OnUnloadAllScenes));
        });

        // Without this, clearing still works but every wiped tree breaks apart visibly.
        Debris = Feature.Define("No debris when clearing", f =>
        {
            const string client = "Keen.VRage.Voxels.Client.Components.PlanetFloraClientComponent";
            Clearing.KnownRemoved = (System.Reflection.MethodInfo?)f.NeedMethod(client, "IsRemoved");
            f.Prefix(client, "OnReceiveRemovedEntityOnClient", typeof(Clearing), nameof(Clearing.SkipDebris));
        }, Main);

        Boulders = Feature.Define("Big boulders", f =>
            Clearing.BoulderDeleted = (System.Reflection.MethodInfo?)f.NeedMethod("Keen.VRage.Voxels.Components.PlanetEnvironmentServerComponent", "OnPlanetEntityNotAboveIsoSignaled"), Main);

        Undo = Feature.Define("Give plants back", f =>
        {
            GiveBack.DestroyedItems = f.NeedField("Keen.VRage.Voxels.Components.Flora.PlanetFloraServerComponentObjectBuilder", "DestroyedFloraItems");
            GiveBack.DeletedEntities = f.NeedField("Keen.VRage.Voxels.Components.PlanetEnvironmentServerComponentObjectBuilder", "DeletedEntities");
            f.Postfix("Keen.VRage.Voxels.Components.Flora.PlanetFloraServerComponent", "Serialize", typeof(GiveBack), nameof(GiveBack.SaveFloraPostfix));
            f.Postfix("Keen.VRage.Voxels.Components.PlanetEnvironmentServerComponent", "Serialize", typeof(GiveBack), nameof(GiveBack.SaveBouldersPostfix));
        }, Main);

        Range = Feature.Define("Range net on the ground", f =>
        {
            f.Postfix("Keen.VRage.DCS.Scenes.Scene", "Tick", typeof(RangePreview), nameof(RangePreview.ScenePostfix));
            f.Postfix("Keen.Game2.Client.GameSystems.UI3D.UI3DSessionComponent", "UpdateTransform", typeof(RangePreview), nameof(RangePreview.DrawPostfix));
        }, Main);

        // Step 1 of the live preview: plants vanish / come back as pictures only, on this PC (Game\Preview.cs).
        Preview = Feature.Define("Live preview (pictures)", f =>
        {
            Game.Preview.Sectors = f.NeedField("Keen.VRage.Voxels.Components.Flora.PlanetFloraComponent", "_sectors");
            Game.Preview.RenderSector = f.NeedField("Keen.VRage.Voxels.Client.Storage.Planet.PlanetEnvironment.LogicalFloraClientSector", "_renderSector");
            const string client = "Keen.VRage.Voxels.Client.Storage.Planet.PlanetEnvironment.LogicalFloraClientSectorObjectBuilder";
            Game.Preview.MakePicture = (System.Reflection.MethodInfo?)f.NeedMethod(client, "SpawnInstance");
            Game.Preview.Pictures = f.NeedField(client, "_renderInstances");
            f.NeedMethod("Keen.VRage.Render.Contracts.FloraSectorEntity", "AddInstance");
            f.NeedMethod("Keen.VRage.Render.Contracts.FloraSectorEntity", "RemoveInstance");
        }, Range);

        // Step 2: collision goes and comes back with the picture; plants given back on Activate come back live (Game\Collision.cs).
        Collide = Feature.Define("Live preview (collision)", f =>
        {
            const string physics = "Keen.VRage.Voxels.Components.Flora.PlanetFloraSectorPhysicsComponent";
            const string builder = "Keen.VRage.Voxels.Storage.Planet.PlanetEnvironment.LogicalFloraSectorObjectBuilder";
            Collision.PhysicsData = f.NeedField(builder, "_instanceIdsToPhysicsData");
            Collision.IndexToSub = f.NeedField(physics, "_instanceIndexToSubCollider");
            Collision.SubToData = f.NeedField(physics, "_subColliderToData");
            Collision.Materialized = f.NeedField(physics, "_materializedSubSectors");
            Collision.InGrid = (System.Reflection.MethodInfo?)f.NeedMethod(builder, "IsBoundsInPhysicsGrid");
            Collision.GridCell = (System.Reflection.MethodInfo?)f.NeedMethod(builder, "GetReadOnlyPhysicsCell");
            Collision.Environment = System.Type.GetType(builder + ", VRage.Voxels")?.GetProperty("PlanetEnvironment", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            Game.Preview.ClientRemoved = f.NeedField("Keen.VRage.Voxels.Client.Components.PlanetFloraClientComponent", "_removedItems");
        }, Preview);

        // Big boulders (voxel bodies) in the ring vanish too, picture and collision (Game\BoulderPreview.cs).
        // The enter prefix returns false ONLY for a boulder we hide; the exit prefix is void.
        PreviewBoulders = Feature.Define("Live preview (big boulders)", f =>
        {
            const string vp = "Keen.VRage.Voxels.Components.VoxelPhysicsComponent";
            BoulderPreview.Chunks = f.NeedField(vp, "_chunks");
            BoulderPreview.PendingMaterialize = f.NeedField(vp, "_pendingMaterialize");
            BoulderPreview.Materialize = (System.Reflection.MethodInfo?)f.NeedMethod(vp, "MaterializeChunk");
            BoulderPreview.Release = (System.Reflection.MethodInfo?)f.NeedMethod(vp, "ReleaseChunk");
            const string clip = "Keen.VRage.Voxels.Client.Clipmap.";
            const string vr = "Keen.VRage.Voxels.Client.Components.VoxelRenderComponent";
            BoulderPreview.Clipmap = f.NeedField(vr, "_clipmap");
            BoulderPreview.LowClipmap = f.NeedField(vr, "_lowResClipmap");
            BoulderPreview.ClipmapLock = f.NeedField(clip + "VoxelClipmap", "_lock");
            BoulderPreview.Parts = f.NeedField(clip + "VoxelClipmap", "_parts");
            BoulderPreview.CellClipmap = f.NeedField(clip + "VoxelCell", "_voxel");
            BoulderPreview.CellVisible = f.NeedField(clip + "VoxelCell", "_visible");
            BoulderPreview.CellModel = f.NeedField(clip + "VoxelCell", "_modelEntity");
            BoulderPreview.CellGrass = f.NeedField(clip + "VoxelCell", "_grassEntity");
            f.Postfix(clip + "VoxelCell", "ApplyTransition", typeof(BoulderPreview), nameof(BoulderPreview.ApplyPostfix));
            f.Prefix(vp, "OnPredictedChunkEntered", typeof(BoulderPreview), nameof(BoulderPreview.EnterPrefix));
            f.Prefix(vp, "OnPredictedChunkExited", typeof(BoulderPreview), nameof(BoulderPreview.ExitPrefix));
        }, Collide);

        // Deleted big boulders near the block come back live outside the preview ring, and for real on Activate
        // (Game\BoulderReturn.cs). The SpawnEntity prefix is void: it only keeps the recipe of a deleted boulder.
        BoulderReturns = Feature.Define("Live preview (cleared boulders come back)", f =>
        {
            const string env = "Keen.VRage.Voxels.Components.PlanetEnvironmentComponent";
            const string pe = "Keen.VRage.Voxels.Storage.Planet.PlanetEnvironment.";
            BoulderReturn.EntityOb = f.NeedField(env, "_entityOb");
            BoulderReturn.EntitiesById = f.NeedField(env, "_entitiesById");
            BoulderReturn.Sectors = f.NeedField(env, "_sectors");
            BoulderReturn.SectorStorage = f.NeedField(env, "EnvironmentSectorStorage");
            BoulderReturn.ManualStorage = f.NeedField(pe + "PlanetEnvironmentSectorStorage", "_manualEntityStorage");
            BoulderReturn.DeletedSet = f.NeedField("Keen.VRage.Voxels.Storage.Planet.ManualEntityStorage", "_deletedEntities");
            BoulderReturn.SectorOwnStorage = f.NeedField(pe + "PlanetEnvironmentSector", "_storage");
            BoulderReturn.ObParentPlanet = f.NeedField("Keen.VRage.Voxels.Components.PlanetEntityComponentObjectBuilder", "ParentPlanet");
            BoulderReturn.AddToHierarchy = (System.Reflection.MethodInfo?)f.NeedMethod(pe + "IEnvironmentSpawner", "AddToHierarchy");
            BoulderReturn.PotentialId = (System.Reflection.MethodInfo?)f.NeedMethod("Keen.VRage.Voxels.Storage.Planet.PlanetSector", "GetPotentialId");
            BoulderReturn.IsDeleted = (System.Reflection.MethodInfo?)f.NeedMethod(pe + "IEnvironmentSectorStorage", "IsDeletedEntity");
            BoulderReturn.Spawner = f.NeedProperty(pe + "IEnvironmentSectorStorage", "EnvironmentSpawner");
            f.Prefix(pe + "PlanetEnvironmentSector", "SpawnEntity", typeof(BoulderReturn), nameof(BoulderReturn.SpawnPrefix));
        }, PreviewBoulders);

        // No building inside the ring while a preview waits (Game\NoBuild.cs). Postfix + void prefix: never skips the game.
        NoBuildRing = Feature.Define("No building in the preview ring", f =>
        {
            const string bp = "Keen.Game2.Client.GameSystems.BlockPlacement.BlockPlacer.";
            NoBuild.CanPlace = f.NeedProperty(bp + "BlockPlacementValidation", "CanPlace");
            f.Postfix(bp + "BlockPlacementValidation", "ValidatePlacement", typeof(NoBuild), nameof(NoBuild.ValidatePostfix));
            f.Prefix(bp + "BlockPlacerEntityComponent", "Build", typeof(NoBuild), nameof(NoBuild.BuildPrefix));
        }, Collide);

        Above = Feature.Define("Net from above", f =>
        {
            const string camera = "Keen.Game2.Client.GameSystems.CameraSystems.CameraComponent";
            f.NeedMethod(camera, "SetTransformOverride");
            f.NeedMethod(camera, "SetNextTransitionNonSmooth");
            f.NeedMethod("Keen.Game2.Client.UI.InGame.SessionInGameUISessionComponent", "CloseTerminalScreen");
            f.NeedMethod("Keen.Game2.Client.UI.Library.SharedUIComponent", "CreateScreen");
            f.NeedType("Keen.VRage.UI.Screens.ScreenView");
        }, Range);

        Panel = Feature.Define("Settings in the terminal", f =>
        {
            const string vm = "Keen.Game2.Client.UI.TerminalScreen.ControlPanel.ControlPanelViewModel";
            FloraPanel.InspectedBlocks = f.NeedField(vm, "_inspectedBlocks");
            f.Postfix(vm, ".ctor", typeof(FloraPanel), nameof(FloraPanel.CtorPostfix), allOverloads: true);
            f.Postfix("Keen.Game2.Client.UI.TerminalScreen.ControlPanel.TerminalInspectorViewModel", "Show",
                typeof(FloraPanel), nameof(FloraPanel.ShowPostfix));
        }, Main);
    }

    /// <summary>Engine thread, 1 Hz (called by the plugin's pump).</summary>
    public static void Tick() => Main.Run(Clearing.Tick);
}
