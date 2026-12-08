using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.DependencyInjection;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Settings;
using HVO.SkyMonitor.Processing.SpaceWeather;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Tests.Settings;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Hosting")]
public sealed class CameraAgentHostModuleSettingsTests
{
    private static readonly string[] ScalesSelection = ["Scales"];
    private static readonly string[] KpSelection = ["KpForecast"];

    [TestMethod]
    [DataRow("environmentalAcquisition", "maximumConcurrency", "8")]
    [DataRow("environmentalAcquisition", "queueCapacity", "512")]
    [DataRow("environmentalAcquisition", "sourceTimeoutMilliseconds", "20000")]
    [DataRow("transientDetection", "candidateTimeoutMinutes", "20")]
    [DataRow("transientDetection", "maximumAttempts", "6")]
    [DataRow("transientDetection", "starMaximumMagnitude", "7.25")]
    [DataRow("transientDetection", "starMaximumResults", "1200")]
    [DataRow("transientDetection", "starSupportRadiusSourcePixels", "2.5")]
    [DataRow("transientDetection", "causalSatelliteAssociationEnabled", "\"true\"")]
    [DataRow("artifactRead", "measuredTransientTrailsEnabled", "\"false\"")]
    [DataRow("processingGraphs", "replayMaximumConcurrency", "2")]
    [DataRow("processingGraphs", "replayDeadlineSeconds", "2400")]
    [DataRow("processingGraphs", "liveDeadlineSeconds", "240")]
    [DataRow("orbitalElements", "requestTimeoutSeconds", "25")]
    [DataRow("orbitalElements", "maximumRetainedSnapshots", "8")]
    [DataRow("orbitalElements", "minimumRetentionHours", "96")]
    [DataRow("orbitalElements", "staleAfterHours", "24")]
    public async Task ScalarFieldsStageTypedValuesWithoutChangingRunningOptions(string group, string field, string json)
    {
        using var harness = await CameraAgentSettingsHarness.CreateAsync().ConfigureAwait(false);
        using var requested = JsonDocument.Parse(json);
        var key = group + "." + field;
        var definition = CameraAgentSettingsCatalogue.Find(key)!;
        Assert.IsTrue(definition.AppliesAfterRestart);
        var before = await harness.GroupAsync(group).ConfigureAwait(false);
        var old = before.Settings.Single(item => item.Key == key);
        Assert.IsTrue(JsonElement.DeepEquals(definition.ToDescriptor().Default!.Value, old.Value!.Value));
        Assert.IsNull(old.PendingValue);

        var result = await harness.Service.WriteAsync(group,
            new(before.Version, new Dictionary<string, JsonElement> { [key] = requested.RootElement }),
            "test-owner", null, CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual(CameraAgentSettingsWriteOutcome.PendingRestart, result.Outcome, result.Message);
        var pending = result.Group!.Settings.Single(item => item.Key == key);
        Assert.IsTrue(JsonElement.DeepEquals(old.Value.Value, pending.Value!.Value));
        Assert.IsTrue(JsonElement.DeepEquals(requested.RootElement, pending.PendingValue!.Value));
        Assert.AreEqual(CameraAgentSettingSource.SettingsFile, pending.Source);
        using var file = JsonDocument.Parse(harness.ReadSettingsFile());
        var configurationKey = definition.ConfigurationKey!.Split(':');
        var onDisk = file.RootElement.GetProperty(configurationKey[0]).GetProperty(configurationKey[1]).GetProperty(configurationKey[2]);
        if (requested.RootElement.ValueKind == JsonValueKind.String)
            Assert.AreEqual(bool.Parse(requested.RootElement.GetString()!), onDisk.GetBoolean());
        else
            Assert.IsTrue(JsonElement.DeepEquals(requested.RootElement, onDisk));
    }

    [TestMethod]
    public async Task HostValidationIsAtomicAndHonorsTheMeteorModeCrossFieldRule()
    {
        using var harness = await CameraAgentSettingsHarness.CreateAsync().ConfigureAwait(false);
        var environment = await harness.GroupAsync("environmentalAcquisition").ConfigureAwait(false);
        var noSource = await harness.WriteAsync(environment.Group, environment.Version, new Dictionary<string, object?>
        {
            ["environmentalAcquisition.enabled"] = "true",
            ["environmentalAcquisition.queueCapacity"] = 512
        }).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.Invalid, noSource.Outcome);
        StringAssert.Contains(noSource.Message, "at least one source", StringComparison.Ordinal);
        var replay = await harness.GroupAsync("processingGraphs").ConfigureAwait(false);
        var tooMany = await harness.WriteAsync(replay.Group, replay.Version, new Dictionary<string, object?>
        {
            ["processingGraphs.replayMaximumConcurrency"] = 5
        }).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.Invalid, tooMany.Outcome);
        var meteor = await harness.GroupAsync("transientDetection").ConfigureAwait(false);
        var requiredWhileOff = await harness.WriteAsync(meteor.Group, meteor.Version, new Dictionary<string, object?>
        {
            ["transientDetection.required"] = "true"
        }).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.Invalid, requiredWhileOff.Outcome);
        Assert.AreEqual(string.Empty, harness.ReadSettingsFile());

        var enabled = await harness.WriteAsync(meteor.Group, meteor.Version, new Dictionary<string, object?>
        {
            ["transientDetection.mode"] = "Edge",
            ["transientDetection.required"] = "true",
            ["transientDetection.starSupportRadiusSourcePixels"] = 2.5
        }).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.PendingRestart, enabled.Outcome, enabled.Message);
        Assert.AreEqual("Edge", enabled.Group!.Settings.Single(field => field.Key == "transientDetection.mode").PendingValue?.GetString());
        Assert.AreEqual("true", enabled.Group.Settings.Single(field => field.Key == "transientDetection.required").PendingValue?.GetString());
    }

    [TestMethod]
    public async Task SwpcSelectionReplacesTheLowerListAndOverridesFreezeOnlyThatField()
    {
        const string group = "spaceWeather";
        const string key = "spaceWeather.products";
        const string configurationKey = "CameraAgent:SpaceWeather:Products";
        Dictionary<string, string?> baseline = new()
        {
            ["CameraAgent:RawIngressRoot"] = "ingress",
            [configurationKey + ":0"] = "Alerts",
            [configurationKey + ":1"] = "Scales",
            [configurationKey + ":2"] = "KpForecast"
        };
        using var harness = await CameraAgentSettingsHarness.CreateAsync(beforeSettingsFile:
            configuration => configuration.AddInMemoryCollection(baseline)).ConfigureAwait(false);
        var start = await harness.GroupAsync(group).ConfigureAwait(false);
        foreach (var invalid in new[] { Array.Empty<string>(), ["Ovation"], ["Scales", "Scales"] })
        {
            var refused = await harness.WriteAsync(group, start.Version, new Dictionary<string, object?> { [key] = invalid }).ConfigureAwait(false);
            Assert.AreEqual(CameraAgentSettingsWriteOutcome.Invalid, refused.Outcome);
            Assert.AreEqual(string.Empty, harness.ReadSettingsFile());
        }
        var saved = await harness.WriteAsync(group, start.Version,
            new Dictionary<string, object?> { [key] = ScalesSelection }).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.PendingRestart, saved.Outcome, saved.Message);
        CollectionAssert.AreEqual(ScalesSelection, saved.Group!.Settings.Single(field => field.Key == key)
            .PendingValue!.Value.Deserialize<string[]>());

        using var reboot = new ConfigurationManager();
        reboot.AddInMemoryCollection(baseline);
        reboot.AddJsonFile(harness.SettingsPath);
        using var services = new ServiceCollection().AddCameraAgentInfrastructure(reboot, static provider => provider is JsonConfigurationProvider)
            .BuildServiceProvider();
        var active = services.GetRequiredService<IOptions<CameraAgentHostOptions>>().Value.SpaceWeather.Products;
        Assert.AreEqual(SwpcProduct.Scales, Assert.ContainsSingle(active));

        harness.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [configurationKey + ":0"] = "Alerts" });
        var overridden = await harness.GroupAsync(group).ConfigureAwait(false);
        Assert.IsTrue(overridden.CanWrite);
        Assert.IsFalse(overridden.Settings.Single(field => field.Key == key).CanWrite);
        Assert.IsTrue(overridden.Settings.Single(field => field.Key == "spaceWeather.enabled").CanWrite);
        var denied = await harness.WriteAsync(group, overridden.Version,
            new Dictionary<string, object?> { [key] = KpSelection }).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.ReadOnly, denied.Outcome);
        Assert.AreEqual(saved.Group.Version, denied.Group!.Version);
    }
}
