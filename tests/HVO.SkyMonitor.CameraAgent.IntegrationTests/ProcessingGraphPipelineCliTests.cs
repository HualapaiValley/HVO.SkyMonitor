using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.CameraAgent.Authentication;
using HVO.SkyMonitor.CameraAgent.Cli;
using HVO.SkyMonitor.CameraAgent.Cli.Client;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.IntegrationTests.Infrastructure;
using HVO.SkyMonitor.Common.Security;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests;

[TestClass]
[TestCategory("Integration")]
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
[UnsupportedOSPlatform("windows")]
public sealed class ProcessingGraphPipelineCliTests
{
    private const string Graphs = "/api/v1/operations/processing-graphs";
    private const string Policy = "reject-enabled-hard-dependent-v1";
    private const int MaximumRequestBytes = 1024 * 1024;
    private static readonly string[] FanOutConsumers = ["RollingCombination", "CalibratedPreview"];

    [TestMethod]
    public async Task RevisionAndPreviewRespectReadAuthorizationWithoutChangingTheRegistry()
    {
        var fixture = AssemblyHooks.Fixture;
        await WaitForGraphConfigurationAsync(fixture).ConfigureAwait(false);
        using var reader = fixture.CreateCameraAgentClient();
        var key = await CreateKeyAsync(fixture, ApiKeyAccessLevel.Read).ConfigureAwait(false);
        reader.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        var before = await GetJsonAsync(reader, Graphs).ConfigureAwait(false);
        var revisionId = before.GetProperty("activeRevisionId").GetString();
        var detailPath = $"{Graphs}/revisions/{revisionId}";
        var detail = await GetJsonAsync(reader, detailPath).ConfigureAwait(false);
        Assert.AreEqual(revisionId, detail.GetProperty("state").GetProperty("revisionId").GetString());
        Assert.AreEqual(64, detail.GetProperty("state").GetProperty("definitionIdentitySha256").GetString()!.Length);
        Assert.IsGreaterThan(0, detail.GetProperty("definition").GetProperty("nodes").GetArrayLength());

        var pipeline = JsonNode.Parse(detail.GetProperty("pipeline").GetRawText())!;
        var steps = pipeline["steps"]!.AsArray();
        FindStep(steps, "MeasuredStellarAssociations")["enabled"] = false;
        steps.Add(new JsonObject { ["id"] = "layout-route", ["type"] = "Splitter", ["dependsOn"] = new JsonArray("Calibration") });
        steps.Add(new JsonObject { ["id"] = "layout-route-2", ["type"] = "Splitter", ["dependsOn"] = new JsonArray("layout-route") });
        FindStep(steps, "RollingCombination")["dependsOn"] = new JsonArray("layout-route-2");
        FindStep(steps, "CalibratedPreview")["dependsOn"] = new JsonArray("layout-route");
        var draft = new JsonObject
        {
            ["pipeline"] = pipeline,
            ["x-builderLayout"] = new JsonObject { ["layout-route"] = new JsonObject { ["slot"] = "pre", ["rank"] = 2 } }
        };

        using var anonymous = fixture.CreateCameraAgentClient();
        foreach (var response in new[]
        {
            await anonymous.GetAsync(Relative(detailPath)).ConfigureAwait(false),
            await PostAsync(anonymous, draft).ConfigureAwait(false)
        })
        {
            using (response)
                Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        using (var unknown = await reader.GetAsync(Relative($"{Graphs}/revisions/{new string('0', 64)}")).ConfigureAwait(false))
            Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
        using (var malformed = await reader.GetAsync(Relative($"{Graphs}/revisions/invalid")).ConfigureAwait(false))
            Assert.AreEqual(HttpStatusCode.BadRequest, malformed.StatusCode);
        using (var missing = await PostAsync(reader, new JsonObject()).ConfigureAwait(false))
            Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        using (var forbidden = await reader.PostAsJsonAsync(Relative(Graphs + "/revisions"), draft).ConfigureAwait(false))
            Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode);

        using var accepted = await PostAsync(reader, draft).ConfigureAwait(false);
        var preview = await ReadJsonAsync(accepted, HttpStatusCode.OK).ConfigureAwait(false);
        Assert.AreEqual("pre", preview.GetProperty("x-builderLayout").GetProperty("layout-route").GetProperty("slot").GetString());
        var plan = preview.GetProperty("plan");
        Assert.AreEqual(Policy, plan.GetProperty("dependencyPolicy").GetString());
        var desired = plan.GetProperty("desiredNodes").EnumerateArray().ToArray();
        Assert.IsFalse(desired.Any(node => node.GetProperty("alias").GetString() == "Splitter"));
        foreach (var consumer in FanOutConsumers)
        {
            var node = desired.Single(node => node.GetProperty("id").GetString() == consumer);
            Assert.AreEqual("Calibration", Assert.ContainsSingle(node.GetProperty("dependencies").EnumerateArray()).GetString());
        }
        var scene = plan.GetProperty("effectiveNodes").EnumerateArray()
            .Single(node => node.GetProperty("id").GetString() == "ScenePresentation");
        Assert.IsFalse(scene.GetProperty("dependencies").EnumerateArray().Any(dep => dep.GetString() == "MeasuredStellarAssociations"));
        var catalog = plan.GetProperty("nodeCatalog").EnumerateArray()
            .Single(node => node.GetProperty("id").GetString() == "ScenePresentation");
        var optional = catalog.GetProperty("dependencies").EnumerateArray()
            .Single(dep => dep.GetProperty("producerId").GetString() == "MeasuredStellarAssociations");
        Assert.IsFalse(optional.GetProperty("required").GetBoolean());

        FindStep(steps, "Calibration")["enabled"] = false;
        using var rejected = await PostAsync(reader, draft).ConfigureAwait(false);
        var problem = await ReadJsonAsync(rejected, HttpStatusCode.UnprocessableEntity).ConfigureAwait(false);
        Assert.AreEqual("processing-graph.disabled-required-dependency", problem.GetProperty("code").GetString());
        Assert.AreEqual(Policy, problem.GetProperty("dependencyPolicy").GetString());
        var conflict = Assert.ContainsSingle(problem.GetProperty("conflicts").EnumerateArray());
        Assert.AreEqual("Calibration", conflict.GetProperty("disabledNodeId").GetString());
        CollectionAssert.IsSubsetOf(FanOutConsumers,
            conflict.GetProperty("blockingDependents").EnumerateArray().Select(dep => dep.GetString()).ToArray());

        FindStep(steps, "layout-route")["dependsOn"] = new JsonArray("layout-route-2");
        using var cycle = await PostAsync(reader, draft).ConfigureAwait(false);
        var cycleProblem = await ReadJsonAsync(cycle, HttpStatusCode.UnprocessableEntity).ConfigureAwait(false);
        StringAssert.Contains(cycleProblem.GetProperty("title").GetString(), "Splitter dependency cycle", StringComparison.Ordinal);
        Assert.IsTrue(JsonElement.DeepEquals(before, await GetJsonAsync(reader, Graphs).ConfigureAwait(false)));
        Assert.IsTrue(JsonElement.DeepEquals(detail, await GetJsonAsync(reader, detailPath).ConfigureAwait(false)));

        static Task<HttpResponseMessage> PostAsync(HttpClient client, JsonObject document)
            => client.PostAsJsonAsync(Relative(Graphs + "/preview"), document);
    }

