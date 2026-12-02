using System.Security.Claims;
using System.Text;
using HVO.SkyMonitor.CameraAgent.Common.Automation;
using HVO.SkyMonitor.CameraAgent.Endpoints;
using HVO.SkyMonitor.CameraAgent.Tests.Automation;
using HVO.SkyMonitor.Common.Security;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;

namespace HVO.SkyMonitor.CameraAgent.Tests.Endpoints;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Endpoints")]
public sealed class CameraAgentCustomScriptWizardEndpointTests
{
    private const string TokenHeader = "X-CSRF-TOKEN";

    [TestMethod]
    [DataRow("missing")]
    [DataRow("invalid")]
    [DataRow("valid")]
    public async Task ScriptSaveRequiresValidatedAntiforgeryBeforeWritingARevision(string tokenKind)
    {
        using var fixture = new ScriptControlsFixture();
        await fixture.Store.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
        var builder = CreateBuilder(fixture.Store, fixture.Commands);
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAntiforgery(options => options.HeaderName = TokenHeader);
        var app = builder.Build();
        await using var appLease = app.ConfigureAwait(false);
        app.MapCameraAgentAutomationOperationsEndpoints();
        var endpoint = FindEndpoint(app, "SaveCameraAgentAutomation");
        var context = OwnerContext(app);
        context.Request.Method = HttpMethods.Post;
        context.SetEndpoint(endpoint);
        context.Request.Headers["Idempotency-Key"] = "save-script";
        var tokenContext = OwnerContext(app);
        var tokens = app.Services.GetRequiredService<IAntiforgery>().GetAndStoreTokens(tokenContext);
        context.Request.Headers.Cookie = tokenContext.Response.Headers.SetCookie.ToString().Split(';', 2)[0];
        if (tokenKind != "missing")
        {
            context.Request.Headers[TokenHeader] = tokenKind == "valid" ? tokens.RequestToken : "invalid-fixture-token";
        }

        var payload = Encoding.UTF8.GetBytes(
            """{"definitionId":"script","name":"Operator check","enabled":true,"taskKind":"CustomScript","taskTarget":"registered.digest","triggerKind":"Periodic","triggerInterval":60,"expectedVersion":0}""");
        using var body = new MemoryStream(payload);
        context.Request.Body = body;
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = payload.Length;
        context.Features.Set<IHttpRequestBodyDetectionFeature>(new BodyDetectionFeature());
        using var response = new MemoryStream();
        context.Response.Body = response;
        var pipeline = new ApplicationBuilder(app.Services);
        pipeline.UseAntiforgery();
        pipeline.Run(endpoint.RequestDelegate!);

        await pipeline.Build()(context).ConfigureAwait(false);

        var valid = tokenKind == "valid";
        Assert.AreEqual(valid, context.Features.Get<IAntiforgeryValidationFeature>()?.IsValid);
        Assert.AreEqual(valid ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest, context.Response.StatusCode);
        var state = await fixture.Store.GetStateAsync(CancellationToken.None).ConfigureAwait(false);
        Assert.IsEmpty(state.Runs);
        if (valid)
        {
            var saved = state.Definitions.Single();
            Assert.AreEqual(LocalAutomationTaskKind.CustomScript, saved.Definition.TaskKind);
            Assert.AreEqual("owner", saved.Actor);
        }
        else
        {
            Assert.IsEmpty(state.Definitions);
            var error = Encoding.UTF8.GetString(response.ToArray());
            Assert.Contains("automation.antiforgery-invalid", error, StringComparison.Ordinal);
            Assert.DoesNotContain("registered.digest", error, StringComparison.Ordinal);
            Assert.DoesNotContain("invalid-fixture-token", error, StringComparison.Ordinal);
            var retry = await fixture.Store.SaveAsync(ScriptControlsFixture.Save() with
            {
                IdempotencyKey = "save-script",
                Actor = "owner"
            }, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(LocalAutomationCommandStatus.Applied, retry.Status,
                "The rejected request must leave its idempotency key available.");
        }
    }

    [TestMethod]
    public async Task AutomationReadErrorsKeepStoreDiagnosticsOutOfTheResponseAndLogs()
    {
        const string protectedPath = "/protected/fixture/automation.db";
        const string credential = "fixture-credential-value";
        var store = new Mock<ILocalAutomationStore>(MockBehavior.Strict);
        store.Setup(value => value.GetStateAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException($"{protectedPath} {credential}"));
        using var worker = new LocalAutomationOffSweepWorker();
        var builder = CreateBuilder(store.Object, new(store.Object, worker));
        using var logs = new WarningLog();
        builder.Logging.AddProvider(logs);
        var app = builder.Build();
        await using var appLease = app.ConfigureAwait(false);
        app.MapCameraAgentAutomationOperationsEndpoints();
        var context = OwnerContext(app);
        context.Request.Method = HttpMethods.Get;
        using var response = new MemoryStream();
        context.Response.Body = response;

        await FindEndpoint(app, "GetCameraAgentAutomations").RequestDelegate!(context).ConfigureAwait(false);

        Assert.AreEqual(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        var error = Encoding.UTF8.GetString(response.ToArray());
        Assert.Contains("Local automation state is unavailable.", error, StringComparison.Ordinal);
        var warning = logs.Messages.Single();
        Assert.Contains("IOException", warning, StringComparison.Ordinal);
        foreach (var text in new[] { error, warning })
        {
            Assert.DoesNotContain(protectedPath, text, StringComparison.Ordinal);
            Assert.DoesNotContain(credential, text, StringComparison.Ordinal);
        }
    }

    private static WebApplicationBuilder CreateBuilder(ILocalAutomationStore store, LocalAutomationScriptCommands commands)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(commands);
        return builder;
    }

    private static RouteEndpoint FindEndpoint(WebApplication app, string name)
        => ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>()
            .Single(endpoint => endpoint.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName == name);

    private static DefaultHttpContext OwnerContext(WebApplication app) => new()
    {
        RequestServices = app.Services,
        User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "owner"),
            new Claim(CanonicalCredentialClaims.AccountTypeClaim, CanonicalCredentialClaims.UserAccountType)
        ], IdentityConstants.ApplicationScheme))
    };

    private sealed class BodyDetectionFeature : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }

    private sealed class WarningLog : ILoggerProvider, ILogger
    {
        internal List<string> Messages { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                Messages.Add($"{formatter(state, exception)} {exception}");
            }
        }
        public void Dispose() { }
    }
}
