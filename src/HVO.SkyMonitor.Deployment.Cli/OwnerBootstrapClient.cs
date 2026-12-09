using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Diagnostics.CodeAnalysis;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment;

internal interface IOwnerBootstrapClient
{
    /// <summary>
    /// Waits for successful application health and the catalog check for <paramref name="expectedCatalog"/>.
    /// With <paramref name="allowQuarantinedReadiness"/>, an otherwise ready host whose only unhealthy checks are a
    /// processing-lane quarantine is ready too.
    /// </summary>
    Task WaitForHealthAsync(
        ApprovedCatalogContract expectedCatalog,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null,
        bool allowQuarantinedReadiness = false);
    Task<string> ReadStateAsync(string ownerEmail, string password, CancellationToken cancellationToken);
    Task<string> ReadInstallationStateAsync(string verificationToken, CancellationToken cancellationToken);
    // Pre-mutation callers must compare the current running installation, not only read its owner state.
    Task<VerifiedInstallation> ReadInstallationStateAsync(
        string verificationToken, InstallationVerificationExpectation expectation, CancellationToken cancellationToken)
        => VerifyInstallationAsync(verificationToken, expectation, cancellationToken);
    Task<VerifiedInstallation> VerifyInstallationAsync(
        string verificationToken,
        InstallationVerificationExpectation expectation,
        CancellationToken cancellationToken);
}

internal sealed record InstallationVerificationExpectation(
    string AgentId,
    string OwnerEmail,
    string OwnerBootstrapState,
    string ConfigurationSha256,
    string RigProfileSha256,
    string ScheduleSha256,
    string DeploymentLocationId,
    long DeploymentLocationVersion,
    string DeploymentLocationSha256,
    HVO.SkyMonitor.Deployment.Contracts.CameraAgentReplayProfile ReplayProfile,
    HVO.SkyMonitor.Deployment.Contracts.CatalogInstallationIdentity Catalog,
    bool AllowCompletedPasswordReplacement = false,
    CatalogInstallationIdentity? DeepSkyCatalog = null,
    bool AllowNewerDeploymentLocation = false,
    LifecycleConfigurationIdentity? AlternateConfiguration = null);

internal sealed record VerifiedInstallation(string OwnerBootstrapState, long DeploymentLocationVersion, string DeploymentLocationSha256)
{
    public InstanceManifest ApplyLocationTo(InstanceManifest manifest)
        => DeploymentLocationVersion <= manifest.DeploymentLocationVersion ? manifest : manifest with
        {
            DeploymentLocationVersion = DeploymentLocationVersion,
            DeploymentLocationSha256 = DeploymentLocationSha256
        };
}