    [TestMethod]
    public async Task AuthoringRejectsMalformedBodiesLayoutsAndOversizedRequestsWithoutWriting()
    {
        // TestServer does not enforce Kestrel's request body size limit.
        using var fixture = new CameraAgentIntegrationFixture();
        await fixture.InitializeAsync(useKestrel: true).ConfigureAwait(false);
        await WaitForGraphConfigurationAsync(fixture).ConfigureAwait(false);
        using var client = fixture.CreateCameraAgentClient();
        var key = await CreateKeyAsync(fixture, ApiKeyAccessLevel.ReadWrite).ConfigureAwait(false);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        client.DefaultRequestHeaders.Add("Idempotency-Key", "authoring-body-test");
        var before = await GetJsonAsync(client, Graphs).ConfigureAwait(false);
        var revisionId = before.GetProperty("activeRevisionId").GetString();
        var detail = await GetJsonAsync(client, $"{Graphs}/revisions/{revisionId}").ConfigureAwait(false);
        var draft = new JsonObject
        {
            ["name"] = "body-test",
            ["revision"] = "1",
            ["pipeline"] = JsonNode.Parse(detail.GetProperty("pipeline").GetRawText())
        };
        foreach (var route in new[] { "preview", "revisions" })
        {
            await ExpectStatusAsync(route, "{", HttpStatusCode.BadRequest).ConfigureAwait(false);
            foreach (var layout in new[] { "[]", "\"layout\"", "42", "true" })
            {
                draft["x-builderLayout"] = JsonNode.Parse(layout);
                await ExpectStatusAsync(route, draft.ToJsonString(), HttpStatusCode.BadRequest).ConfigureAwait(false);
            }
            draft["x-builderLayout"] = null;
            var json = draft.ToJsonString();
            var atLimit = json + new string(' ', MaximumRequestBytes - Encoding.UTF8.GetByteCount(json));
            await ExpectStatusAsync(route, atLimit + " ", HttpStatusCode.RequestEntityTooLarge).ConfigureAwait(false);
            await ExpectStatusAsync(route, atLimit + " ", HttpStatusCode.RequestEntityTooLarge, chunked: true).ConfigureAwait(false);
            if (route == "preview")
                await ExpectStatusAsync(route, atLimit, HttpStatusCode.OK).ConfigureAwait(false);
        }

        var steps = draft["pipeline"]!["steps"]!.AsArray();
        FindStep(steps, "CalibratedPreview")["publication"] = new JsonObject { ["persistence"] = 1 };
        await ExpectStatusAsync("preview", draft.ToJsonString(), HttpStatusCode.BadRequest).ConfigureAwait(false);
        FindStep(steps, "CalibratedPreview").AsObject().Remove("publication");
        FindStep(steps, "CalibratedPreview")["type"] = "UnregisteredKindSentinel";
        using var unknown = await client.PostAsJsonAsync(Relative(Graphs + "/preview"), draft).ConfigureAwait(false);
        _ = await ReadJsonAsync(unknown, HttpStatusCode.UnprocessableEntity).ConfigureAwait(false);
        Assert.IsTrue(JsonElement.DeepEquals(before, await GetJsonAsync(client, Graphs).ConfigureAwait(false)));

        async Task ExpectStatusAsync(string route, string json, HttpStatusCode status, bool chunked = false)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Relative($"{Graphs}/{route}"))
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            if (chunked)
                request.Headers.TransferEncodingChunked = true;
            using var response = await client.SendAsync(request).ConfigureAwait(false);
            Assert.AreEqual(status, response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        }
    }

    [TestMethod]
    public async Task CliExportsAndRecreatesTheSameGraphThenManagesItsLifecycle()
    {
        using var fixture = new CameraAgentIntegrationFixture();
        await fixture.InitializeAsync(configureCamera: json =>
        {
            var config = JsonNode.Parse(json)!;
            var steps = config["pipeline"]!["steps"]!.AsArray();
            FindStep(steps, "CalibratedPreview")["publication"] = new JsonObject { ["persistence"] = "durable-local" };
            FindStep(steps, "Preview")["publication"] = new JsonObject { ["persistence"] = "memory-only" };
            return config.ToJsonString();
        }).ConfigureAwait(false);
        await WaitForGraphConfigurationAsync(fixture).ConfigureAwait(false);
        var readKey = await CreateKeyAsync(fixture, ApiKeyAccessLevel.Read).ConfigureAwait(false);
        var writeKey = await CreateKeyAsync(fixture, ApiKeyAccessLevel.ReadWrite).ConfigureAwait(false);
        var key = readKey;
        var input = string.Empty;
        var registry = await SuccessAsync("list").ConfigureAwait(false);
        var originalId = registry.GetProperty("activeRevisionId").GetString()!;
        var original = await SuccessAsync("show", originalId).ConfigureAwait(false);
        AssertPublication(original.GetProperty("pipeline").GetProperty("steps"));
        var catalog = await SuccessAsync("catalog").ConfigureAwait(false);
        var module = catalog.GetProperty("modules").EnumerateArray().Single(module => module.GetProperty("alias").GetString() == "Calibration");
        Assert.AreEqual(JsonValueKind.Object, module.GetProperty("optionsSchema").ValueKind);
        Assert.IsFalse(module.GetProperty("capabilities").GetProperty("systemManaged").GetBoolean());
        Assert.IsGreaterThan(0, catalog.GetProperty("nodeCatalog").GetArrayLength());

        var (code, output, error) = await RunAsync(false, "export", originalId).ConfigureAwait(false);
        Assert.AreEqual(0, code, error);
        Assert.AreEqual(string.Empty, error);
        input = output;
        var exported = JsonSerializer.Deserialize<JsonElement>(output);
        Assert.IsTrue(JsonElement.DeepEquals(original.GetProperty("pipeline"), exported.GetProperty("pipeline")));
        AssertPublication(exported.GetProperty("pipeline").GetProperty("steps"));
        var preview = await SuccessAsync("preview", "-").ConfigureAwait(false);
        AssertPublication(preview.GetProperty("plan").GetProperty("desiredNodes"));
        _ = await SuccessAsync("validate", "--file", "-").ConfigureAwait(false);

        var draft = JsonNode.Parse(input)!.AsObject();
        FindStep(draft["pipeline"]!["steps"]!.AsArray(), "Calibration")["enabled"] = false;
        input = draft.ToJsonString();
        var (blockedCode, blocked, blockedError) = await RunAsync(true, "preview", "-").ConfigureAwait(false);
        Assert.AreEqual(3, blockedCode, blocked + blockedError);
        Assert.AreEqual(string.Empty, blockedError);
        var problem = JsonSerializer.Deserialize<JsonElement>(blocked).GetProperty("error");
        Assert.AreEqual(422, problem.GetProperty("status").GetInt32());
        Assert.AreEqual(Policy, problem.GetProperty("dependencyPolicy").GetString());
        Assert.AreEqual("Calibration", Assert.ContainsSingle(problem.GetProperty("conflicts").EnumerateArray())
            .GetProperty("disabledNodeId").GetString());

        var routed = JsonNode.Parse(output)!.AsObject();
        var routedSteps = routed["pipeline"]!["steps"]!.AsArray();
        routedSteps.Add(new JsonObject { ["id"] = "routing-only", ["type"] = "Splitter", ["dependsOn"] = new JsonArray("Calibration") });
        FindStep(routedSteps, "RollingCombination")["dependsOn"] = new JsonArray("routing-only");
        routed["x-builderLayout"] = new JsonObject { ["routing-only"] = new JsonObject { ["slot"] = "pre" } };
        input = routed.ToJsonString();
        var (readOnlyCode, refusal, refusalError) = await RunAsync(true, "create", "-", "--name", "cli-graph", "--revision", "1")
            .ConfigureAwait(false);
        Assert.AreEqual(3, readOnlyCode, refusal + refusalError);
        Assert.AreEqual(403, JsonSerializer.Deserialize<JsonElement>(refusal).GetProperty("error").GetProperty("status").GetInt32());

        key = writeKey;
        using (var writer = fixture.CreateCameraAgentClient())
        {
            writer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", writeKey);
            writer.DefaultRequestHeaders.Add("Idempotency-Key", "invalid-step-options");
            var invalid = JsonNode.Parse(output)!.AsObject();
            invalid["name"] = "invalid-options";
            var options = FindStep(invalid["pipeline"]!["steps"]!.AsArray(), "RollingCombination")["options"]!;
            foreach (var windowSize in new[] { "{}", "0" })
            {
                options["windowSize"] = JsonNode.Parse(windowSize);
                using var response = await writer.PostAsJsonAsync(Relative(Graphs + "/revisions"), invalid).ConfigureAwait(false);
                _ = await ReadJsonAsync(response, HttpStatusCode.UnprocessableEntity).ConfigureAwait(false);
                input = invalid.ToJsonString();
                var (invalidCode, invalidOut, invalidError) = await RunAsync(true, "create", "-").ConfigureAwait(false);
                Assert.AreEqual(3, invalidCode, invalidOut + invalidError);
                var failure = JsonSerializer.Deserialize<JsonElement>(invalidOut).GetProperty("error");
                Assert.AreEqual("Refused", failure.GetProperty("kind").GetString());
                Assert.AreEqual(422, failure.GetProperty("status").GetInt32());
            }
            Assert.IsTrue(JsonElement.DeepEquals(registry, await SuccessAsync("list").ConfigureAwait(false)));
        }
        input = routed.ToJsonString();
        var created = await SuccessAsync("create", "-", "--name", "cli-graph", "--revision", "1").ConfigureAwait(false);
        var revisionId = created.GetProperty("revisionId").GetString()!;
        Assert.AreNotEqual(originalId, revisionId);
        var saved = await SuccessAsync("show", revisionId).ConfigureAwait(false);
        Assert.IsTrue(JsonElement.DeepEquals(exported.GetProperty("pipeline"), saved.GetProperty("pipeline")));
        AssertPublication(saved.GetProperty("pipeline").GetProperty("steps"));
        Assert.IsFalse(saved.TryGetProperty("x-builderLayout", out _));
        Assert.AreEqual(original.GetProperty("state").GetProperty("definitionIdentitySha256").GetString(),
            saved.GetProperty("state").GetProperty("definitionIdentitySha256").GetString());
        var validated = await SuccessAsync("validate", revisionId).ConfigureAwait(false);
        Assert.AreEqual(JsonValueKind.String, validated.GetProperty("validatedUtc").ValueKind);

        var active = await SuccessAsync("activate", revisionId).ConfigureAwait(false);
        Assert.AreEqual(revisionId, active.GetProperty("activeRevisionId").GetString());
        var originalVersion = registry.GetProperty("stateVersion").GetRawText();
        var (staleCode, stale, staleError) = await RunAsync(true, "rollback", originalId, "--expected-version", originalVersion)
            .ConfigureAwait(false);
        Assert.AreEqual(3, staleCode, stale + staleError);
        Assert.AreEqual(409, JsonSerializer.Deserialize<JsonElement>(stale).GetProperty("error").GetProperty("status").GetInt32());
        Assert.AreEqual(revisionId, (await SuccessAsync("list").ConfigureAwait(false)).GetProperty("activeRevisionId").GetString());
        var restored = await SuccessAsync("rollback", originalId).ConfigureAwait(false);
        Assert.AreEqual(originalId, restored.GetProperty("activeRevisionId").GetString());
        _ = await SuccessAsync("retire", revisionId).ConfigureAwait(false);
        var retired = await SuccessAsync("show", revisionId).ConfigureAwait(false);
        Assert.AreEqual(JsonValueKind.String, retired.GetProperty("state").GetProperty("retiredUtc").ValueKind);
        Assert.IsTrue(JsonElement.DeepEquals(saved.GetProperty("definition"), retired.GetProperty("definition")));

        async Task<JsonElement> SuccessAsync(params string[] args)
        {
            var (exitCode, stdout, stderr) = await RunAsync(true, args).ConfigureAwait(false);
            Assert.AreEqual(0, exitCode, stdout + stderr);
            Assert.AreEqual(string.Empty, stderr);
            return JsonSerializer.Deserialize<JsonElement>(stdout);
        }

        async Task<(int ExitCode, string Out, string Error)> RunAsync(bool json, params string[] args)
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var host = new SkyCliHost
            {
                Out = stdout,
                Error = stderr,
                UserProfile = fixture.StorageRoot,
                GetEnvironmentVariable = name => name switch
                {
                    SkyCredentialStore.UrlVariable => "http://localhost/",
                    SkyCredentialStore.ApiKeyVariable => key,
                    _ => null
                },
                ReadLine = (_, _) => null,
                OpenStandardInput = () => new MemoryStream(Encoding.UTF8.GetBytes(input)),
                CreateHandler = fixture.CreateCameraAgentHandler
            };
            string[] command = json ? ["pipeline", .. args, "--json"] : ["pipeline", .. args];
            var result = await SkyCli.RunAsync(command, host).ConfigureAwait(false);
            return (result, stdout.ToString(), stderr.ToString());
        }
    }

    private static void AssertPublication(JsonElement nodes)
    {
        AssertPersistence("CalibratedPreview", "durable-local");
        AssertPersistence("Preview", "memory-only");

        void AssertPersistence(string id, string expected)
        {
            var node = nodes.EnumerateArray().Single(node => node.GetProperty("id").GetString() == id);
            var persistence = node.GetProperty("publication").GetProperty("persistence");
            Assert.AreEqual(JsonValueKind.String, persistence.ValueKind);
            Assert.AreEqual(expected, persistence.GetString());
        }
    }

    private static JsonNode FindStep(JsonArray steps, string id)
        => steps.Single(step => step!["id"]?.GetValue<string>() == id)!;

    private static Uri Relative(string path) => new(path, UriKind.Relative);

    private static async Task WaitForGraphConfigurationAsync(CameraAgentIntegrationFixture fixture)
    {
        using var scope = fixture.CreateCameraAgentScope();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var configuration = scope.ServiceProvider.GetRequiredService<ICameraAgentConfigurationAccessor>();
        _ = await configuration.WaitForConfigurationAsync(deadline.Token).ConfigureAwait(false);
    }

    private static async Task<string> CreateKeyAsync(CameraAgentIntegrationFixture fixture, ApiKeyAccessLevel access)
    {
        using var scope = fixture.CreateCameraAgentScope();
        var keys = scope.ServiceProvider.GetRequiredService<CameraAgentApiKeyStore>();
        var created = await keys.CreateAsync(fixture.OwnerId, $"pipeline {access}", access, CancellationToken.None).ConfigureAwait(false);
        return created.Token!;
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(Relative(path)).ConfigureAwait(false);
        return await ReadJsonAsync(response, HttpStatusCode.OK).ConfigureAwait(false);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var content = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        Assert.AreEqual(expected, response.StatusCode, content);
        return JsonSerializer.Deserialize<JsonElement>(content);
    }
}
