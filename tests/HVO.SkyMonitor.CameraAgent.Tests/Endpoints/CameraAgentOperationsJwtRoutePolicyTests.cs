using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using HVO.SkyMonitor.CameraAgent.Authentication;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Calibration;
using HVO.SkyMonitor.CameraAgent.Common.Environmental;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using HVO.SkyMonitor.CameraAgent.Configuration;
using HVO.SkyMonitor.CameraAgent.Data;
using HVO.SkyMonitor.CameraAgent.Endpoints;
using HVO.SkyMonitor.CameraAgent.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Endpoints;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Endpoints")]
public sealed class CameraAgentOperationsJwtRoutePolicyTests : IAsyncDisposable
{
    private const string Issuer = "https://idp.invalid/realms/hvo";
    private const string Discovery = Issuer + "/.well-known/openid-configuration";
    private const string Audience = "https://cameraagent.invalid/api";

    private static readonly EndpointCase[] Cases =
    [
        // Environmental operations
        new("environmental", "GetCameraAgentEnvironmentalSources", HttpMethods.Get, "/api/v1/operations/environmental/sources", IsMutate: false),
        new("environmental", "GetCameraAgentEnvironmentalAttempts", HttpMethods.Get, "/api/v1/operations/environmental/attempts", IsMutate: false),
        new("environmental", "GetCameraAgentEnvironmentalHistory", HttpMethods.Get, "/api/v1/operations/environmental/history", IsMutate: false),
        new("environmental", "GetCameraAgentEnvironmentalHistoryDetail", HttpMethods.Get, "/api/v1/operations/environmental/history/ref-1", IsMutate: false),
        new("environmental", "GetCameraAgentEnvironmentalAssociations", HttpMethods.Get, "/api/v1/operations/environmental/captures/11111111-1111-1111-1111-111111111111/associations", IsMutate: false),
        new("environmental", "AcquireCameraAgentEnvironmentalSource", HttpMethods.Post, "/api/v1/operations/environmental/sources/temperature/acquisitions", IsMutate: true),
        // Raw evidence operations
        new("raw-evidence", "ReadCameraAgentRawEvidence", HttpMethods.Get, "/api/v1/operations/raw-evidence", IsMutate: false),
        new("raw-evidence", "RevalidateCameraAgentRawEvidence", HttpMethods.Post, "/api/v1/operations/raw-evidence/revalidate", IsMutate: true),
        new("raw-evidence", "WriteOffCameraAgentRawEvidence", HttpMethods.Post, "/api/v1/operations/raw-evidence/write-off", IsMutate: true),
        // Calibration operations
        new("calibration", "GetCameraAgentCalibrationStatus", HttpMethods.Get, "/api/v1/operations/calibration/status", IsMutate: false),
        new("calibration", "GetCameraAgentCalibrationBundles", HttpMethods.Get, "/api/v1/operations/calibration/bundles", IsMutate: false),
        new("calibration", "GetCameraAgentCalibrationBundle", HttpMethods.Get, "/api/v1/operations/calibration/bundles/bundle-1", IsMutate: false),
        new("calibration", "GetCameraAgentCalibrationAcquisition", HttpMethods.Get, "/api/v1/operations/calibration/acquisitions/job-1", IsMutate: false),
        new("calibration", "AcquireCameraAgentCalibration", HttpMethods.Post, "/api/v1/operations/calibration/acquisitions", IsMutate: true),
        new("calibration", "CancelCameraAgentCalibrationAcquisition", HttpMethods.Post, "/api/v1/operations/calibration/acquisitions/job-1/cancel", IsMutate: true),
        new("calibration", "ActivateCameraAgentCalibrationBundle", HttpMethods.Post, "/api/v1/operations/calibration/bundles/bundle-1/activate", IsMutate: true),
        new("calibration", "RollbackCameraAgentCalibrationBundle", HttpMethods.Post, "/api/v1/operations/calibration/bundles/bundle-1/rollback", IsMutate: true),
        // Processing-lane quarantine operations
        new("processing-lane-quarantine", "ReadCameraAgentProcessingLaneQuarantine", HttpMethods.Get, "/api/v1/operations/processing-lane-quarantine", IsMutate: false),
        new("processing-lane-quarantine", "AcknowledgeCameraAgentProcessingLaneQuarantine", HttpMethods.Post, "/api/v1/operations/processing-lane-quarantine/acknowledge", IsMutate: true)
    ];

