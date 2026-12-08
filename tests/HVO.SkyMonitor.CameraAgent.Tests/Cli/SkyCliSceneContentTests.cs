using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Settings;
using HVO.SkyMonitor.CameraAgent.Tests.Settings;
using static HVO.SkyMonitor.CameraAgent.Settings.CameraAgentSettingsCatalogue;

namespace HVO.SkyMonitor.CameraAgent.Tests.Cli;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Cli")]
public sealed class SkyCliSceneContentTests
{
    [TestMethod]
    public async Task ApplyDryRunAndDiffBothReportNoChangesForUnchangedSceneContent()
    {
        using var host = await CameraAgentSettingsHarness.CreateAsync(withSceneContent: true).ConfigureAwait(false);
        using var cli = await CreateCliAsync(host, sceneWritable: true).ConfigureAwait(false);
        var file = await WriteSceneFileAsync(host, cli).ConfigureAwait(false);

        var diff = await cli.RunAsync("config", "diff", file, "--json").ConfigureAwait(false);
        var apply = await cli.RunAsync("config", "apply", file, "--dry-run", "--json").ConfigureAwait(false);

        Assert.AreEqual(0, diff.ExitCode, diff.ToString());
        Assert.AreEqual(0, apply.ExitCode, apply.ToString());
        Assert.AreEqual(0, diff.Json().GetProperty("changes").GetArrayLength());
        Assert.AreEqual(0, apply.Json().GetProperty("changes").GetArrayLength());
        Assert.IsFalse(apply.Json().GetProperty("sent").GetBoolean());
        Assert.IsFalse(cli.Api.Requests.Any(static request => request.Method == "PUT"));
    }

    [TestMethod]
    public async Task ApplyWritesSiteWhenUnchangedSceneContentIsReadOnly()
    {
        using var host = await CameraAgentSettingsHarness.CreateAsync(withSceneContent: true).ConfigureAwait(false);
        using var cli = await CreateCliAsync(host, sceneWritable: false).ConfigureAwait(false);
        var file = await WriteSceneFileAsync(host, cli, "Updated observatory").ConfigureAwait(false);

        var apply = await cli.RunAsync("config", "apply", file).ConfigureAwait(false);

        Assert.AreEqual(0, apply.ExitCode, apply.ToString());
        var write = cli.Api.Requests.Single(static request => request.Method == "PUT");
        Assert.AreEqual(Fake.SettingsRoute + "/site", write.PathAndQuery);
        Assert.AreEqual("Updated observatory", write.BodyJson().GetProperty("values").GetProperty("site.observatoryName").GetString());
    }

    [TestMethod]
    public async Task ApplyRetainsEqualAdvancedOverridesWhenScenePresetChanges()
    {
        using var host = await CameraAgentSettingsHarness.CreateAsync(withSceneContent: true).ConfigureAwait(false);
        using var cli = await CreateCliAsync(host, sceneWritable: true).ConfigureAwait(false);
        var scene = await host.GroupAsync(SceneContentGroup).ConfigureAwait(false);
        var limit = scene.Settings.Single(setting => setting.Key == SkyMapLimitKey).Value!.Value;
        var file = cli.WriteFile("scene.json", JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            settings = new Dictionary<string, JsonElement>
            {
                [DepthPresetKey] = JsonSerializer.SerializeToElement("Exhaustive"),
                [SkyMapLimitKey] = limit
            }
        }));

        var apply = await cli.RunAsync("config", "apply", file, "--dry-run", "--json").ConfigureAwait(false);

        Assert.AreEqual(0, apply.ExitCode, apply.ToString());
        var changes = apply.Json().GetProperty("changes").EnumerateArray().ToArray();
        CollectionAssert.AreEqual(new[] { DepthPresetKey, SkyMapLimitKey },
            changes.Select(static change => change.GetProperty("key").GetString()).ToArray());
        Assert.AreEqual(limit.GetInt32(), changes[1].GetProperty("to").GetInt32());
        Assert.IsFalse(cli.Api.Requests.Any(static request => request.Method == "PUT"));
    }

    private static async Task<CliHarness> CreateCliAsync(CameraAgentSettingsHarness host, bool sceneWritable)
    {
        var state = await host.Service.GetAsync(CancellationToken.None).ConfigureAwait(false);
        var cli = new CliHarness();
        cli.Api.Json("GET", Fake.SettingsRoute + "/catalogue", ToResponse());
        cli.Api.Json("GET", Fake.SettingsRoute, state with
        {
            Groups = state.Groups.Select(group => group.Group == SceneContentGroup
                ? group with { CanWrite = sceneWritable, ReadOnlyReason = sceneWritable ? null : "Scene settings are read-only." }
                : group).ToArray()
        });
        return cli;
    }

    private static async Task<string> WriteSceneFileAsync(CameraAgentSettingsHarness host, CliHarness cli, string? site = null)
    {
        var scene = await host.GroupAsync(SceneContentGroup).ConfigureAwait(false);
        var values = scene.Settings.Where(static setting => setting.Value.HasValue)
            .ToDictionary(static setting => setting.Key, static setting => setting.Value!.Value, StringComparer.Ordinal);
        if (site is not null) values["site.observatoryName"] = JsonSerializer.SerializeToElement(site);
        return cli.WriteFile("scene.json", JsonSerializer.Serialize(new { schemaVersion = 1, settings = values }));
    }
}
