using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Cli.Client;

namespace HVO.SkyMonitor.CameraAgent.Tests.Cli;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Cli")]
public sealed class SkyCliAutomationTests
{
    private const string Route = "/api/v1/operations/automations";
    private static readonly string[] ReplacementTargets = ["keogram:new", "star-trail:new", "daily-summary:new"];
    private const string Settings = "/api/v1/operations/settings/nightlyProducts";

    [TestMethod]
    public async Task SaveAndPreviewSendTheSameSourceWindowAndVersion()
    {
        using var cli = new CliHarness
        {
            StandardInput = """
                {"definitionId":"daily","name":"Daily keogram","enabled":true,"taskKind":"StillImageGeneration",
                 "taskTarget":"keogram:pinned","triggerKind":"SourceWindowClosed","triggerInterval":1,"expectedVersion":2,
                 "sourceWindow":{"contractVersion":"hvo-automation-source-window-policy-v1","kind":"SunriseDay","selection":"AllActualSources","processingSettleAllowance":"00:15:00"}}
                """
        };
        cli.Api.Json("POST", Route + "/definitions", new { status = "Applied" });
        cli.Api.Json("POST", Route + "/preview", new { nextWindow = new { } });
        var preview = await cli.RunAsync("automation", "preview", "-", "--json").ConfigureAwait(false);
        var saved = await cli.RunAsync("automation", "save", "-", "--json").ConfigureAwait(false);
        Assert.AreEqual(0, preview.ExitCode, preview.All);
        Assert.AreEqual(0, saved.ExitCode, saved.All);
        var saveRequest = Assert.ContainsSingle(cli.Api.RequestsTo("POST", Route + "/definitions"));
        var previewRequest = Assert.ContainsSingle(cli.Api.RequestsTo("POST", Route + "/preview"));
        Assert.IsNotNull(saveRequest.IdempotencyKey);
        Assert.IsTrue(JsonElement.DeepEquals(saveRequest.BodyJson(), previewRequest.BodyJson()));
    }

    [TestMethod]
    public async Task RebindKeepsTheProductAndSourceWindowAndUsesTheExpectedVersion()
    {
        using var cli = new CliHarness();
        cli.Api.Json("GET", Route, new
        {
            definitions = new[] { new { version = 3, definition = new
            {
                definitionId = "trail", name = "Trail", enabled = true, taskKind = "StillImageGeneration",
                taskTarget = "star-trail:old", triggerKind = "SourceWindowClosed", triggerInterval = 1,
                sourceWindow = new { kind = "SunriseDay", selection = "DarkNightActualSources" }
            } } },
            registry = new[] { new { taskKind = "StillImageGeneration", available = true, targets = ReplacementTargets } }
        });
        cli.Api.Json("POST", Route + "/definitions", new { status = "Applied" });
        var result = await cli.RunAsync("automation", "rebind", "trail", "--version", "3").ConfigureAwait(false);
        Assert.AreEqual(0, result.ExitCode, result.All);
        var body = Assert.ContainsSingle(cli.Api.RequestsTo("POST", Route + "/definitions")).BodyJson();
        Assert.AreEqual("star-trail:new", body.GetProperty("taskTarget").GetString());
        Assert.AreEqual("SunriseDay", body.GetProperty("sourceWindow").GetProperty("kind").GetString());
        Assert.AreEqual(3, body.GetProperty("expectedVersion").GetInt32());
    }

    [TestMethod]
    public async Task SourceBindingDryRunShowsTheExactAffectedDefinitionsWithoutSaving()
    {
        using var cli = new CliHarness();
        cli.Api.Json("GET", Route + "/products", new { stillSources = new { sources = new[] { new { nodeId = "fixed", graphRevisionId = "active" } } } });
        cli.Api.Json("GET", Settings, new SkySettingsGroupState("nightlyProducts", "absent/active/rig", true, null, []));
        cli.Api.Json("POST", Settings + "/preview", new
        {
            affectedDefinitions = new[] { new SkyAutomationPresetImpact("summary", "Daily image", "Daily Summary", true, "/operations/automations?definition=summary") }
        });
        var result = await cli.RunAsync("automation", "bind-source", "fixed", "--dry-run", "--json").ConfigureAwait(false);
        Assert.AreEqual(0, result.ExitCode, result.All);
        Assert.AreEqual("Daily Summary", result.Json().GetProperty("impact")[0].GetProperty("product").GetString());
        var preview = Assert.ContainsSingle(cli.Api.RequestsTo("POST", Settings + "/preview")).BodyJson();
        Assert.AreEqual("absent/active/rig", preview.GetProperty("expectedVersion").GetString());
        Assert.IsEmpty(cli.Api.RequestsTo("PUT", Settings));
    }
}
