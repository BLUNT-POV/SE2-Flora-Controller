using System.Reflection;
using Keen.Game2.Client.GameSystems.BlockPlacement.BlockPlacer;
using Keen.Game2.Simulation.GameSystems.BlockPlacement;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.DCS.Components;
using Keen.VRage.Input;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2FloraController.Game;

/// <summary>
/// No building inside the ring while a live preview waits for Activate (user decision 2026-12-22): a hidden plant has
/// no collision then, so a block could be built in its spot and the plant would come back through it.
/// And one Flora Controller per building (user go 2026-12-24): a second one on the same grid is refused.
/// Postfixes only: the game's own check runs first, we only add "blocked".
/// </summary>
internal static class NoBuild
{
    public static PropertyInfo? CanPlace;
    private static bool _blocked, _logged, _second, _loggedSecond;
    private static (CubeGridComponent? Grid, int Version, bool Has) _checked;   // asked every frame: count the blocks only when the grid changed

    private static bool HasController(CubeGridComponent grid)
    {
        int version = (int)grid.CubeBlockStorage.Version;
        if (!ReferenceEquals(_checked.Grid, grid) || _checked.Version != version)
        {
            bool has = false;
            foreach (CubeBlockComponent? b in grid.CubeBlockStorage.GetAllCubeBlocks())
                has |= b != null && b.Definition.Guid == BlockPack.BlockId;
            _checked = (grid, version, has);
        }
        return _checked.Has;
    }

    /// <summary>Postfix on BlockPlacementValidation.ValidatePlacement (every frame while a block is held).</summary>
    public static void ValidatePostfix(BlockPlacementValidation __instance, ActiveBundleData activePrefab, in BlockPlacerEntityComponent.TransformsData transforms, PlacementTarget? alignedGrid)
    {
        try
        {
            _second = false;
            if (activePrefab?.Definition?.Guid == BlockPack.BlockId && !__instance.NewGrid && alignedGrid?.RootEntity.TryGet<CubeGridComponent>() is { } grid && HasController(grid))
            {
                _second = true;
                CanPlace?.SetValue(__instance, __instance.CanPlace | BuildResultEnum.FailedOccupiedCollision);
                if (!_loggedSecond)
                {
                    _loggedSecond = true;
                    Log.Write($"Refused: '{grid.DisplayName}' already has a Flora Controller (first time this session).");
                }
            }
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
            _blocked = _second = false;
            Log.Write($"No building check failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Void prefix on BlockPlacerEntityComponent.Build (the place click): only shows our toast.</summary>
    public static void BuildPrefix(bool value, ControlActivation activation)
    {
        if (_second && value && activation == ControlActivation.Start)
            Preview.Toast("This building already has a Flora Controller.", 3);
        else if (_blocked && value && activation == ControlActivation.Start)
            Preview.Toast("Press Activate before building.", 3);
    }
}
