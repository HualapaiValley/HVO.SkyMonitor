using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Settings;
using Microsoft.Extensions.Configuration;
using static HVO.SkyMonitor.CameraAgent.Settings.CameraAgentSettingsCatalogue;

namespace HVO.SkyMonitor.CameraAgent.Tests.Settings;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Hosting")]
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
public sealed class SceneContentSettingsTests
{
    private static readonly string[] DuplicateIds = ["ori", "ORI"];

    [TestMethod]
    public void ConstellationPresetIdentificationIgnoresOrderAndCase()
    {
        Assert.AreEqual("Installer", SceneContentSettings.IdentifyConstellations(["umi", "ori", "Cyg", "cas", "UMa", "lyr"]));
        Assert.AreEqual("All", SceneContentSettings.IdentifyConstellations(
            SceneContentSettings.ConstellationPresets["All"].Reverse().ToArray()));
        Assert.AreEqual("Custom", SceneContentSettings.IdentifyConstellations(["UMI", "ORI", "CYG", "CAS", "UMA", "LYR", "cyg"]));
        Assert.AreEqual("Custom", SceneContentSettings.IdentifyConstellations(["BAD"]));
    }

    [TestMethod]
    [DataRow("Fast", 80, "Ranked", 5.5, 80, 5.5, 150, 2.0)]
    [DataRow("Standard", 200, "Ranked", 6.5, 2_000, 6.5, 300, 2.5)]
    [DataRow("Deep", 1_500, "Ranked", 8.0, 2_000, 8.0, 5_000, 3.0)]
    [DataRow("Exhaustive", 5_000, "Exhaustive", 8.5, 65_536, 8.5, 8_000, 3.5)]
    public async Task PreviewReportsApprovedPresetWithoutSaving(string name, int skyMap, string selection,
        double virtualMagnitude, int candidates, double projectedMagnitude, int results, double labels)
    {
        using var host = await CameraAgentSettingsHarness.CreateAsync(withSceneContent: true).ConfigureAwait(false);
        var preview = await host.Service.PreviewSceneContentAsync(new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            [DepthPresetKey] = JsonSerializer.SerializeToElement(name)
        }, CancellationToken.None).ConfigureAwait(false);

