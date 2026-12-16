using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Environmental;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Configuration;
using HVO.SkyMonitor.CameraAgent.Data;
using HVO.SkyMonitor.CameraAgent.Endpoints;
using HVO.SkyMonitor.Common.Security;
using HVO.SkyMonitor.Processing;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Endpoints;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Endpoints")]
public sealed class CameraAgentEnvironmentalOperationsEndpointsTests : IAsyncDisposable
{
    private const string Owner = "fixture-owner";
    private const string Email = "owner@environment.test";
    private const string Key = "fixture-command";
    private const string Source = "temperature";
    private static readonly DateTimeOffset Now = new(2026, 1, 15, 8, 0, 0, TimeSpan.Zero);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("environment-command-");
    private readonly Mock<IDeploymentLocationStore> _locations = new();
    private readonly FakeTimeProvider _clock = new(Now);
    private int _sourceCalls;
    private WebApplication _app = null!;
    private RouteEndpoint _endpoint = null!;
    private CommandJournal _commands = null!;
    private SqliteEnvironmentalObservationStore _store = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = _root.FullName });
        builder.Logging.ClearProviders();
        var services = builder.Services;
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddAntiforgery();
        services.AddAuthentication(IdentityConstants.ApplicationScheme)
            .AddCookie(IdentityConstants.ApplicationScheme, options => Program.ConfigureApplicationCookie(options));
        services.AddIdentityCore<ApplicationUser>();
        var users = new Mock<IUserSecurityStampStore<ApplicationUser>>();
        users.Setup(store => store.FindByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => new ApplicationUser
            {
                Id = id,
                IsSiteOwner = id == Owner,
                NormalizedEmail = Email.ToUpperInvariant()
            });
        users.Setup(store => store.GetSecurityStampAsync(It.IsAny<ApplicationUser>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("fixture-stamp");
        services.AddSingleton<IUserStore<ApplicationUser>>(users.Object);
        services.AddSingleton(Options.Create(new LocalIdentityOptions { AdminEmail = Email }));
        services.AddCameraAgentAuthorization();

        var source = new EnvironmentalSourceConfiguration
        {
            Id = Source,
            Type = "VirtualEnvironment",
            Kind = EnvironmentalObservationKind.AirTemperature,
            Triggers = [EnvironmentalAcquisitionTrigger.OnDemand],
            ScheduleEpochUtc = Now,
            ValidForSeconds = 120,
            StaleAfterSeconds = 45,
            Options = CaptureContractJson.SerializeToElement(new VirtualEnvironmentalSourceOptions(2518, Now, 12.5))
        };
        var options = Options.Create(new CameraAgentHostOptions
        {
            RawIngressRoot = _root.FullName,
            EnvironmentalAcquisition = new EnvironmentalAcquisitionOptions { Enabled = true, Sources = [source] }
        });
        _locations.SetupGet(store => store.Active).Returns(Location(Now.AddMinutes(-1)));
        _store = new SqliteEnvironmentalObservationStore(_clock);
        await _store.InitializeAsync(_root.FullName, default).ConfigureAwait(false);
        _commands = new CommandJournal(_store);
        services.AddSingleton(options);
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton<ILocalEnvironmentalObservationStore>(_store);
        services.AddSingleton<ILocalEnvironmentalAssociationStore>(_store);
        services.AddSingleton<IEnvironmentalAcquisitionStateStore>(_store);
        services.AddSingleton<IEnvironmentalOnDemandCommandStore>(_commands);
        services.AddSingleton<LocalOperationsTokenService>();
        services.AddSingleton<Action>(() => _sourceCalls++);
        services.AddSingleton(provider => new EnvironmentalAcquisitionCoordinator(
            new EnvironmentalSourceFactory(provider,
                [new(source.Type, typeof(CountingSource), typeof(VirtualEnvironmentalSourceOptions))]),
            new EnvironmentalObservationPublisher(_store, options, _clock), _locations.Object, options, _clock, _store));
        services.AddSingleton<EnvironmentalOnDemandAcquisitionService>();
        _app = builder.Build();
        _app.MapCameraAgentEnvironmentalOperationsEndpoints();
        _endpoint = ((IEndpointRouteBuilder)_app).DataSources.SelectMany(data => data.Endpoints)
            .OfType<RouteEndpoint>().Single(route =>
                route.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName == "AcquireCameraAgentEnvironmentalSource");
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync().ConfigureAwait(false);
        _store?.Dispose();
        _root.Delete(recursive: true);
    }

    [TestMethod]
    public void AcquisitionRequiresBothOwnerPoliciesAndAntiforgery()
    {
        var policies = _endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(item => item.Policy).ToArray();
        Assert.Contains(CameraAgentAuthorizationPolicyNames.OperationsReadV1, policies);
        Assert.Contains(CameraAgentAuthorizationPolicyNames.OperationsMutateV1, policies);
        Assert.IsTrue(_endpoint.Metadata.GetMetadata<IAntiforgeryMetadata>()?.RequiresValidation);
    }

    [TestMethod]
    [DataRow("guest", "missing", 401)]
    [DataRow("non-owner", "valid", 403)]
    [DataRow("read", "missing", 403)]
    [DataRow("session", "missing", 400)]
    [DataRow("session", "invalid", 400)]
    [DataRow("session", "no-feature", 400)]
    public async Task RefusedRequestsLeaveTheCommandAndObservationJournalEmpty(string caller, string validation, int expected)
    {
        var response = await PostAsync(caller, validation).ConfigureAwait(false);
        Assert.AreEqual(expected, response.Status);
        if (expected == 400) AssertInvalidCommand(response.Body);
        await AssertStateAsync(claims: 0, locationChecks: 0, releases: 0).ConfigureAwait(false);
    }

    [TestMethod]
    [DataRow("session", "valid")]
    [DataRow("read-write", "missing")]
    public async Task AuthorizedCommandsProduceOneObservationAndReplayTheSameReceipt(string caller, string validation)
    {
        var first = await PostAsync(caller, validation).ConfigureAwait(false);
        Assert.AreEqual(200, first.Status);
        var result = JsonSerializer.Deserialize<EnvironmentalOnDemandAcquisitionResult>(first.Body, JsonSerializerOptions.Web)!;
        Assert.IsFalse(result.Replayed);
        Assert.AreEqual(EnvironmentalAcquisitionDisposition.Produced, result.Receipt.Disposition);
        Assert.AreEqual(EnvironmentalAcquisitionTrigger.OnDemand, result.Receipt.Trigger);
        Assert.AreEqual(Now, result.Receipt.ObservedAtUtc);
        Assert.IsNotNull(result.Receipt.ObservationId);
        await AssertStateAsync(1, 1, 0, result.Receipt).ConfigureAwait(false);

        _clock.Advance(TimeSpan.FromSeconds(5));
        var replay = await PostAsync(caller, validation).ConfigureAwait(false);
        Assert.AreEqual(200, replay.Status);
        Assert.AreEqual(result with { Replayed = true },
            JsonSerializer.Deserialize<EnvironmentalOnDemandAcquisitionResult>(replay.Body, JsonSerializerOptions.Web));
        await AssertStateAsync(2, 1, 0, result.Receipt).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task PreEffectiveObservationIsRefusedAfterClaimAndLeavesAnExpiredRunningLease()
    {
        _locations.SetupGet(store => store.Active).Returns(Location(Now.AddMinutes(1)));
        var response = await PostAsync("session", "valid").ConfigureAwait(false);
        Assert.AreEqual(400, response.Status);
        AssertInvalidCommand(response.Body);
        await AssertStateAsync(claims: 1, locationChecks: 1, releases: 1).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task RequestCancellationAfterClaimPropagatesAndReleasesTheLease()
    {
        using var abort = new CancellationTokenSource();
        _commands.AfterClaim = abort.Cancel;
        await Assert.ThrowsAsync<OperationCanceledException>(() => PostAsync("session", "valid", abort.Token))
            .ConfigureAwait(false);
        await AssertStateAsync(claims: 1, locationChecks: 0, releases: 1).ConfigureAwait(false);
    }

    private static DeploymentLocationSnapshot Location(DateTimeOffset effectiveFrom)
        => DeploymentLocationSnapshot.Create("fixture", 1, "test", null, effectiveFrom, Now.AddHours(1),
            35, -113, 520, "UTC");

    // Start at the authenticated principal boundary. No listener, user database or real credentials.
    private async Task<(int Status, string Body)> PostAsync(string caller, string validation, CancellationToken token = default)
    {
        using var scope = _app.Services.CreateScope();
        var user = Principal(caller);
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider, User = user, RequestAborted = token };
        context.SetEndpoint(_endpoint);
        var request = context.Request;
        request.Method = HttpMethods.Post;
        request.Path = $"/api/v1/operations/environmental/sources/{Source}/acquisitions";
        request.RouteValues["sourceId"] = Source;
        request.Headers["Idempotency-Key"] = Key;
        if (validation is "valid" or "invalid")
        {
            var issuance = new DefaultHttpContext { RequestServices = scope.ServiceProvider, User = user };
            var tokens = scope.ServiceProvider.GetRequiredService<IAntiforgery>().GetAndStoreTokens(issuance);
            request.Headers.Cookie = issuance.Response.Headers.SetCookie.ToString().Split(';', 2)[0];
            request.Headers[tokens.HeaderName!] = validation == "valid" ? tokens.RequestToken : "invalid-fixture-token";
        }
        using var body = new MemoryStream("""{"reason":"fixture-check"}"""u8.ToArray());
        request.ContentType = "application/json";
        request.ContentLength = body.Length;
        request.Body = body;
        context.Features.Set<IHttpRequestBodyDetectionFeature>(new BodyDetection());
        using var response = new MemoryStream();
        context.Response.Body = response;
        var pipeline = new ApplicationBuilder(_app.Services);
        pipeline.UseAuthorization();
        if (validation != "no-feature") pipeline.UseAntiforgery();
        pipeline.Run(_endpoint.RequestDelegate!);
        await pipeline.Build()(context).ConfigureAwait(false);

        var validated = context.Features.Get<IAntiforgeryValidationFeature>()?.IsValid;
        if ((caller is "session" or "read-write") && validation != "no-feature")
            Assert.AreEqual(validation == "valid", validated);
        else
            Assert.IsNull(validated);
        return (context.Response.StatusCode, Encoding.UTF8.GetString(response.ToArray()));
    }

    private static ClaimsPrincipal Principal(string caller)
    {
        if (caller == "guest") return new ClaimsPrincipal(new ClaimsIdentity());
        var key = caller is "read" or "read-write";
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, caller == "non-owner" ? "other" : Owner),
                new Claim(CanonicalCredentialClaims.AccountTypeClaim, CanonicalCredentialClaims.UserAccountType),
                new Claim(new IdentityOptions().ClaimsIdentity.SecurityStampClaimType, "fixture-stamp")
            ], key ? ApiKeyAuthenticationOptions.AuthenticationScheme : IdentityConstants.ApplicationScheme);
        if (key)
        {
            identity.AddClaim(new Claim(ApiKeyClaims.AuthenticationType, ApiKeyAuthenticationOptions.AuthenticationScheme));
            identity.AddClaim(new Claim(ApiKeyClaims.AccessLevel,
                caller == "read" ? nameof(ApiKeyAccessLevel.Read) : nameof(ApiKeyAccessLevel.ReadWrite)));
        }
        return new ClaimsPrincipal(identity);
    }

    private static void AssertInvalidCommand(string body)
    {
        using var problem = JsonDocument.Parse(body);
        Assert.AreEqual(400, problem.RootElement.GetProperty("status").GetInt32());
        Assert.AreEqual("The acquisition command is invalid.", problem.RootElement.GetProperty("title").GetString());
        Assert.IsFalse(problem.RootElement.TryGetProperty("detail", out _));
        Assert.DoesNotContain("fixture", body, StringComparison.Ordinal);
    }

    private async Task AssertStateAsync(int claims, int locationChecks, int releases,
        EnvironmentalAcquisitionReceipt? receipt = null)
    {
        var completed = receipt is not null;
        Assert.AreEqual(claims, _commands.Claims);
        Assert.AreEqual(completed ? 1 : 0, _commands.Completions);
        Assert.AreEqual(releases, _commands.Releases);
        Assert.AreEqual(completed ? 1 : 0, _sourceCalls);
        _locations.VerifyGet(store => store.Active, Times.Exactly(locationChecks));

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_root.FullName, ".environment", "environmental-observations.db"),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await connection.OpenAsync().ConfigureAwait(false);
        using var query = connection.CreateCommand();
        query.CommandText = """
            SELECT idempotency_key, source_id, actor_id, reason, observed_unix_ms, status,
                   lease_token, lease_expires_unix_ms, receipt_json
            FROM environmental_on_demand_commands;
            """;
        using var rows = await query.ExecuteReaderAsync().ConfigureAwait(false);
        if (claims > 0)
        {
            Assert.IsTrue(await rows.ReadAsync().ConfigureAwait(false));
            Assert.AreEqual(Key, rows.GetString(0));
            Assert.AreEqual(Source, rows.GetString(1));
            Assert.AreEqual(Owner, rows.GetString(2));
            Assert.AreEqual("fixture-check", rows.GetString(3));
            Assert.AreEqual(Now.ToUnixTimeMilliseconds(), rows.GetInt64(4));
            Assert.AreEqual(completed ? "completed" : "running", rows.GetString(5));
            if (completed)
            {
                Assert.IsTrue(await rows.IsDBNullAsync(6).ConfigureAwait(false));
                Assert.IsTrue(await rows.IsDBNullAsync(7).ConfigureAwait(false));
                Assert.AreEqual(receipt, JsonSerializer.Deserialize<EnvironmentalAcquisitionReceipt>((byte[])rows.GetValue(8)));
            }
            else
            {
                Assert.IsFalse(await rows.IsDBNullAsync(6).ConfigureAwait(false));
                Assert.AreEqual(Now.ToUnixTimeMilliseconds(), rows.GetInt64(7));
                Assert.IsTrue(await rows.IsDBNullAsync(8).ConfigureAwait(false));
            }
        }
        Assert.IsFalse(await rows.ReadAsync().ConfigureAwait(false));
        var attempts = await _store.ReadAttemptsAsync(_root.FullName, 2, default).ConfigureAwait(false);
        var states = await _store.ReadSourceStatesAsync(_root.FullName, default).ConfigureAwait(false);
        var history = await _store.ReadLocalPageAsync(_root.FullName, null, 2, null, default).ConfigureAwait(false);
        if (receipt is not null)
        {
            Assert.AreEqual(receipt.ObservationId, attempts.Single().ObservationId);
            Assert.AreEqual(receipt.ObservationId, states.Single().LastObservationId);
            var fact = history.Items.Single().Fact;
            Assert.AreEqual(receipt.ObservationId, fact.ObservationId);
            Assert.AreEqual(Now, fact.ObservedAtUtc);
            Assert.AreEqual(Now.AddSeconds(45), fact.StaleAfterUtc);
            Assert.AreEqual(Now.AddSeconds(120), fact.ValidThroughUtc);
        }
        else
        {
            Assert.IsEmpty(attempts);
            Assert.IsEmpty(states);
            Assert.IsEmpty(history.Items);
        }
    }

    private sealed class BodyDetection : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }

    [SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes",
        Justification = "EnvironmentalSourceFactory instantiates this source through ActivatorUtilities.")]
    private sealed class CountingSource(EnvironmentalSourceDescriptor descriptor,
        VirtualEnvironmentalSourceOptions options, Action recordCall) : IEnvironmentalSource
    {
        private readonly VirtualEnvironmentalSource _source = new(descriptor, options);
        public EnvironmentalSourceDescriptor Descriptor => _source.Descriptor;

        public ValueTask<EnvironmentalSourceAcquisitionResult> AcquireAsync(
            EnvironmentalSourceAcquisitionContext context, CancellationToken cancellationToken)
        {
            recordCall();
            return _source.AcquireAsync(context, cancellationToken);
        }
    }

    // Count entry into the real command journal, including replays that never reach the source.
    private sealed class CommandJournal(SqliteEnvironmentalObservationStore store) : IEnvironmentalOnDemandCommandStore
    {
        internal int Claims { get; private set; }
        internal int Completions { get; private set; }
        internal int Releases { get; private set; }
        internal Action? AfterClaim { get; set; }

        public async ValueTask<EnvironmentalOnDemandCommandClaim> ClaimOnDemandAsync(string root, string idempotencyKey,
            string payloadSha256, string sourceId, string actorId, string? reason, DateTimeOffset observedAtUtc,
            TimeSpan leaseDuration, CancellationToken cancellationToken)
        {
            Claims++;
            var claim = await store.ClaimOnDemandAsync(root, idempotencyKey, payloadSha256, sourceId, actorId, reason,
                observedAtUtc, leaseDuration, cancellationToken).ConfigureAwait(false);
            AfterClaim?.Invoke();
            return claim;
        }

        public ValueTask CompleteOnDemandAsync(string root, string idempotencyKey, string leaseToken,
            EnvironmentalAcquisitionReceipt receipt, CancellationToken cancellationToken)
        {
            Completions++;
            return store.CompleteOnDemandAsync(root, idempotencyKey, leaseToken, receipt, cancellationToken);
        }

        public ValueTask ReleaseOnDemandAsync(string root, string idempotencyKey, string leaseToken,
            CancellationToken cancellationToken)
        {
            Releases++;
            return store.ReleaseOnDemandAsync(root, idempotencyKey, leaseToken, cancellationToken);
        }
    }
}
