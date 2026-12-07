using System.Net;
using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Cli.Client;

namespace HVO.SkyMonitor.CameraAgent.Tests.Cli;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Cli")]
public sealed class SkyCliPipelineTests
{
    private const string Graphs = "/api/v1/operations/processing-graphs";
    private const string RevisionRoute = Graphs + "/revisions/rev-1";
    private const int MaximumDocumentBytes = 1024 * 1024;
    private static readonly string[] BlockingDependents = ["preview", "storage"];

    [TestMethod]
    public async Task CreateReadsFileAndStdinAndAppliesIdentityOverrides()
    {
        using var cli = new CliHarness();
        cli.Api.Json("POST", Graphs + "/revisions", new { revisionId = "rev-1", name = "override", revision = "2", lifecycle = "Draft" });
        const string pipeline = """{"schemaVersion":"cameraagent-capture-pipeline-v2","dependencyPolicy":"reject-enabled-hard-dependent-v1","steps":[]}""";
        var path = cli.WriteFile("graph.json", pipeline);
        cli.StandardInput = """{"name":"saved","revision":"1","pipeline":""" + pipeline + ""","x-builderLayout":{"node":{"rank":3}}}""";

        foreach (var input in new[] { path, "-" })
        {
            var created = await cli.RunAsync("pipeline", "create", input, "--name", "override", "--revision", "2", "--reason", "test", "--json")
                .ConfigureAwait(false);
            Assert.AreEqual(0, created.ExitCode, created.All);
            Assert.AreEqual(string.Empty, created.Error);
            Assert.AreEqual("rev-1", created.Json().GetProperty("revisionId").GetString());
        }

        var requests = cli.Api.RequestsTo("POST", Graphs + "/revisions");
        Assert.HasCount(2, requests);
        foreach (var request in requests)
        {
            Assert.IsNotNull(request.IdempotencyKey);
            var body = request.BodyJson();
            Assert.AreEqual("override", body.GetProperty("name").GetString());
            Assert.AreEqual("2", body.GetProperty("revision").GetString());
            Assert.AreEqual("test", body.GetProperty("reason").GetString());
            Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(pipeline), body.GetProperty("pipeline")));
        }
        Assert.AreEqual(3, requests[1].BodyJson().GetProperty("x-builderLayout").GetProperty("node").GetProperty("rank").GetInt32());
    }

    [TestMethod]
    public async Task PreviewLiftsStandaloneBuilderLayoutIntoTheRequestEnvelope()
    {
        using var cli = new CliHarness
        {
            StandardInput = """{"steps":[],"x-builderLayout":{"node":{"rank":3}}}"""
        };
        cli.Api.Json("POST", Graphs + "/preview", new { });

        var result = await cli.RunAsync("pipeline", "preview", "-").ConfigureAwait(false);

        Assert.AreEqual(0, result.ExitCode, result.All);
        var request = Assert.ContainsSingle(cli.Api.RequestsTo("POST", Graphs + "/preview")).BodyJson();
        Assert.AreEqual(3, request.GetProperty("x-builderLayout").GetProperty("node").GetProperty("rank").GetInt32());
        var pipeline = request.GetProperty("pipeline");
        Assert.AreEqual(JsonValueKind.Array, pipeline.GetProperty("steps").ValueKind);
        Assert.IsFalse(pipeline.TryGetProperty("x-builderLayout", out _));
    }

    [TestMethod]
    [DataRow("{", "not valid JSON")]
    [DataRow("""{"steps":[],"x-builderLayout":[]}""", "x-builderLayout must be a JSON object or null")]
    [DataRow("""{"pipeline":{"steps":[]},"x-builderLayout":true}""", "x-builderLayout must be a JSON object or null")]
    public async Task PreviewRejectsMalformedJsonAndInvalidLayoutFromFileAndStdin(string document, string message)
    {
        using var cli = new CliHarness { StandardInput = document };
        var path = cli.WriteFile("graph.json", document);

        foreach (var input in new[] { path, "-" })
        {
            var result = await cli.RunAsync("pipeline", "preview", input, "--json").ConfigureAwait(false);
            Assert.AreEqual(2, result.ExitCode, result.All);
            StringAssert.Contains(result.Json().GetProperty("error").GetProperty("message").GetString(), message,
                StringComparison.Ordinal);
        }
        Assert.IsEmpty(cli.Api.Requests);
    }

    [TestMethod]
    public async Task PipelineDocumentEnforcesOneMiBOfBytesForFileAndStdin()
    {
        const string header = """{"steps":[]}""";
        var atLimit = header.PadRight(MaximumDocumentBytes);
        var oversized = atLimit + " ";
        using var cli = new CliHarness { StandardInput = atLimit };
        cli.Api.Json("POST", Graphs + "/preview", new { });
        var acceptedPath = cli.WriteFile("accepted.json", atLimit);
        var oversizedPath = cli.WriteFile("oversized.json", oversized);
        foreach (var input in new[] { acceptedPath, "-" })
        {
            var result = await cli.RunAsync("pipeline", "preview", input).ConfigureAwait(false);
            Assert.AreEqual(0, result.ExitCode, result.All);
        }

        cli.StandardInput = oversized;
        foreach (var input in new[] { oversizedPath, "-" })
        {
            var result = await cli.RunAsync("pipeline", "preview", input, "--json").ConfigureAwait(false);
            Assert.AreEqual(2, result.ExitCode, result.All);
            StringAssert.Contains(result.Json().GetProperty("error").GetProperty("message").GetString(),
                "larger than 1 MiB", StringComparison.Ordinal);
        }
        Assert.HasCount(2, cli.Api.Requests);
    }

    [TestMethod]
    public async Task LifecycleCommandsRespectExplicitVersionAndSendOneMutation()
    {
        using var cli = new CliHarness();
        var state = new { stateVersion = 7, activeRevisionId = "rev-1", revisions = Array.Empty<object>() };
        cli.Api.Json("GET", Graphs, state)
            .Json("POST", RevisionRoute + "/activate", state)
            .Json("POST", RevisionRoute + "/rollback", state)
            .Json("POST", RevisionRoute + "/retire", state);

        var activated = await cli.RunAsync("pipeline", "activate", "rev-1", "--json").ConfigureAwait(false);
        Assert.AreEqual(0, activated.ExitCode, activated.All);
        Assert.AreEqual(7, activated.Json().GetProperty("stateVersion").GetInt64());
        foreach (var action in new[] { "rollback", "retire" })
        {
            var result = await cli.RunAsync("pipeline", action, "rev-1", "--expected-version", "5", "--reason", "operator")
                .ConfigureAwait(false);
            Assert.AreEqual(0, result.ExitCode, result.All);
            var request = Assert.ContainsSingle(cli.Api.RequestsTo("POST", RevisionRoute + "/" + action));
            Assert.AreEqual(5, request.BodyJson().GetProperty("expectedVersion").GetInt64());
            Assert.AreEqual("operator", request.BodyJson().GetProperty("reason").GetString());
            Assert.IsNotNull(request.IdempotencyKey);
        }
        Assert.HasCount(1, cli.Api.RequestsTo("GET", Graphs));
        Assert.AreEqual(7, Assert.ContainsSingle(cli.Api.RequestsTo("POST", RevisionRoute + "/activate"))
            .BodyJson().GetProperty("expectedVersion").GetInt64());
    }

    [TestMethod]
    public async Task PreviewPrintsDependencyConflictsInTextAndJson()
    {
        using var cli = new CliHarness { StandardInput = """{"pipeline":{"steps":[]}}""" };
        cli.Api.Problem("POST", Graphs + "/preview", HttpStatusCode.UnprocessableEntity, "Enabled processing nodes require disabled inputs.",
            SkyPipelineRoutes.DisabledDependencyCode, new
            {
                dependencyPolicy = "reject-enabled-hard-dependent-v1",
                conflicts = new[] { new { disabledNodeId = "cal", blockingDependents = BlockingDependents } }
            });

        var text = await cli.RunAsync("pipeline", "preview", "-").ConfigureAwait(false);
        Assert.AreEqual(3, text.ExitCode);
        Assert.AreEqual(string.Empty, text.Out);
        StringAssert.Contains(text.Error, "cal is required by preview, storage.", StringComparison.Ordinal);

        var json = await cli.RunAsync("pipeline", "validate", "--file", "-", "--json").ConfigureAwait(false);
        Assert.AreEqual(3, json.ExitCode);
        Assert.AreEqual(string.Empty, json.Error);
        var error = json.Json().GetProperty("error");
        Assert.AreEqual(SkyPipelineRoutes.DisabledDependencyCode, error.GetProperty("code").GetString());
        var conflict = Assert.ContainsSingle(error.GetProperty("conflicts").EnumerateArray());
        Assert.AreEqual("cal", conflict.GetProperty("disabledNodeId").GetString());
        Assert.HasCount(2, conflict.GetProperty("blockingDependents").EnumerateArray().ToArray());
    }

    [TestMethod]
    public async Task InvalidInputIsAUsageErrorBeforeConnecting()
    {
        using var cli = new CliHarness { StandardInput = """{"pipeline": 1}""" };
        var invalid = await cli.RunAsync("pipeline", "preview", "-", "--json").ConfigureAwait(false);
        Assert.AreEqual(2, invalid.ExitCode);
        Assert.AreEqual("Usage", invalid.Json().GetProperty("error").GetProperty("kind").GetString());

        var ambiguous = await cli.RunAsync("pipeline", "validate", "rev-1", "--file", "-", "--json").ConfigureAwait(false);
        Assert.AreEqual(2, ambiguous.ExitCode);
        Assert.AreEqual(string.Empty, ambiguous.Error);
        Assert.IsEmpty(cli.Api.Requests);
    }

    [TestMethod]
    public async Task InterruptedPreviewReportsExit130AsJson()
    {
        using var cli = new CliHarness { StandardInput = """{"pipeline":{"steps":[]}}""" };
        using var stop = new CancellationTokenSource();
        cli.Api.Hang = true;
        cli.Api.OnRequest = _ => stop.Cancel();

        var result = await cli.RunAsync(stop.Token, "pipeline", "preview", "-", "--json").ConfigureAwait(false);

        Assert.AreEqual(130, result.ExitCode, result.All);
        Assert.AreEqual("Interrupted", result.Json().GetProperty("error").GetProperty("kind").GetString());
        Assert.AreEqual(string.Empty, result.Error);
        Assert.HasCount(1, cli.Api.RequestsTo("POST", Graphs + "/preview"));
    }

    [TestMethod]
    public async Task PipelineHelpAdvertisesEveryOperation()
    {
        using var cli = new CliHarness();
        var help = await cli.RunAsync("pipeline", "--help").ConfigureAwait(false);
        Assert.AreEqual(0, help.ExitCode, help.All);
        foreach (var command in new[] { "list", "show", "export", "catalog", "preview", "create", "validate", "activate", "rollback", "retire" })
            StringAssert.Contains(help.Out, command, StringComparison.Ordinal);
        Assert.IsEmpty(cli.Api.Requests);
    }
}
