using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using HVO.SkyMonitor.CameraAgent.Endpoints;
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
    public async Task RestoreFileMapsRefusalsToHttpStatus(string state, int expected)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["LifecycleControl:Token"] = "test-restore-token";
        var restore = new FileRestore(state);
        builder.Services.AddSingleton<ICameraAgentSiloRestore>(restore);
        using var app = builder.Build();
        app.MapGroup("/lifecycle").MapSiloRestoreEndpoints(CameraAgentLifecycleEndpoints.IsAuthorized);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(static source => source.Endpoints)
            .OfType<RouteEndpoint>().Single(static candidate => candidate.RoutePattern.RawText == "/lifecycle/silo/restore/file");
        var file = new CameraAgentSiloRestoreFile(new("member", "test-member", "1", new string('a', 64), "raw", true), 64);
        using var request = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(file));
        using var response = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = app.Services };
        context.Request.Method = HttpMethods.Post;
        context.Request.Body = request;
        context.Request.ContentLength = request.Length;
        context.Request.ContentType = "application/json";
        context.Response.Body = response;
        context.Features.Set<IHttpRequestBodyDetectionFeature>(new RequestBodyDetectionFeature());
        if (state != "unauthorized")
            context.Request.Headers["X-HVO-Installation-Token"] = "test-restore-token";

        await endpoint.RequestDelegate!(context).ConfigureAwait(false);
        Assert.AreEqual(expected, context.Response.StatusCode);
        Assert.AreEqual(state == "unauthorized" ? 0 : 1, restore.Calls);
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
            return state == "invalid-request" ? ValueTask.FromException<CameraAgentSiloRestoreContent>(new ArgumentException("Invalid identity."))
                : ValueTask.FromResult(new CameraAgentSiloRestoreContent(state));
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