        Assert.IsNotNull(preview);
        Assert.AreEqual((name, skyMap, selection, virtualMagnitude, candidates, projectedMagnitude, results, labels),
            (preview.DepthPreset, preview.SkyMapMaximumObjects, preview.VirtualSkySelection, preview.VirtualSkyMaximumMagnitude,
             preview.VirtualSkyMaximumCandidates, preview.ProjectedSceneMaximumMagnitude, preview.ProjectedSceneMaximumResults,
             preview.MaximumLabelMagnitude));
        Assert.IsFalse(File.Exists(host.SettingsPath));
    }

    [TestMethod]
    public async Task SaveSeparatesRunningAndPendingValuesAndRefusesStaleOrInvalidWrites()
    {
        using var host = await CameraAgentSettingsHarness.CreateAsync(withSceneContent: true).ConfigureAwait(false);
        var before = await host.GroupAsync(SceneContentGroup).ConfigureAwait(false);
        Assert.IsTrue(before.SceneContent!.Legacy);
        Assert.IsFalse(before.SceneContent.RestartRequired);

        var immediate = await host.WriteAsync(SceneContentGroup, before.Version,
            new Dictionary<string, object?> { [SkyMapLimitKey] = 333 }).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.Applied, immediate.Outcome);
        Assert.IsFalse(immediate.Group!.SceneContent!.RestartRequired);

        var change = new Dictionary<string, object?>
        {
            [DepthPresetKey] = "Deep",
            [ProjectedResultsKey] = 2999,
            [ConstellationPresetKey] = "Northern",
            [PresentationIdsKey] = new[] { "OCT" }
        };
        var saved = await host.WriteAsync(SceneContentGroup, immediate.Group.Version, change).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.PendingRestart, saved.Outcome);
        var state = saved.Group!;
        Assert.IsTrue(state.SceneContent!.RestartRequired);
        var preset = state.Settings.Single(item => item.Key == DepthPresetKey);
        Assert.AreEqual("Custom", (preset.PendingValue ?? preset.Value)!.Value.GetString());
        Assert.AreEqual(2999, state.Settings.Single(item => item.Key == ProjectedResultsKey).PendingValue!.Value.GetInt32());
        Assert.AreEqual(24, state.Settings.Single(item => item.Key == ConstellationIdsKey).PendingValue!.Value.GetArrayLength());
        Assert.IsEmpty(new SceneContentSettings(host.Configuration).Running!.PresentationSubset()!);
        var bytes = host.ReadSettingsFile();
        var stale = await host.WriteAsync(SceneContentGroup, before.Version, change).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.Conflict, stale.Outcome);
        var invalid = await host.WriteAsync(SceneContentGroup, state.Version,
            new Dictionary<string, object?> { [ConstellationIdsKey] = DuplicateIds }).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.Invalid, invalid.Outcome);
        Assert.AreEqual(bytes, host.ReadSettingsFile());
        var unchanged = await host.WriteAsync(SceneContentGroup, state.Version, change).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.Unchanged, unchanged.Outcome);
        Assert.IsTrue(unchanged.Group!.SceneContent!.RestartRequired);
        var legacy = await host.WriteAsync(SkyMapGroup, state.Version,
            new Dictionary<string, object?> { ["skyMap.maximumObjects"] = 111 }).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.ReadOnly, legacy.Outcome);
    }

    [TestMethod]
    [DataRow("NaN")]
    [DataRow(30.1)]
    public async Task InvalidLabelMagnitudeCannotSave(object magnitude)
    {
        using var host = await CameraAgentSettingsHarness.CreateAsync(withSceneContent: true).ConfigureAwait(false);
        var before = await host.GroupAsync(SceneContentGroup).ConfigureAwait(false);
        var refused = await host.WriteAsync(SceneContentGroup, before.Version,
            new Dictionary<string, object?> { [LabelMagnitudeKey] = magnitude }).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.Invalid, refused.Outcome);
        Assert.IsTrue(refused.Problems!.ContainsKey(LabelMagnitudeKey));
        Assert.IsFalse(File.Exists(host.SettingsPath));
    }

    [TestMethod]
    public void GraphProjectionRestrictsPresentationAndPreservesIndependentConsumers()
    {
        var source = new CapturePipelineConfig(
            [
                new("ProjectedScene"),
                new("SceneStylePresentationLayerV1", Options: JsonSerializer.SerializeToElement(new { drawConstellationLines = true })),
                new("AstrometryPrediction", Options: JsonSerializer.SerializeToElement(new { maximumMagnitude = 5 })),
                new("MeteorDetection", Options: JsonSerializer.SerializeToElement(new { maximumMagnitude = 4 }))
            ]);
        var profile = new SceneContentProfile(SceneContentSettings.DepthPresets["Exhaustive"], ["ORI"], ["OCT"]);

        var projected = SceneContentPipeline.Apply(source, profile);
        Assert.AreEqual(8000, projected.Steps[0].Options!.Value.GetProperty("maximumResults").GetInt32());
        Assert.AreEqual("ORI", projected.Steps[0].Options!.Value.GetProperty("constellationIds")[0].GetString());
        Assert.AreEqual(3.5, projected.Steps[1].Options!.Value.GetProperty("maximumLabelMagnitude").GetDouble());
        Assert.IsFalse(projected.Steps[1].Options!.Value.GetProperty("drawConstellationLines").GetBoolean(),
            "The renderer treats a legacy empty list as all; an explicit empty intersection must suppress the layer.");
        Assert.AreSame(source.Steps[2], projected.Steps[2]);
        Assert.AreSame(source.Steps[3], projected.Steps[3]);
        Assert.IsNull(source.Steps[0].Options);

        var all = SceneContentPipeline.Apply(source, profile with { PresentationConstellationIds = null });
        Assert.IsTrue(all.Steps[1].Options!.Value.GetProperty("drawConstellationLines").GetBoolean());
        var explicitEmpty = SceneContentPipeline.Apply(source, profile with { PresentationConstellationIds = [] });
        Assert.IsFalse(explicitEmpty.Steps[1].Options!.Value.GetProperty("drawConstellationLines").GetBoolean());
    }

    [TestMethod]
    public void ConfigurationSnapshotsTheCaptureProfileAndReadsTheSkyMapLimitLive()
    {
        var configuration = new ConfigurationManager();
        var first = new SceneContentProfile(SceneContentSettings.DepthPresets["Standard"], ["ORI"], null);
        configuration[SceneContentSettings.ConfigurationKey] = SceneContentSettings.Serialize(first);
        var running = new SceneContentSettings(configuration);
        configuration[SceneContentSettings.ConfigurationKey] = SceneContentSettings.Serialize(new(
            SceneContentSettings.DepthPresets["Exhaustive"], [], []));
        Assert.AreEqual(200, running.Running!.Depth.SkyMapMaximumObjects);
        Assert.AreEqual(5000, running.Configured!.Depth.SkyMapMaximumObjects);
        Assert.IsEmpty(running.Configured.ConstellationIds);
        Assert.IsEmpty(running.Configured.PresentationSubset()!);
        Assert.HasCount(6, SceneContentSettings.ConstellationPresets["Installer"]);
        Assert.HasCount(24, SceneContentSettings.ConstellationPresets["Northern"]);
        Assert.HasCount(88, SceneContentSettings.ConstellationPresets["All"]);
        Assert.IsNull(SceneContentSettings.Parse("""{"depth":{}}"""));
    }
}
