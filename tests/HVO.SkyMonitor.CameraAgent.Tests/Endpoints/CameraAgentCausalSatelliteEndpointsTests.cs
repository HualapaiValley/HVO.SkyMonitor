using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Authentication;
using HVO.SkyMonitor.CameraAgent.Authorization;
using HVO.SkyMonitor.CameraAgent.Common.Transients;
using HVO.SkyMonitor.CameraAgent.Configuration;
using HVO.SkyMonitor.CameraAgent.Data;
using HVO.SkyMonitor.CameraAgent.Endpoints;
using HVO.SkyMonitor.CameraAgent.Services;
using HVO.SkyMonitor.CameraAgent.Tests.Transients;
using HVO.SkyMonitor.Common.Security;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Tests.Endpoints;

[TestClass]
[TestCategory("Integration")]
[TestProperty("Area", "Endpoints")]
public sealed class CameraAgentCausalSatelliteEndpointsTests
{
    [TestMethod]
    public async Task RoutedReadsAndDecisionsEnforceOwnerPolicyAntiforgeryAndImmutableBindings()
    {
        using var scenario = new CausalReviewScenario();
        var sha = await scenario.SaveAsync(scenario.Assessment).ConfigureAwait(false);
        await scenario.SaveAsync(scenario.Assessment with { Prediction = scenario.Assessment.Prediction with { SnapshotId = new string('9', 64) } }).ConfigureAwait(false);
        var history = $"/api/v1/operations/transients/{scenario.Candidate.CandidateId}/causal-satellite/assessments";
        var detail = history + "/" + sha;
        var corrections = detail + "/corrections";
        var reassess = detail + "/reassessments";
        const string ownerEmail = "owner@satellite.test";
        const string viewerEmail = "viewer@satellite.test";
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = scenario.Root, Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddDbContext<ApplicationDbContext>(options => options.UseSqlite("Data Source=" + Path.Combine(scenario.Root, "identity.db")));
        builder.Services.AddIdentityCore<ApplicationUser>(options => options.Stores.SchemaVersion = IdentitySchemaVersions.Version3)
            .AddEntityFrameworkStores<ApplicationDbContext>().AddClaimsPrincipalFactory<CanonicalLocalUserClaimsPrincipalFactory>().AddSignInManager();
        builder.Services.AddAuthentication(options => options.DefaultScheme = IdentityConstants.ApplicationScheme).AddIdentityCookies();
        builder.Services.ConfigureApplicationCookie(options => Program.ConfigureApplicationCookie(options));
        builder.Services.AddSingleton(Options.Create(new LocalIdentityOptions { AdminEmail = ownerEmail }));
        builder.Services.AddCameraAgentAuthorization();
        builder.Services.AddScoped<CameraAgentApiKeyStore>();
        builder.Services.AddSingleton<CameraAgentOperatorTelemetry>();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(scenario.Root, "keys")));
        builder.Services.AddAntiforgery(options => options.HeaderName = "X-CSRF-TOKEN");
        builder.Services.AddSingleton(scenario.Service);
        var app = builder.Build();
        await using var appLease = app.ConfigureAwait(false);
        app.UseRouting();
        app.UseAuthentication();
        app.UseMiddleware<CameraAgentApiKeyAuthenticationMiddleware>();
        app.UseMiddleware<OwnerBootstrapGateMiddleware>();
        app.UseAuthorization();
        app.UseAntiforgery();
        app.MapGroup("/api/v1/operations").MapCausalSatelliteEndpoints();
        app.MapGet("/token", (HttpContext context, IAntiforgery antiforgery) => Results.Text(antiforgery.GetAndStoreTokens(context).RequestToken!));
        app.MapPost("/login/{email}", async (string email, SignInManager<ApplicationUser> signIn, UserManager<ApplicationUser> users) =>
            await signIn.SignInAsync((await users.FindByEmailAsync(email).ConfigureAwait(false))!, false).ConfigureAwait(false));
        using var scope = app.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.MigrateAsync().ConfigureAwait(false);
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var owner = new ApplicationUser { UserName = ownerEmail, Email = ownerEmail, EmailConfirmed = true, IsSiteOwner = true };
        Assert.IsTrue((await users.CreateAsync(owner).ConfigureAwait(false)).Succeeded);
        Assert.IsTrue((await users.CreateAsync(new ApplicationUser { UserName = viewerEmail, Email = viewerEmail, EmailConfirmed = true }).ConfigureAwait(false)).Succeeded);
        await app.StartAsync().ConfigureAwait(false);
        var request = new CausalReviewDecision(Guid.NewGuid(), "needs-review", "Review both hypotheses.");
        var selection = new { snapshotSha256 = new string('1', 64), solutionSha256 = new string('3', 64) };
        using var anonymous = Client();
        await ExpectAsync(anonymous.GetAsync(new Uri(history, UriKind.Relative)), HttpStatusCode.Unauthorized).ConfigureAwait(false);
        await ExpectAsync(anonymous.PostAsJsonAsync(corrections, request), HttpStatusCode.Unauthorized).ConfigureAwait(false);
        await ExpectAsync(anonymous.PostAsJsonAsync(reassess, selection), HttpStatusCode.Unauthorized).ConfigureAwait(false);
        using var viewer = Client();
        await ExpectAsync(viewer.PostAsync(new Uri("/login/" + viewerEmail, UriKind.Relative), null), HttpStatusCode.OK).ConfigureAwait(false);
        await ExpectAsync(viewer.GetAsync(new Uri(detail, UriKind.Relative)), HttpStatusCode.Forbidden).ConfigureAwait(false);
        await ExpectAsync(viewer.PostAsJsonAsync(corrections, request), HttpStatusCode.Forbidden).ConfigureAwait(false);

        await ExpectAsync(viewer.PostAsJsonAsync(reassess, selection), HttpStatusCode.Forbidden).ConfigureAwait(false);

        using var session = Client();
        await ExpectAsync(session.PostAsync(new Uri("/login/" + ownerEmail, UriKind.Relative), null), HttpStatusCode.OK).ConfigureAwait(false);
        await ExpectAsync(session.GetAsync(new Uri(detail, UriKind.Relative)), HttpStatusCode.OK).ConfigureAwait(false);
        await ExpectAsync(session.PostAsJsonAsync(corrections, request), HttpStatusCode.BadRequest).ConfigureAwait(false);
        await ExpectAsync(session.PostAsJsonAsync(reassess, selection), HttpStatusCode.BadRequest).ConfigureAwait(false);
        var csrf = await session.GetStringAsync(new Uri("/token", UriKind.Relative)).ConfigureAwait(false);
        session.DefaultRequestHeaders.Add("X-CSRF-TOKEN", "invalid");
        await ExpectAsync(session.PostAsJsonAsync(corrections, request), HttpStatusCode.BadRequest).ConfigureAwait(false);
        session.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        session.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrf);
        using var posted = await session.PostAsJsonAsync(corrections, new
        {
            request.CorrectionId,
            request.Decision,
            request.Reason,
            operatorId = "forged",
            recordedUtc = DateTimeOffset.UnixEpoch
        }).ConfigureAwait(false);
        Assert.AreEqual(HttpStatusCode.OK, posted.StatusCode);
        using var receipt = JsonDocument.Parse(await posted.Content.ReadAsStringAsync().ConfigureAwait(false));
        Assert.AreEqual(owner.Id, receipt.RootElement.GetProperty("operatorId").GetString());
        Assert.IsGreaterThan(DateTimeOffset.UnixEpoch, receipt.RootElement.GetProperty("recordedUtc").GetDateTimeOffset());
        await ExpectAsync(session.PostAsJsonAsync(reassess, selection), HttpStatusCode.ServiceUnavailable).ConfigureAwait(false);

        foreach (var access in new[] { ApiKeyAccessLevel.Read, ApiKeyAccessLevel.ReadWrite })
        {
            using var client = Client();
            var key = await scope.ServiceProvider.GetRequiredService<CameraAgentApiKeyStore>().CreateAsync(owner.Id, "satellite review " + access, access, default).ConfigureAwait(false);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key.Token);
            using var page = JsonDocument.Parse(await client.GetStringAsync(new Uri(history + "?pageSize=1", UriKind.Relative)).ConfigureAwait(false));
            var cursor = Uri.EscapeDataString(page.RootElement.GetProperty("nextCursor").GetString()!);
            await ExpectAsync(client.GetAsync(new Uri(history + "?cursor=" + cursor, UriKind.Relative)), HttpStatusCode.OK).ConfigureAwait(false);
            await ExpectAsync(client.GetAsync(new Uri(corrections + "?cursor=" + cursor, UriKind.Relative)), HttpStatusCode.BadRequest).ConfigureAwait(false);
            await ExpectAsync(client.GetAsync(new Uri(history + "?pageSize=26", UriKind.Relative)), HttpStatusCode.BadRequest).ConfigureAwait(false);
            await ExpectAsync(client.GetAsync(new Uri(history + "/" + new string('F', 64), UriKind.Relative)), HttpStatusCode.NotFound).ConfigureAwait(false);
            await ExpectAsync(client.GetAsync(new Uri(corrections, UriKind.Relative)), HttpStatusCode.OK).ConfigureAwait(false);
            await ExpectAsync(client.PostAsJsonAsync(corrections, request), access == ApiKeyAccessLevel.ReadWrite ? HttpStatusCode.OK : HttpStatusCode.Forbidden).ConfigureAwait(false);
            await ExpectAsync(client.PostAsJsonAsync(reassess, selection), access == ApiKeyAccessLevel.ReadWrite ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Forbidden).ConfigureAwait(false);
        }
        await ExpectAsync(session.PostAsJsonAsync(corrections, request with { Reason = "Changed" }), HttpStatusCode.Conflict).ConfigureAwait(false);
        var next = request with { CorrectionId = Guid.NewGuid(), Decision = "dispute", SupersedesCorrectionId = request.CorrectionId };
        await ExpectAsync(session.PostAsJsonAsync(corrections, next), HttpStatusCode.OK).ConfigureAwait(false);
        await ExpectAsync(session.PostAsJsonAsync(corrections, next with { CorrectionId = Guid.NewGuid() }), HttpStatusCode.Conflict).ConfigureAwait(false);
        await ExpectAsync(session.PostAsJsonAsync(corrections, request with { CorrectionId = Guid.NewGuid(), Decision = "confirm" }), HttpStatusCode.BadRequest).ConfigureAwait(false);
        var wrongCandidate = corrections.Replace(scenario.Candidate.CandidateId.ToString(), Guid.NewGuid().ToString(), StringComparison.Ordinal);
        await ExpectAsync(session.GetAsync(new Uri(wrongCandidate, UriKind.Relative)), HttpStatusCode.NotFound).ConfigureAwait(false);

        HttpClient Client() => new(new HttpClientHandler { AllowAutoRedirect = false, CheckCertificateRevocationList = true })
        { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(20) };
    }

    private static async Task ExpectAsync(Task<HttpResponseMessage> pending, HttpStatusCode expected)
    {
        using var response = await pending.ConfigureAwait(false);
        Assert.AreEqual(expected, response.StatusCode, await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }
}
