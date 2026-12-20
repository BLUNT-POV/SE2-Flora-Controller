using System.IO;
using Keen.VRage.Core.Project;
using SE2Core;

namespace SE2FloraController.Game;

/// <summary>
/// Hands the game the Flora Controller block that ships in the FloraController folder next to the
/// DLL, the same way the game loads its own content. Runs once, while the game starts.
/// </summary>
internal static class BlockPack
{
    /// <summary>FloraController_FunctionalBlockDefinition - our own id, never Keen's Remote Controller.</summary>
    public static readonly Guid BlockId = new("4a21cf82-1f52-49dc-a2f5-04d0f0b1330b");

    public static void AddTo(List<VRageProject> projects)
    {
        try
        {
            string folder = Path.GetDirectoryName(typeof(BlockPack).Assembly.Location) ?? "";
            var file = new FileInfo(Path.Combine(folder, "FloraController", "FloraController.vrgproj"));
            if (!file.Exists)
            {
                Log.Write($"BLOCK MISSING: {file.Name} is not next to the plugin. The Flora Controller block will not be in the game.");
                return;
            }
            VRageProject project = LocalProjectLocator.GetProject(file);
            if (project.Exception != null)
            {
                Log.Write($"BLOCK NOT LOADED: {project.Exception.Message}");
                return;
            }
            projects.Add(project);
            Log.Write("Flora Controller block added to the game's content.");
        }
        catch (Exception ex)
        {
            Log.Write($"BLOCK NOT LOADED: {ex}");
        }
        Log.Flush();
    }
}