    private readonly InProcessJwtProvider _provider = new();
    private WebApplication _app = null!;
    private Dictionary<string, RouteEndpoint> _endpoints = null!;
    private RequestDelegate _pipeline = null!;

    [TestInitialize]
    public void Initialize()
    {
        var oidc = new OidcSettings
        {
            Authority = Issuer,
            MetadataAddress = Discovery,
            ApiAudience = Audience
        };

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        var services = builder.Services;
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<CameraAgentOperatorTelemetry>();
        services.AddSingleton<IEnvironmentalAcquisitionStateStore>(_ => null!);
        services.AddSingleton<ILocalEnvironmentalObservationStore>(_ => null!);
        services.AddSingleton<ILocalEnvironmentalAssociationStore>(_ => null!);
        services.AddSingleton<EnvironmentalOnDemandAcquisitionService>(_ => null!);
        services.AddSingleton<LocalOperationsTokenService>(_ => null!);
        services.AddSingleton<IRawEvidenceOperations>(_ => null!);
        services.AddSingleton<IProcessingLaneQuarantineOperations>(_ => null!);
        services.AddSingleton<SqliteCalibrationLibraryStore>(_ => null!);
        services.AddSingleton<CalibrationOperationsTokenService>(_ => null!);
        services.AddSingleton<CalibrationLibraryOperationsCoordinator>(_ => null!);
        services.AddSingleton<VirtualCalibrationAcquisitionCoordinator>(_ => null!);
        services.AddDbContext<ApplicationDbContext>(options => options.UseSqlite("DataSource=:memory:"));
        services.AddScoped<CameraAgentApiKeyStore>();
        services.AddIdentityCore<ApplicationUser>();
        var users = new Mock<IUserStore<ApplicationUser>>();
        services.AddSingleton(users.Object);
        services.AddSingleton(Options.Create(new LocalIdentityOptions { AdminEmail = "owner@cameraagent.test" }));
        services.AddCameraAgentAuthorization();
        services.AddAuthentication(IdentityConstants.ApplicationScheme)
            .AddCookie(IdentityConstants.ApplicationScheme, options => Program.ConfigureApplicationCookie(options))
            .AddCameraAgentOidc(oidc);
        services.Configure<JwtBearerOptions>(CameraAgentOidcAuthentication.ApiScheme,
            options => options.BackchannelHttpHandler = _provider);

        _app = builder.Build();
        _app.MapCameraAgentEnvironmentalOperationsEndpoints();
        _app.MapCameraAgentRawEvidenceOperationsEndpoints();
        _app.MapCameraAgentCalibrationOperationsEndpoints();
        _app.MapCameraAgentProcessingLaneQuarantineEndpoints();

        var mapped = ((IEndpointRouteBuilder)_app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .ToArray();
        Assert.HasCount(Cases.Length, mapped, "Every endpoint in the four operations route groups must be covered.");
        _endpoints = mapped.ToDictionary(
            endpoint => endpoint.Metadata.GetMetadata<IEndpointNameMetadata>()!.EndpointName,
            StringComparer.Ordinal);

        var pipelineBuilder = new ApplicationBuilder(_app.Services);
        pipelineBuilder.UseAuthentication();
        pipelineBuilder.UseMiddleware<CameraAgentApiKeyAuthenticationMiddleware>();
        pipelineBuilder.UseAuthorization();
        pipelineBuilder.Run(context =>
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        });
        _pipeline = pipelineBuilder.Build();
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync().ConfigureAwait(false);
        }

