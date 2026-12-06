using System.IO.Pipelines;
using System.Net;
using System.Security.Claims;
using System.Text;
using HVO.SkyMonitor.CameraAgent.Endpoints;
using HVO.SkyMonitor.CameraAgent.Tests.SmallBodies;
using HVO.SkyMonitor.Common.Security;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.Tests.Endpoints;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Endpoints")]
public sealed class CameraAgentSmallBodyOperationsEndpointsTests
{
    [TestMethod]
    [DataRow("ReplaceCameraAgentSmallBodyWatchlist", """{"expectedRevisionSha256":null,"targets":[],"unknown":true}""")]
    [DataRow("RefreshCameraAgentSmallBodies", """{"reason":"operator request","unknown":true}""")]
    [DataRow("ResumeCameraAgentSmallBodies", """{"expectedHaltSinceUtc":"2026-11-27T00:00:00Z","unknown":true}""")]
    public async Task MutationRoutesRejectUnknownJsonProperties(string endpointName, string json)
    {
        using var temp = new SmallBodyTestData.TempDirectory();
        var builder = WebApplication.CreateBuilder();
        builder.Services.Configure<RouteHandlerOptions>(static options => options.ThrowOnBadRequest = false);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["CameraAgent:RawIngressRoot"] = temp.Root });
        builder.Services.AddSiloTestInfrastructure(builder.Configuration);
        var app = builder.Build();
        await using var appLifetime = app.ConfigureAwait(false);
        app.MapCameraAgentSmallBodyOperationsEndpoints();
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(static source => source.Endpoints)
            .Single(endpoint => endpoint.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName == endpointName);

        var bytes = Encoding.UTF8.GetBytes(json);
        using var body = new MemoryStream(bytes);
        using var response = new MemoryStream();
        var pipe = new RequestPipe(body);
        var context = new DefaultHttpContext
        {
            RequestServices = app.Services,
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "owner"),
                    new Claim(CanonicalCredentialClaims.AccountTypeClaim, CanonicalCredentialClaims.UserAccountType)],
                IdentityConstants.ApplicationScheme))
        };
        context.Features.Set<IAntiforgeryValidationFeature>(new ValidAntiforgery());
        context.Features.Set<IHttpRequestBodyDetectionFeature>(new RequestBodyDetection());
        context.Features.Set<IRequestBodyPipeFeature>(pipe);
        context.Request.Method = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Single();
        context.Request.Headers["Idempotency-Key"] = "fixture-key";
        context.Request.Body = body;
        context.Request.ContentLength = bytes.Length;
        context.Request.ContentType = "application/json";
        context.Response.Body = response;
        try
        {
            await endpoint.RequestDelegate!(context).ConfigureAwait(false);
            Assert.AreEqual((int)HttpStatusCode.BadRequest, context.Response.StatusCode);
            Assert.AreEqual(0L, response.Length, "JSON binding should reject the request before the handler returns a problem response.");
        }
        finally { await pipe.Reader.CompleteAsync().ConfigureAwait(false); }
    }

    private sealed class ValidAntiforgery : IAntiforgeryValidationFeature
    {
        public bool IsValid => true;
        public Exception? Error => null;
    }

    private sealed class RequestBodyDetection : IHttpRequestBodyDetectionFeature { public bool CanHaveBody => true; }
    private sealed class RequestPipe(Stream stream) : IRequestBodyPipeFeature { public PipeReader Reader { get; } = PipeReader.Create(stream); }
}
