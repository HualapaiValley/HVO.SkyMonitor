using System.Text.Json.Nodes;

namespace HVO.SkyMonitor.TestSupport;

public static class InstallerCameraModuleFixture
{
    public static string GetPath(int generation)
    {
        const string solution = "HVO.SkyMonitor.v9.slnx";
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, solution)))
        {
            directory = directory.Parent;
        }
        var root = directory?.FullName
            ?? throw new DirectoryNotFoundException($"Could not locate {solution} above {AppContext.BaseDirectory}.");
        return Path.Combine(root, "tests", "fixtures", "installer-configuration-defaults",
            $"installer-defaults-{generation}.camera-module.json");
    }

    /// <summary>Prepares a runtime test copy of an installer-generated camera module.</summary>
    public static void ConfigureSiloStorage(JsonNode cameraModule)
    {
        ArgumentNullException.ThrowIfNull(cameraModule);
        var steps = cameraModule["pipeline"]!["steps"]!.AsArray();
        JsonNode Storage(string id) => steps.Single(step => step!["id"]!.GetValue<string>() == id)!;

        Storage("LocalStorage")["options"] = new JsonObject { ["updateLatestFrame"] = true };
        Storage("ArchiveStorage")["options"] = new JsonObject
        {
            ["updateLatestFrame"] = false,
            ["publishArchive"] = true
        };
    }
}
