using System.Net;
using System.Text;
using System.Text.Json;

namespace HVO.SkyMonitor.CameraAgent.Common.Orbital;

/// <summary>One authenticated GP poll. The login body and the one-use session stay in process memory.</summary>
internal sealed class SpaceTrackGpClient(
    HttpClient httpClient,
    TimeProvider timeProvider,
    CelesTrakGpClientSettings settings,
    Func<string, string?> readEnvironment) : IOrbitalElementsProviderClient
{
    private const int MaximumLoginResponseBytes = 4096;
    private readonly CelesTrakGpClient _csv = new(httpClient, timeProvider, settings);

    internal bool HasCredentials => IsCredential(readEnvironment(SpaceTrackGpSource.IdentityVariable)) &&
        IsCredential(readEnvironment(SpaceTrackGpSource.PasswordVariable));

    public async ValueTask<OrbitalFetchResult> FetchAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var started = timeProvider.GetUtcNow();
        var identity = readEnvironment(SpaceTrackGpSource.IdentityVariable);
        var password = readEnvironment(SpaceTrackGpSource.PasswordVariable);
        if (!IsCredential(identity) || !IsCredential(password))
        {
            return Result(OrbitalFetchDisposition.AuthenticationHalt, null, "orbital.space-track-credentials-missing", started);
        }

        using var timeout = new CancellationTokenSource(settings.RequestTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var login = new HttpRequestMessage(HttpMethod.Post, SpaceTrackGpSource.LoginUri)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["identity"] = identity!,
                    ["password"] = password!
                })
            };
            login.Headers.UserAgent.ParseAdd(settings.UserAgent);

            var cookies = new CookieContainer();
            var uri = SpaceTrackGpSource.RequestUri;
            string cookieHeader;
            using (var response = await httpClient.SendAsync(login, HttpCompletionOption.ResponseHeadersRead, linked.Token)
                       .ConfigureAwait(false))
            {
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    return Result(OrbitalFetchDisposition.HttpStatusHalt, (int)response.StatusCode, "orbital.space-track-login-refused", started);
                }
                if (response.Headers.NonValidated.TryGetValues("Set-Cookie", out var headers))
                {
                    foreach (var header in headers)
                    {
                        cookies.SetCookies(SpaceTrackGpSource.LoginUri, header);
                    }
                }
                cookieHeader = cookies.GetCookieHeader(uri);
                if (cookieHeader.Length is 0 or > 4096)
                {
                    return Result(OrbitalFetchDisposition.AuthenticationHalt, null, "orbital.space-track-session-missing", started);
                }
                if (!await AcceptsLoginAsync(response.Content, linked.Token).ConfigureAwait(false))
                {
                    return Result(OrbitalFetchDisposition.AuthenticationHalt, null, "orbital.space-track-login-rejected", started);
                }
            }

            var result = await _csv.FetchCsvAsync(uri, cookieHeader, linked.Token).ConfigureAwait(false);
            if (result is { Disposition: OrbitalFetchDisposition.ResponseRejected, ReasonCode: "orbital.media-type" })
            {
                return Result(OrbitalFetchDisposition.AuthenticationHalt, null, "orbital.space-track-unexpected-session-response", started);
            }
            if (result.RawBytes is { } raw &&
                (ContainsCredential(raw, identity!) || ContainsCredential(raw, password!) ||
                    ContainsCookie(raw, cookies.GetCookies(uri))))
            {
                return Result(OrbitalFetchDisposition.AuthenticationHalt, null, "orbital.space-track-sensitive-response", started);
            }
            return result with { StartedUtc = started };
        }
        catch (CookieException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Result(OrbitalFetchDisposition.AuthenticationHalt, null, "orbital.space-track-session-invalid", started);
        }
        catch (Exception exception) when (CelesTrakGpClient.IsTransportOutcome(exception))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return timeout.IsCancellationRequested
                ? Result(OrbitalFetchDisposition.TimedOut, null, "orbital.request-timeout", started)
                : Result(OrbitalFetchDisposition.TransportFailure, null, CelesTrakGpClient.ClassifyTransport(exception), started);
        }
    }

    private OrbitalFetchResult Result(OrbitalFetchDisposition disposition, int? status, string code, DateTimeOffset started)
        => new(disposition, status, started, timeProvider.GetUtcNow(), null, null, 0, null, null, null, code, code);

    private static bool IsCredential(string? value) => value is { Length: > 0 and <= 512 } &&
        !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    private static async ValueTask<bool> AcceptsLoginAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > MaximumLoginResponseBytes)
        {
            return false;
        }
        var buffer = new byte[MaximumLoginResponseBytes + 1];
        var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        int length;
        await using (stream.ConfigureAwait(false))
        {
            length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken)
                .ConfigureAwait(false);
        }
        if (length is 0 or > MaximumLoginResponseBytes)
        {
            return false;
        }
        try
        {
            using var result = JsonDocument.Parse(buffer.AsMemory(0, length));
            return result.RootElement.ValueKind != JsonValueKind.Object ||
                !result.RootElement.TryGetProperty("Login", out var decision) ||
                (decision.ValueKind == JsonValueKind.String && !decision.ValueEquals("Failed"));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool Contains(ReadOnlySpan<byte> raw, string value) =>
        raw.IndexOf(Encoding.UTF8.GetBytes(value)) >= 0;

    private static bool ContainsCredential(ReadOnlySpan<byte> raw, string value) =>
        Contains(raw, value) || Contains(raw, WebUtility.UrlEncode(value)) ||
        Contains(raw, value.Replace("\"", "\"\"", StringComparison.Ordinal));

    private static bool ContainsCookie(ReadOnlySpan<byte> raw, CookieCollection cookies)
    {
        foreach (Cookie cookie in cookies)
        {
            if (cookie.Value.Length >= 8 && Contains(raw, cookie.Value))
            {
                return true;
            }
        }
        return false;
    }
}
