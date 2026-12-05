using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Endpoints;
using HVO.SkyMonitor.CameraAgent.Tests.Silo;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.Endpoints;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Endpoints")]
public sealed class SiloRestoreEndpointsTests
{
    [TestMethod]
    [DataRow("invalid-request", StatusCodes.Status400BadRequest)]
    [DataRow("unauthorized", StatusCodes.Status401Unauthorized)]
    [DataRow("missing", StatusCodes.Status404NotFound)]
    [DataRow("integrity-failed", StatusCodes.Status409Conflict)]
    [DataRow("retrieval-required", StatusCodes.Status409Conflict)]
    [DataRow("policy-expired", StatusCodes.Status410Gone)]
    [DataRow("temporarily-unavailable", StatusCodes.Status503ServiceUnavailable)]
    [DataRow("invalid-data", StatusCodes.Status503ServiceUnavailable)]
    public async Task RestoreFileMapsRefusalsToHttpStatus(string state, int expected)
    {
        var restore = new FileRestore(state);
        var file = new CameraAgentSiloRestoreFile(new("member", "test-member", "1", new string('a', 64), "raw", true), 64);
        await AssertResponseAsync(restore, "file", file, expected, authorized: state != "unauthorized",
            emptyResponse: state == "invalid-data").ConfigureAwait(false);
        Assert.AreEqual(state == "unauthorized" ? 0 : 1, restore.Calls);
    }

    [TestMethod]
    public async Task RestorePlanWithCorruptProjectedManifestReturnsUnavailable()
    {
        using var silo = await SiloHarness.CreateAsync().ConfigureAwait(false);
        var draft = SiloRestoreTests.Draft(silo, 1, SiloHarness.Start);
        await silo.PublishAsync(draft).ConfigureAwait(false);
        using (var connection = await silo.Index.OpenConnectionAsync(CancellationToken.None).ConfigureAwait(false))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE publications SET manifest_json = '{' WHERE group_id = $group;";
            command.Parameters.AddWithValue("$group", draft.GroupId);
            Assert.AreEqual(1, await command.ExecuteNonQueryAsync().ConfigureAwait(false));
        }

        using var cache = SiloRestoreTests.Cache(silo);
        using var restore = SiloRestoreTests.Restore(silo, cache);
        var request = new CameraAgentSiloRestoreRequest(new(FromUtc: SiloHarness.Start, ToUtc: SiloHarness.Start.AddHours(1)));
        await Assert.ThrowsExactlyAsync<SiloInvalidObjectException>(
            () => restore.PlanAsync(request, CancellationToken.None).AsTask()).ConfigureAwait(false);
        await AssertResponseAsync(restore, "plan", request, StatusCodes.Status503ServiceUnavailable, emptyResponse: true)
            .ConfigureAwait(false);
    }

    private static async Task AssertResponseAsync<T>(ICameraAgentSiloRestore restore, string route, T payload, int expected,
        bool authorized = true, bool emptyResponse = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["LifecycleControl:Token"] = "test-restore-token";
        builder.Services.AddSingleton(restore);
        using var app = builder.Build();
        app.MapGroup("/lifecycle").MapSiloRestoreEndpoints(CameraAgentLifecycleEndpoints.IsAuthorized);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(static source => source.Endpoints)
            .OfType<RouteEndpoint>().Single(candidate => candidate.RoutePattern.RawText == "/lifecycle/silo/restore/" + route);
        using var request = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(payload));
        using var response = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = app.Services };
        context.Request.Method = HttpMethods.Post;
        context.Request.Body = request;
        context.Request.ContentLength = request.Length;
        context.Request.ContentType = "application/json";
        context.Response.Body = response;
        context.Features.Set<IHttpRequestBodyDetectionFeature>(new RequestBodyDetectionFeature());
        if (authorized)
            context.Request.Headers["X-HVO-Installation-Token"] = "test-restore-token";

        await endpoint.RequestDelegate!(context).ConfigureAwait(false);
        Assert.AreEqual(expected, context.Response.StatusCode);
        if (emptyResponse)
        {
            Assert.AreEqual("no-store", context.Response.Headers.CacheControl.ToString());
            Assert.AreEqual(0L, response.Length);
        }
    }

    private sealed class RequestBodyDetectionFeature : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }

    private sealed class FileRestore(string state) : ICameraAgentSiloRestore
    {
        internal int Calls { get; private set; }

        public ValueTask<CameraAgentSiloRestoreContent> OpenAsync(CameraAgentSiloRestoreFile file, CancellationToken cancellationToken)
        {
            Calls++;
            return state switch
            {
                "invalid-request" => ValueTask.FromException<CameraAgentSiloRestoreContent>(new ArgumentException("Invalid identity.")),
                "invalid-data" => ValueTask.FromException<CameraAgentSiloRestoreContent>(new InvalidDataException("private retention path")),
                _ => ValueTask.FromResult(new CameraAgentSiloRestoreContent(state))
            };
        }

        public ValueTask<CameraAgentSiloRestorePlan> PlanAsync(CameraAgentSiloRestoreRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<CameraAgentSiloRestoreResult> ExecuteAsync(CameraAgentSiloRestoreBatch batch, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public ValueTask<CameraAgentSiloRestoreResult> ExecuteAsync(CameraAgentSiloRestoreBatch batch,
            Func<CameraAgentSiloRestoreProgress, ValueTask> reportProgress, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
