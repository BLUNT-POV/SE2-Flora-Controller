using System.Reflection;
using Keen.Game2.Client.GameSystems.BlockPlacement.BlockPlacer;
using Keen.Game2.Simulation.GameSystems.BlockPlacement;
using Keen.VRage.Input;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2FloraController.Game;

/// <summary>
/// No building inside the ring while a live preview waits for Activate (user decision 2026-12-22): a hidden plant has
/// no collision then, so a block could be built in its spot and the plant would come back through it.
/// Postfixes only: the game's own check runs first, we only add "blocked".
/// </summary>
internal static class NoBuild
{
    public static PropertyInfo? CanPlace;
    private static bool _blocked, _logged;

    /// <summary>Postfix on BlockPlacementValidation.ValidatePlacement (every frame while a block is held).</summary>
    public static void ValidatePostfix(BlockPlacementValidation __instance, in BlockPlacerEntityComponent.TransformsData transforms)
    {
        try
        {
            _blocked = Preview.InsideWaitingRing(transforms.SnappedTransform.Position);
            if (!_blocked)
                return;
            CanPlace?.SetValue(__instance, __instance.CanPlace | BuildResultEnum.FailedOccupiedCollision);
            if (!_logged)
            {
                _logged = true;
                Log.Write("No building: a block inside the waiting preview's ring was refused (first time this session).");
            }
        }
        catch (Exception ex)
        {
            _blocked = false;
            Log.Write($"No building check failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Void prefix on BlockPlacerEntityComponent.Build (the place click): only shows our toast.</summary>
    public static void BuildPrefix(bool value, ControlActivation activation)
    {
        if (_blocked && value && activation == ControlActivation.Start)
            Preview.Toast("Press Activate before building.", 3);
    }
}