internal sealed class OwnerBootstrapClient(
    Uri baseAddress,
    HttpMessageHandler? handler,
    TimeSpan? protectedReadTimeout,
    TimeProvider timeProvider) : IOwnerBootstrapClient
{
    internal static readonly TimeSpan ProtectedReadTimeout = TimeSpan.FromSeconds(120);
    internal const string VerificationStateHeader = "X-HVO-Installation-Verification";
    internal const string ScrubPendingState = "scrub-pending";

    private readonly TimeSpan _protectedReadTimeout = protectedReadTimeout is null
        ? ProtectedReadTimeout
        : protectedReadTimeout >= TimeSpan.FromMilliseconds(1) && protectedReadTimeout <= ProtectedReadTimeout
            ? protectedReadTimeout.Value
            : throw new ArgumentOutOfRangeException(nameof(protectedReadTimeout));

    private static readonly Regex AntiforgeryToken = new(
        "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    // The native startup acceptance test also activates this constructor via reflection.
    public OwnerBootstrapClient(
        Uri baseAddress,
        HttpMessageHandler? handler = null,
        TimeSpan? protectedReadTimeout = null)
        : this(baseAddress, handler, protectedReadTimeout, TimeProvider.System)
    {
    }

    public async Task WaitForHealthAsync(
        ApprovedCatalogContract expectedCatalog,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null,
        bool allowQuarantinedReadiness = false)
    {
        ArgumentNullException.ThrowIfNull(expectedCatalog);
        cancellationToken.ThrowIfCancellationRequested();
        var budget = timeout ?? TimeSpan.FromMinutes(3);
        using var deadline = new CancellationTokenSource(budget, timeProvider);
        using var probeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var probeToken = probeCancellation.Token;
        using var ownedHandler = handler is null
            ? new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                CheckCertificateRevocationList = true
            }
            : null;
        using var client = new HttpClient(handler ?? ownedHandler!, disposeHandler: false)
        {
            BaseAddress = baseAddress,
            MaxResponseContentBufferSize = 1024 * 1024,
            Timeout = TimeSpan.FromSeconds(5)
        };
        string? latest = null;
        string[] unhealthyChecks = [];
        try
        {
            while (true)
            {
                probeToken.ThrowIfCancellationRequested();
                try
                {
                    using var alive = await client.GetAsync(new Uri("/alive", UriKind.Relative), probeToken).ConfigureAwait(false);
                    using var health = await client.GetAsync(new Uri("/health", UriKind.Relative), probeToken).ConfigureAwait(false);
                    var body = await health.Content.ReadAsStringAsync(probeToken).ConfigureAwait(false);
                    probeToken.ThrowIfCancellationRequested();
                    if (alive.IsSuccessStatusCode && health.IsSuccessStatusCode)
                    {
                        using var document = JsonDocument.Parse(body);
                        if (document.RootElement.GetProperty("status").GetString() is "Healthy" or "Degraded" &&
                            QuarantinedReadiness.CatalogMatches(document.RootElement, expectedCatalog))
                        {
                            probeToken.ThrowIfCancellationRequested();
                            return;
                        }
                        unhealthyChecks = [];
                        latest = "CameraAgent readiness report or catalog identity does not match the instance.";
                    }
                    else if (health.StatusCode == HttpStatusCode.ServiceUnavailable)
                    {
                        using var document = JsonDocument.Parse(body);
                        unhealthyChecks = CameraAgentHealthReport.UnhealthyChecks(document.RootElement);
                        latest = "CameraAgent /health returned HTTP 503.";
                        if (allowQuarantinedReadiness && alive.IsSuccessStatusCode)
                        {
                            if (QuarantinedReadiness.TryAccept(document.RootElement, expectedCatalog, out var reason))
                            {
                                probeToken.ThrowIfCancellationRequested();
                                return;
                            }
                            latest = reason;
                        }
                    }
                    else
                    {
                        unhealthyChecks = [];
                        latest = $"CameraAgent /alive returned HTTP {(int)alive.StatusCode} and /health returned HTTP {(int)health.StatusCode}.";
                    }
                }
                catch (OperationCanceledException) when (!probeToken.IsCancellationRequested)
                {
                    unhealthyChecks = [];
                    latest = "A CameraAgent health probe timed out.";
                }
                catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException)
                {
                    unhealthyChecks = [];
                    latest = exception.Message;
                }
                await Task.Delay(TimeSpan.FromSeconds(2), timeProvider, probeToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || deadline.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var checks = unhealthyChecks.Length == 0
                ? string.Empty
                : $" Unhealthy checks: {string.Join(", ", unhealthyChecks.Select(CameraAgentStateDiagnostics.Identity))}.";
            var diskPressureRecovery = unhealthyChecks.Contains(CameraAgentHealthReport.DiskPressureCheck, StringComparer.Ordinal)
                ? " Check the affected volume and free space or grow it if capacity is low."
                : string.Empty;
            throw InstallerException.Formatted(
                $"CameraAgent health did not become ready within {budget.TotalSeconds:g} seconds.{checks} " +
                CameraAgentStateDiagnostics.Message(latest ?? "No complete health report was received.") + diskPressureRecovery);
        }
    }

    public async Task<string> ReadStateAsync(string ownerEmail, string password, CancellationToken cancellationToken)
    {
        using var client = await LoginAsync(ownerEmail, password, cancellationToken).ConfigureAwait(false);
        using var status = await client.GetAsync(
            new Uri("/api/internal/owner-bootstrap/status", UriKind.Relative), cancellationToken).ConfigureAwait(false);
        if (status.StatusCode != HttpStatusCode.OK)
        {
            throw new InstallerException("The owner bootstrap credential did not authenticate.");
        }
        using var json = JsonDocument.Parse(await status.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
        return json.RootElement.GetProperty("state").GetString()
            ?? throw new InstallerException("Owner bootstrap status omitted its state.");
    }

    public async Task<VerifiedInstallation> VerifyInstallationAsync(
        string verificationToken,
        InstallationVerificationExpectation expectation,
        CancellationToken cancellationToken)
    {
        using var json = await ReadInstallationVerificationAsync(verificationToken, cancellationToken).ConfigureAwait(false);
        var value = json.RootElement;
        var ownerBootstrapState = value.GetProperty("ownerBootstrapState").GetString();
        // This token-protected endpoint in beta.1 loads the installation snapshot with strict retained
        // validation. Its location identity comes from the verified protected history on the instance.
        var locationSha256 = value.TryGetProperty("deploymentLocationSha256", out var locationHash) &&
                             locationHash.ValueKind == JsonValueKind.String ? locationHash.GetString() : null;
        long version = 0;
        var locationMatches = value.TryGetProperty("deploymentLocationVersion", out var locationVersion) &&
                              locationVersion.ValueKind == JsonValueKind.Number &&
                              locationVersion.TryGetInt64(out version) &&
                              locationSha256 is { Length: 64 } && locationSha256.All(Uri.IsHexDigit) &&
                              (version == expectation.DeploymentLocationVersion
                                  ? locationSha256.Equals(expectation.DeploymentLocationSha256, StringComparison.OrdinalIgnoreCase)
                                  : expectation.AllowNewerDeploymentLocation && version > expectation.DeploymentLocationVersion);
        var replayProfileMatches = value.TryGetProperty("replayProfile", out var replayProfile)
            ? replayProfile.GetString() == expectation.ReplayProfile.ToString()
            : expectation.ReplayProfile == HVO.SkyMonitor.Deployment.Contracts.CameraAgentReplayProfile.InProcess;
        var configurationSha256 = Lower(value, "configurationSha256");
        var rigSha256 = Lower(value, "rigProfileSha256");
        var scheduleSha256 = Lower(value, "scheduleSha256");
        var configurationMatches =
            (configurationSha256 == expectation.ConfigurationSha256 &&
             rigSha256 == expectation.RigProfileSha256 && scheduleSha256 == expectation.ScheduleSha256) ||
            (expectation.AlternateConfiguration is { } alternate &&
             configurationSha256 == alternate.ConfigurationSha256 &&
             rigSha256 == alternate.RigProfileSha256 && scheduleSha256 == alternate.ScheduleSha256);
        var matches = value.GetProperty("agentId").GetString() == expectation.AgentId &&
                      value.GetProperty("ownerEmail").GetString() == expectation.OwnerEmail &&
                      IsAllowedOwnerBootstrapState(
                          expectation.OwnerBootstrapState,
                          ownerBootstrapState,
                          expectation.AllowCompletedPasswordReplacement) &&
                      configurationMatches &&
                      value.GetProperty("deploymentLocationId").GetString() == expectation.DeploymentLocationId &&
                      locationMatches &&
                      value.GetProperty("rawIngressRoot").GetString() == "/app/data/raw" &&
                      replayProfileMatches &&
                      value.GetProperty("catalogId").GetString() == expectation.Catalog.CatalogId &&
                      value.GetProperty("packageVersion").GetString() == expectation.Catalog.PackageVersion &&
                      value.GetProperty("schemaVersion").GetString() == expectation.Catalog.SchemaVersion &&
                      value.GetProperty("preprocessingVersion").GetString() == expectation.Catalog.PreprocessingVersion &&
                      Lower(value, "databaseSha256") == expectation.Catalog.DatabaseSha256 &&
                      value.GetProperty("databaseLength").GetInt64() == expectation.Catalog.DatabaseLength &&
                      value.GetProperty("rowCount").GetInt64() == expectation.Catalog.RowCount;
        var hasDeepSky = value.TryGetProperty("deepSkyCatalog", out var deepSky) && deepSky.ValueKind != JsonValueKind.Null;
        matches &= expectation.DeepSkyCatalog is { } selectedDeepSky
            ? hasDeepSky && deepSky.GetProperty("catalogId").GetString() == selectedDeepSky.CatalogId &&
              deepSky.GetProperty("packageVersion").GetString() == selectedDeepSky.PackageVersion &&
              deepSky.GetProperty("schemaVersion").GetString() == selectedDeepSky.SchemaVersion &&
              deepSky.GetProperty("preprocessingVersion").GetString() == selectedDeepSky.PreprocessingVersion &&
              Lower(deepSky, "databaseSha256") == selectedDeepSky.DatabaseSha256
            : !hasDeepSky;
        if (!matches)
        {
            throw new InstallerException("CameraAgent reported installation identities that differ from the installer manifest.");
        }
        return new VerifiedInstallation(ownerBootstrapState!, version, Convert.ToHexStringLower(Convert.FromHexString(locationSha256!)));
    }

    public async Task<string> ReadInstallationStateAsync(
        string verificationToken,
        CancellationToken cancellationToken)
    {
        using var json = await ReadInstallationVerificationAsync(verificationToken, cancellationToken).ConfigureAwait(false);
        return json.RootElement.GetProperty("ownerBootstrapState").GetString()
            ?? throw new InstallerException("CameraAgent installation verification omitted its owner bootstrap state.");
    }

    private async Task<JsonDocument> ReadInstallationVerificationAsync(
        string verificationToken,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_protectedReadTimeout);
        using var ownedHandler = handler is null ? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            CheckCertificateRevocationList = true
        } : null;
        using var client = new HttpClient(handler ?? ownedHandler!, disposeHandler: false)
        {
            BaseAddress = baseAddress,
            // One finite deadline covers both the request and response body, not just the headers.
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.Add("X-HVO-Installation-Token", verificationToken);
        try
        {
            while (true)
            {
                using (var response = await client.GetAsync(
                    new Uri("/api/internal/owner-bootstrap/installation-verification", UriKind.Relative), deadline.Token)
                    .ConfigureAwait(false))
                {
                    var scrubPending = response.StatusCode == HttpStatusCode.ServiceUnavailable &&
                        response.Headers.TryGetValues(VerificationStateHeader, out var states) &&
                        states.Contains(ScrubPendingState, StringComparer.Ordinal);
                    if (!scrubPending)
                    {
                        response.EnsureSuccessStatusCode();
                        var body = await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false);
                        deadline.Token.ThrowIfCancellationRequested();
                        return JsonDocument.Parse(body);
                    }
                }
                // Only the explicit new-agent pending response is retryable. Requests,
                // retry delays and the final body all spend the same finite budget.
                await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new InstallerException("CameraAgent installation verification request timed out.");
        }
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The returned HttpClient owns the handler and the caller disposes the client.")]
    private async Task<HttpClient> LoginAsync(
        string ownerEmail,
        string password,
        CancellationToken cancellationToken)
    {
        var client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            CookieContainer = new CookieContainer(),
            CheckCertificateRevocationList = true
        })
        {
            BaseAddress = baseAddress,
            Timeout = TimeSpan.FromSeconds(15)
        };
        var succeeded = false;
        try
        {
            using var page = await client.GetAsync(new Uri("/Account/Login", UriKind.Relative), cancellationToken)
                .ConfigureAwait(false);
            page.EnsureSuccessStatusCode();
            var html = await page.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var match = AntiforgeryToken.Match(html);
            if (!match.Success)
            {
                throw new InstallerException("The CameraAgent login page omitted its antiforgery token.");
            }

            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = WebUtility.HtmlDecode(match.Groups[1].Value),
                ["Input.Email"] = ownerEmail,
                ["Input.Password"] = password,
                ["Input.RememberMe"] = "false",
                ["_handler"] = "login"
            });
            using var login = await client.PostAsync(new Uri("/Account/Login", UriKind.Relative), form, cancellationToken)
                .ConfigureAwait(false);
            if (login.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.SeeOther) ||
                !IsLocalRedirect(login.Headers.Location))
            {
                throw new InstallerException("The CameraAgent login response was invalid.");
            }
            succeeded = true;
            return client;
        }
        finally
        {
            if (!succeeded)
            {
                client.Dispose();
            }
        }
    }

    private bool IsLocalRedirect(Uri? location)
    {
        if (location is null)
        {
            return false;
        }
        if (!location.IsAbsoluteUri)
        {
            return !location.OriginalString.StartsWith("//", StringComparison.Ordinal) &&
                   !location.OriginalString.StartsWith("\\\\", StringComparison.Ordinal);
        }
        return location.Scheme == baseAddress.Scheme &&
               location.Host == baseAddress.Host &&
               location.Port == baseAddress.Port;
    }

    internal static bool IsAllowedOwnerBootstrapState(
        string installedState,
        string? currentState,
        bool allowCompletedPasswordReplacement)
        => currentState == installedState ||
           (allowCompletedPasswordReplacement &&
            installedState == "owner-password-change-required" && currentState == "owner-ready");

    private static string? Lower(JsonElement value, string property)
    {
        var text = value.GetProperty(property).GetString();
        return text is null ? null : Convert.ToHexStringLower(Convert.FromHexString(text));
    }
}
