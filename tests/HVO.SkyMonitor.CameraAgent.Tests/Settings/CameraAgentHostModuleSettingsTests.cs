using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.DependencyInjection;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Settings;
using HVO.SkyMonitor.CameraAgent.Tests.Capture.Distribution;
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
    private const string Meteor = CameraAgentSettingsCatalogue.TransientDetectionGroup;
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
    [DataRow(CameraAgentSettingsCatalogue.MeteorRequiredKey, "\"true\"", "\"false\"")]
    [DataRow(CameraAgentSettingsCatalogue.MeteorCandidateTimeoutMinutesKey, "20", "10")]
    public async Task ChangingRunningEdgePolicyRequiresPauseAndDrain(string key, string desiredJson, string runningJson)
    {
        using var fixture = DurableCaptureDistributionTests.CreateFixture(new(),
            transient: new TransientDetectionOptions { Mode = TransientOperatingMode.Edge });
        using var telemetry = new CaptureControlTelemetry();
        using var harness = await CreateMeteorHarnessAsync(fixture, telemetry).ConfigureAwait(false);
        var admission = harness.MeteorAdmission;
        var token = CancellationToken.None;
        await admission.InitializeAsync(token).ConfigureAwait(false);
        await fixture.AcceptAsync(0).ConfigureAwait(false);
        var group = await harness.GroupAsync(Meteor).ConfigureAwait(false);
        using var desired = JsonDocument.Parse(desiredJson);
        var request = new CameraAgentSettingsUpdateRequest(group.Version, new Dictionary<string, JsonElement> { [key] = desired.RootElement });
        var running = await harness.Service.WriteAsync(Meteor, request, "owner", null, token).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.Conflict, running.Outcome);
        StringAssert.Contains(running.Message, "Pause capture", StringComparison.Ordinal);

        var paused = await admission.PauseAsync("pause", admission.Snapshot.Version, "owner", null, token).ConfigureAwait(false);
        var preview = await harness.Service.PreviewAutomationSettingsAsync(Meteor, request, token).ConfigureAwait(false);
        var blocked = await harness.Service.WriteAsync(Meteor, request, "owner", null, token).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.Conflict, blocked.Outcome);
        StringAssert.Contains(blocked.Message, "pending or unresolved durable work", StringComparison.Ordinal);
        Assert.AreEqual(blocked.Message, preview?.Problem);
        Assert.AreEqual(string.Empty, harness.ReadSettingsFile());

        var lease = await fixture.ClaimAsync("transient").ConfigureAwait(false);
        Assert.IsNotNull(lease);
        await fixture.Store.CompleteAsync(lease, token).ConfigureAwait(false);
        preview = await harness.Service.PreviewAutomationSettingsAsync(Meteor, request, token).ConfigureAwait(false);
        Assert.IsNull(preview!.Problem);
        var saved = await harness.Service.WriteAsync(Meteor, request, "owner", null, token).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.PendingRestart, saved.Outcome, saved.Message);
        var pending = saved.Group!.Settings.Single(field => field.Key == key).PendingValue;
        Assert.IsTrue(pending is { } value && JsonElement.DeepEquals(desired.RootElement, value));
        await Assert.ThrowsExactlyAsync<CaptureControlConflictException>(() =>
            admission.ResumeAsync("resume-before-restart", paused.Version, "owner", null, token)).ConfigureAwait(false);

        using var effective = JsonDocument.Parse(runningJson);
        var reverted = await harness.Service.WriteAsync(Meteor,
            new(saved.Group.Version, new Dictionary<string, JsonElement> { [key] = effective.RootElement }),
            "owner", null, token).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.Applied, reverted.Outcome, reverted.Message);
        Assert.IsTrue(reverted.Group!.Settings.All(field => field.PendingValue is null));
        var resumed = await admission.ResumeAsync("resume-after-revert", paused.Version, "owner", null, token).ConfigureAwait(false);
        Assert.AreEqual(CaptureAdmissionState.Running, resumed.State);
    }

    [TestMethod]
    public async Task StagedOffDoesNotDrainForUnrelatedEditsOrWhenRevertingMode()
    {
        using var fixture = DurableCaptureDistributionTests.CreateFixture(new(),
            transient: new TransientDetectionOptions { Mode = TransientOperatingMode.Edge });
        using var telemetry = new CaptureControlTelemetry();
        using var harness = await CreateMeteorHarnessAsync(fixture, telemetry).ConfigureAwait(false);
        var token = CancellationToken.None;
        var admission = harness.MeteorAdmission;
        await admission.InitializeAsync(token).ConfigureAwait(false);
        await fixture.AcceptAsync(0).ConfigureAwait(false);
        await admission.PauseAsync("pause", admission.Snapshot.Version, "owner", null, token).ConfigureAwait(false);
        Assert.IsNotNull(await admission.ReadMeteorDrainBlockAsync(token).ConfigureAwait(false));
        await File.WriteAllTextAsync(harness.SettingsPath, """{"CameraAgent":{"TransientDetection":{"Mode":"Off"}}}""", token)
            .ConfigureAwait(false);
        ((IConfigurationRoot)harness.Configuration).Reload();

        var group = await harness.GroupAsync(Meteor).ConfigureAwait(false);
        var modeKey = CameraAgentSettingsCatalogue.MeteorModeKey;
        Assert.AreEqual("Off", group.Settings.Single(field => field.Key == modeKey).PendingValue?.GetString());
        const string attemptsKey = "transientDetection.maximumAttempts";
        var request = new CameraAgentSettingsUpdateRequest(group.Version,
            new Dictionary<string, JsonElement> { [attemptsKey] = JsonSerializer.SerializeToElement(6) });
        var preview = await harness.Service.PreviewAutomationSettingsAsync(Meteor, request, token).ConfigureAwait(false);
        Assert.IsNull(preview!.Problem);
        var saved = await harness.Service.WriteAsync(Meteor, request, "owner", null, token).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.PendingRestart, saved.Outcome, saved.Message);
        Assert.AreEqual(6, saved.Group!.Settings.Single(field => field.Key == attemptsKey).PendingValue?.GetInt32());

        var reverted = await harness.WriteAsync(Meteor, saved.Group.Version,
            new Dictionary<string, object?> { [modeKey] = "Edge", [attemptsKey] = 5 }).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.Applied, reverted.Outcome, reverted.Message);
        Assert.IsTrue(reverted.Group!.Settings.All(field => field.PendingValue is null));
    }

    [TestMethod]
    [DataRow("environmentalAcquisition", "EnvironmentalAcquisition", "maximumConcurrency", "MaximumConcurrency", "\"broken\"", "8")]
    [DataRow(Meteor, "TransientDetection", "starMaximumMagnitude", "StarMaximumMagnitude", "\"NaN\"", "7.25")]
    [DataRow(Meteor, "TransientDetection", "required", "Required", "\"yes\"", "\"false\"")]
    [DataRow(Meteor, "TransientDetection", "mode", "Mode", "\"unknown\"", "\"Off\"")]
    [DataRow("spaceWeather", "SpaceWeather", "products", "Products", "[\"Ovation\"]", "[\"Scales\"]")]
    public async Task MalformedReloadedHostValueIsReportedAndCanBeReplaced(string group, string section,
        string field, string leaf, string malformed, string replacement)
    {
        using var harness = await CameraAgentSettingsHarness.CreateAsync().ConfigureAwait(false);
        var token = CancellationToken.None;
        await File.WriteAllTextAsync(harness.SettingsPath, $$"""{"CameraAgent":{"{{section}}":{"{{leaf}}":{{malformed}} } } }""", token)
            .ConfigureAwait(false);
        ((IConfigurationRoot)harness.Configuration).Reload();

        var key = group + "." + field;
        var state = await harness.GroupAsync(group).ConfigureAwait(false);
        var problem = state.Settings.Single(setting => setting.Key == key);
        Assert.IsTrue(state.CanWrite);
        Assert.IsTrue(problem.CanWrite);
        Assert.AreEqual(CameraAgentSettingSource.SettingsFile, problem.Source);
        Assert.IsNotNull(problem.Value);
        Assert.IsNotNull(problem.Problem);
        Assert.IsNull(problem.PendingValue);
        Assert.HasCount(1, state.Settings.Where(setting => setting.Problem is not null));

        using var corrected = JsonDocument.Parse(replacement);
        var saved = await harness.Service.WriteAsync(group,
            new(state.Version, new Dictionary<string, JsonElement> { [key] = corrected.RootElement }), "owner", null, token)
            .ConfigureAwait(false);
        Assert.IsTrue(saved.Outcome is CameraAgentSettingsWriteOutcome.PendingRestart or CameraAgentSettingsWriteOutcome.Applied, saved.Message);
        var repaired = saved.Group!.Settings.Single(setting => setting.Key == key);
        Assert.IsNull(repaired.Problem);
        Assert.IsTrue(JsonElement.DeepEquals(corrected.RootElement, (repaired.PendingValue ?? repaired.Value)!.Value));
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

    [TestMethod]
    public async Task HigherPriorityScalarSwpcOverrideIsReportedInsteadOfUsingTheOperatorList()
    {
        const string group = "spaceWeather";
        const string key = "spaceWeather.products";
        const string configurationKey = "CameraAgent:SpaceWeather:Products";
        using var harness = await CameraAgentSettingsHarness.CreateAsync().ConfigureAwait(false);
        var start = await harness.GroupAsync(group).ConfigureAwait(false);
        var saved = await harness.WriteAsync(group, start.Version,
            new Dictionary<string, object?> { [key] = ScalesSelection }).ConfigureAwait(false);
        Assert.AreEqual(CameraAgentSettingsWriteOutcome.PendingRestart, saved.Outcome, saved.Message);

        harness.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [configurationKey] = "Alerts" });
        var state = await harness.GroupAsync(group).ConfigureAwait(false);
        var overridden = state.Settings.Single(field => field.Key == key);
        Assert.IsTrue(state.CanWrite);
        Assert.IsTrue(state.Settings.Single(field => field.Key == "spaceWeather.enabled").CanWrite);
        Assert.IsFalse(overridden.CanWrite);
        Assert.IsNotNull(overridden.Problem);
        Assert.IsNull(overridden.PendingValue);
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            SpaceWeatherOptions.ReadConfiguredProducts(harness.Configuration, static provider => provider is JsonConfigurationProvider));
    }

    private static Task<CameraAgentSettingsHarness> CreateMeteorHarnessAsync(DurableCaptureDistributionTests.Fixture fixture,
        CaptureControlTelemetry telemetry)
        => CameraAgentSettingsHarness.CreateAsync(runningMeteor: fixture.Options.Value.TransientDetection,
            beforeSettingsFile: configuration => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [CaptureAdmissionCoordinator.MeteorModeConfigurationKey] = "Edge"
            }),
            createMeteorAdmission: configuration => new(fixture.Ingress, fixture.Options, fixture.Time, telemetry,
                configuration: configuration));
}
