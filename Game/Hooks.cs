using SE2Core;

namespace SE2FloraController.Game;

/// <summary>The plugin's features and the game hooks/members each needs (checked before patching).</summary>
[FeatureDeclarations]
internal static class Hooks
{
    public static Feature Main = null!, Debris = null!, Boulders = null!, Panel = null!, Undo = null!, Range = null!, Above = null!, Preview = null!, Collide = null!;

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