        _provider.Dispose();
    }

    [TestMethod]
    [DataRow("environmental")]
    [DataRow("raw-evidence")]
    [DataRow("calibration")]
    [DataRow("processing-lane-quarantine")]
    public void SplitOperationsGroup_AssignsReadAndMutatePoliciesExclusively(string group)
    {
        foreach (var entry in CasesFor(group))
        {
            var endpoint = _endpoints[entry.Name];
            var policies = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>()
                .Select(data => data.Policy)
                .ToArray();
            if (entry.IsMutate)
            {
                CollectionAssert.AreEqual(
                    new[] { CameraAgentAuthorizationPolicyNames.OperationsMutateV1 },
                    policies,
                    $"{entry.Name} must require only OperationsMutateV1.");
                Assert.IsTrue(
                    endpoint.Metadata.GetMetadata<IAntiforgeryMetadata>()?.RequiresValidation,
                    $"{entry.Name} must retain antiforgery validation metadata for browser sessions.");
            }
            else
            {
                CollectionAssert.AreEqual(
                    new[] { CameraAgentAuthorizationPolicyNames.OperationsReadV1 },
                    policies,
                    $"{entry.Name} must require only OperationsReadV1.");
            }
        }
    }

    [TestMethod]
    [DataRow("environmental")]
    [DataRow("raw-evidence")]
    [DataRow("calibration")]
    [DataRow("processing-lane-quarantine")]
    public async Task WriteOnlyJwt_AuthorizesMutateRoutesAndRejectsReadRoutesAsync(string group)
    {
        var token = _provider.CreateToken(scope: "hvo:sky:write", isViewer: true);
        foreach (var entry in CasesFor(group))
        {
            var result = await ExecuteAsync(entry, token).ConfigureAwait(false);
            var expected = entry.IsMutate ? StatusCodes.Status200OK : StatusCodes.Status403Forbidden;
            Assert.AreEqual(expected, result.StatusCode, $"{entry.Name} with write-only JWT");
            if (entry.IsMutate)
            {
                Assert.IsTrue(result.ForgeryProtected, $"{entry.Name} must recognize JWT bearer as forgery-protected.");
                StringAssert.StartsWith(result.Actor, "jwt:", StringComparison.Ordinal, $"{entry.Name} must resolve a jwt: audit actor.");
            }
        }
    }

    [TestMethod]
    [DataRow("environmental")]
    [DataRow("raw-evidence")]
    [DataRow("calibration")]
    [DataRow("processing-lane-quarantine")]
    public async Task ReadOnlyJwt_AuthorizesReadRoutesAndRejectsMutateRoutesAsync(string group)
    {
        var token = _provider.CreateToken(scope: "hvo:sky:read");
        foreach (var entry in CasesFor(group))
        {
            var result = await ExecuteAsync(entry, token).ConfigureAwait(false);
            var expected = entry.IsMutate ? StatusCodes.Status403Forbidden : StatusCodes.Status200OK;
            Assert.AreEqual(expected, result.StatusCode, $"{entry.Name} with read-only JWT");
        }
    }

    [TestMethod]
    [DataRow("environmental")]
    [DataRow("raw-evidence")]
    [DataRow("calibration")]
    [DataRow("processing-lane-quarantine")]
    public async Task DualScopeAndAdminJwts_AuthorizeBothReadAndMutateRoutesAsync(string group)
    {
        foreach (var (label, token) in new[]
        {
            ("dual-scope", _provider.CreateToken(scope: "hvo:sky:read hvo:sky:write")),
            ("admin", _provider.CreateToken(isAdmin: true))
        })
        {
            foreach (var entry in CasesFor(group))
            {
                var result = await ExecuteAsync(entry, token).ConfigureAwait(false);
                Assert.AreEqual(StatusCodes.Status200OK, result.StatusCode, $"{entry.Name} with {label} JWT");
            }
        }
    }

    [TestMethod]
    [DataRow("environmental")]
    [DataRow("raw-evidence")]
    [DataRow("calibration")]
    [DataRow("processing-lane-quarantine")]
    public async Task UnauthorizedAndInvalidTokens_AreRejectedAsync(string group)
    {
        var unrelatedScope = _provider.CreateToken(scope: "hvo:other:write");
        var noScope = _provider.CreateToken();
        var viewer = _provider.CreateToken(isViewer: true);
        var wrongAudience = _provider.CreateToken(scope: "hvo:sky:read hvo:sky:write", audience: "https://other.invalid/api");
        var expired = _provider.CreateToken(scope: "hvo:sky:read hvo:sky:write", expirationSeconds: -30);

        foreach (var entry in CasesFor(group))
        {
            Assert.AreEqual(StatusCodes.Status403Forbidden,
                (await ExecuteAsync(entry, unrelatedScope).ConfigureAwait(false)).StatusCode,
                $"{entry.Name} with unrelated-scope JWT");
            Assert.AreEqual(StatusCodes.Status403Forbidden,
                (await ExecuteAsync(entry, noScope).ConfigureAwait(false)).StatusCode,
                $"{entry.Name} with unscoped non-admin JWT");
            Assert.AreEqual(StatusCodes.Status403Forbidden,
                (await ExecuteAsync(entry, viewer).ConfigureAwait(false)).StatusCode,
                $"{entry.Name} with unscoped Viewer JWT");
            Assert.AreEqual(StatusCodes.Status401Unauthorized,
                (await ExecuteAsync(entry, bearerToken: null).ConfigureAwait(false)).StatusCode,
                $"{entry.Name} without credentials");
            Assert.AreEqual(StatusCodes.Status401Unauthorized,
                (await ExecuteAsync(entry, "malformed-jwt").ConfigureAwait(false)).StatusCode,
                $"{entry.Name} with malformed bearer token");
            Assert.AreEqual(StatusCodes.Status401Unauthorized,
                (await ExecuteAsync(entry, wrongAudience).ConfigureAwait(false)).StatusCode,
                $"{entry.Name} with wrong-audience JWT");
            Assert.AreEqual(StatusCodes.Status401Unauthorized,
                (await ExecuteAsync(entry, expired).ConfigureAwait(false)).StatusCode,
                $"{entry.Name} with expired JWT");
        }
    }

    private static EndpointCase[] CasesFor(string group)
    {
        var matches = Cases.Where(entry => string.Equals(entry.Group, group, StringComparison.Ordinal)).ToArray();
        Assert.IsNotEmpty(matches, $"Unknown operations group '{group}'.");
        return matches;
    }

    private async Task<ExecutionResult> ExecuteAsync(EndpointCase entry, string? bearerToken)
    {
        var scope = _app.Services.CreateAsyncScope();
        await using var scopeLease = scope.ConfigureAwait(false);
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.SetEndpoint(_endpoints[entry.Name]);
        context.Request.Scheme = Uri.UriSchemeHttps;
        context.Request.Host = new HostString("cameraagent.invalid");
        context.Request.Method = entry.Method;
        context.Request.Path = entry.Path;
        if (bearerToken is not null)
        {
            context.Request.Headers.Authorization = $"Bearer {bearerToken}";
        }

        using var response = new MemoryStream();
        context.Response.Body = response;
        await _pipeline(context).ConfigureAwait(false);
        return new ExecutionResult(
            context.Response.StatusCode,
            CameraAgentCredentialAccess.IsForgeryProtected(context),
            CameraAgentCredentialAccess.GetOwnerId(context.User));
    }

    private sealed record EndpointCase(string Group, string Name, string Method, string Path, bool IsMutate);

    private sealed record ExecutionResult(int StatusCode, bool ForgeryProtected, string? Actor);

    private sealed class InProcessJwtProvider : HttpMessageHandler
    {
        private readonly RSA _rsa = RSA.Create(2048);
        private readonly RsaSecurityKey _key;

        internal InProcessJwtProvider() => _key = new RsaSecurityKey(_rsa) { KeyId = "unit-rsa" };

        internal string CreateToken(
            string? scope = null,
            bool isAdmin = false,
            string? audience = null,
            int expirationSeconds = 180,
            bool isViewer = false)
        {
            var now = DateTime.UtcNow;
            var claims = new List<Claim>
            {
                new("sub", "unit-service-account")
            };
            if (scope is not null)
            {
                claims.Add(new Claim("scope", scope));
            }

            if (isViewer)
            {
                claims.Add(new Claim("roles", "Viewer"));
            }

            if (isAdmin)
            {
                claims.Add(new Claim("roles", "Admin"));
            }

            var token = new JwtSecurityToken(
                Issuer,
                audience ?? Audience,
                claims,
                now.AddMinutes(-5),
                now.AddSeconds(expirationSeconds),
                new SigningCredentials(_key, SecurityAlgorithms.RsaSha256));
            return new JwtSecurityTokenHandler().WriteToken(token);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsoluteUri == Discovery)
            {
                return Task.FromResult(new HttpResponseMessage
                {
                    Content = JsonContent.Create(new
                    {
                        issuer = Issuer,
                        jwks_uri = Issuer + "/jwks"
                    })
                });
            }

            if (request.RequestUri?.AbsoluteUri == Issuer + "/jwks")
            {
                var parameters = _rsa.ExportParameters(false);
                return Task.FromResult(new HttpResponseMessage
                {
                    Content = JsonContent.Create(new
                    {
                        keys = new[]
                        {
                            new
                            {
                                kty = "RSA",
                                kid = _key.KeyId,
                                use = "sig",
                                n = Base64UrlEncoder.Encode(parameters.Modulus),
                                e = Base64UrlEncoder.Encode(parameters.Exponent)
                            }
                        }
                    })
                });
            }

            throw new HttpRequestException("Unexpected request in unit JWT provider.");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _rsa.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
