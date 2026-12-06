using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using HVO.SkyMonitor.Astronomy.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Common.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Common.SmallBodies;

/// <summary>Bounded JPL acquisition. Every candidate grid includes independently sampled provider midpoints.</summary>
public sealed class SmallBodyAcquisitionClient(HttpClient http, IOptions<SmallBodyOptions> options, TimeProvider clock)
    : ISmallBodyAcquisitionClient, IDisposable
{
    private static readonly string ProductAgent = OrbitalElementsServiceCollectionExtensions.UserAgent +
        " (+https://github.com/HualapaiValley/HVO.SkyMonitor)";
    private static readonly Uri LookupEndpoint = new("https://ssd.jpl.nasa.gov/api/horizons_lookup.api");
    private static readonly Uri HorizonsEndpoint = new("https://ssd.jpl.nasa.gov/api/horizons.api");
    private static readonly Uri SbdbEndpoint = new("https://ssd-api.jpl.nasa.gov/sbdb.api");
    private static readonly TimeSpan Pacing = TimeSpan.FromSeconds(1);
    private static readonly (int Step, int Hours)[] Grids = [(3600, 336), (900, 72), (300, 24), (120, 24), (60, 12)];

    private readonly SemaphoreSlim _requests = new(1, 1);
    private long? _lastRequestCompleted;

    public async ValueTask<SmallBodyAcquisitionResult> AcquireAsync(SmallBodyWatchTarget target, SmallBodyObserverBinding observer,
        DateTimeOffset startUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(observer);
        var settings = options.Value;
        if (!settings.Enabled || !settings.NetworkEnabled || !settings.Watchlist.Contains(target))
            return new(null, [], SmallBodyAcquisitionFailure.Disabled);

        var sources = ImmutableArray.CreateBuilder<SmallBodyRawResponse>(3);
        var lookup = await GetAsync(LookupEndpoint, target.SpkId, "Horizons Lookup",
            [("sstr", target.Designation ?? target.SpkId)], settings.RequestTimeout, cancellationToken).ConfigureAwait(false);
        AddSource(lookup);
        if (lookup.Failure is not null)
            return Failure(lookup);

        var resolution = SmallBodyProviderParser.ResolveLookup(lookup.Decoded);
        if (resolution.Failure is { } lookupFailure)
            return new(null, sources.ToImmutable(), Translate(lookupFailure));
        if (resolution.CandidateSpkIds[0] != target.SpkId)
            return new(null, sources.ToImmutable(), SmallBodyAcquisitionFailure.SolutionMetadataMismatch);

        var sbdb = await GetAsync(SbdbEndpoint, target.SpkId, "SBDB orbit and physical metadata",
            [("spk", target.SpkId), ("alt-des", "1"), ("phys-par", "1"), ("full-prec", "1")], settings.RequestTimeout,
            cancellationToken).ConfigureAwait(false);
        AddSource(sbdb);
        if (sbdb.Failure is not null)
            return Failure(sbdb);

        var command = TargetCommand(sbdb.Decoded, lookup.Decoded, target.SpkId);
        if (command.Failure is not null)
            return new(null, sources.ToImmutable(), command.Failure);

        var start = new DateTimeOffset(startUtc.UtcTicks - startUtc.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
        foreach (var (step, hours) in Grids)
        {
            var request = new SmallBodyProviderRequest(target.SpkId, observer, clock.GetUtcNow(),
                start.AddSeconds(-step), step, hours * 3600 / step + 3);
            var horizons = await GetAsync(HorizonsEndpoint, target.SpkId,
                FormattableString.Invariant($"Horizons airless observer, {start:yyyy-MM-dd'T'HH:mm:ss'Z'}, {step}s with half-step samples"),
                ObserverQuery(command.Value!, request), settings.RequestTimeout, cancellationToken).ConfigureAwait(false);
            if (sources.Count == 3)
                sources.RemoveAt(2);
            AddSource(horizons);
            if (horizons.Failure is not null)
                return Failure(horizons);

            var result = SmallBodyProviderParser.Normalize(request with { RetrievedUtc = clock.GetUtcNow() }, horizons.Decoded, sbdb.Decoded, lookup.Decoded);
            if (result.Series is { } series)
                return new(series, sources.ToImmutable());
            if (result.Failure is not (SmallBodyProviderFailure.InterpolationBoundExceeded or SmallBodyProviderFailure.MotionStepExceeded))
                return new(null, sources.ToImmutable(), Translate(result.Failure!.Value));
        }
        return new(null, sources.ToImmutable(), SmallBodyAcquisitionFailure.InterpolationBoundExceeded);

        void AddSource(Response response)
        {
            if (response.Raw is { } source)
                sources.Add(source);
        }

        SmallBodyAcquisitionResult Failure(Response response) =>
            new(null, sources.ToImmutable(), response.Failure, response.Status, response.RetryAfterUtc);
    }

    private async ValueTask<Response> GetAsync(Uri endpoint, string spkId, string summary,
        (string Key, string Value)[] query, TimeSpan timeout, CancellationToken cancellationToken)
    {
        await _requests.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_lastRequestCompleted is { } completed)
            {
                var remaining = Pacing - clock.GetElapsedTime(completed);
                if (remaining > TimeSpan.Zero)
                    await Task.Delay(remaining, clock, cancellationToken).ConfigureAwait(false);
            }

            var uri = new UriBuilder(endpoint)
            {
                Query = string.Join('&', query.Select(static pair =>
                    Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)))
            }.Uri;
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd(ProductAgent);
            request.Headers.AcceptEncoding.ParseAdd("gzip, identity");
            using var timeoutSource = new CancellationTokenSource(timeout, clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
            try
            {
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
                var status = (int)response.StatusCode;
                // Uri equality ignores user info and fragments. Require the exact effective request URI.
                if (status is >= 300 and < 400 || response.RequestMessage?.RequestUri is not { IsAbsoluteUri: true } effectiveUri ||
                    !string.Equals(effectiveUri.AbsoluteUri, uri.AbsoluteUri, StringComparison.Ordinal))
                    return new(Failure: SmallBodyAcquisitionFailure.UntrustedResponse, Status: status);
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    var now = clock.GetUtcNow();
                    var retryAfter = response.Headers.RetryAfter;
                    var delay = retryAfter?.Date is { } date ? date - now : retryAfter?.Delta ?? TimeSpan.Zero;
                    return new(Failure: SmallBodyAcquisitionFailure.HttpFailure, Status: status,
                        RetryAfterUtc: SmallBodyOptions.ClampRetryAfter(now, delay));
                }
                if (response.Content.Headers.ContentLength > SmallBodySnapshotJson.MaximumWireBytes)
                    return new(Failure: SmallBodyAcquisitionFailure.PayloadTooLarge, Status: status);

                using var input = await response.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
                var wire = await ReadBoundedAsync(input, SmallBodySnapshotJson.MaximumWireBytes, linked.Token).ConfigureAwait(false);
                if (wire is null)
                    return new(Failure: SmallBodyAcquisitionFailure.PayloadTooLarge, Status: status);
                if (wire.Length == 0 || (response.Content.Headers.ContentLength is { } declared && declared != wire.Length))
                    return new(Failure: SmallBodyAcquisitionFailure.MalformedResponse, Status: status);

                var raw = new SmallBodyRawResponse(new(spkId, summary, Convert.ToHexString(SHA256.HashData(wire)), wire.Length, status), wire);
                var encodings = response.Content.Headers.ContentEncoding.ToArray();
                byte[]? decoded;
                if (encodings.Length == 0 || encodings.Length == 1 && string.Equals(encodings[0], "identity", StringComparison.OrdinalIgnoreCase))
                {
                    decoded = wire;
                }
                else if (encodings.Length == 1 && string.Equals(encodings[0], "gzip", StringComparison.OrdinalIgnoreCase))
                {
                    using var gzip = new GZipStream(new MemoryStream(wire, writable: false), CompressionMode.Decompress);
                    try
                    {
                        decoded = await ReadBoundedAsync(gzip, SmallBodySnapshotJson.MaximumDecodedWireBytes, linked.Token).ConfigureAwait(false);
                    }
                    catch (InvalidDataException)
                    {
                        return new(Raw: raw, Failure: SmallBodyAcquisitionFailure.MalformedResponse, Status: status);
                    }
                }
                else
                {
                    return new(Raw: raw, Failure: SmallBodyAcquisitionFailure.MalformedResponse, Status: status);
                }

                return decoded is null
                    ? new(Raw: raw, Failure: SmallBodyAcquisitionFailure.PayloadTooLarge, Status: status)
                    : new(decoded, raw, CheckVersion(decoded), status);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new(Failure: SmallBodyAcquisitionFailure.Timeout);
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException)
            {
                return new(Failure: SmallBodyAcquisitionFailure.HttpFailure);
            }
            finally
            {
                _lastRequestCompleted = clock.GetTimestamp();
            }
        }
        finally
        {
            _requests.Release();
        }
    }

    private static SmallBodyAcquisitionFailure? CheckVersion(ReadOnlyMemory<byte> data)
    {
        try
        {
            using var json = JsonDocument.Parse(data, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var actual = json.RootElement.GetProperty("signature").GetProperty("version").GetString();
            if (!Version.TryParse(actual, out var parsed))
                return SmallBodyAcquisitionFailure.MalformedResponse;
            return parsed.Major == 1 ? null : SmallBodyAcquisitionFailure.UnsupportedApiVersion;
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return SmallBodyAcquisitionFailure.MalformedResponse;
        }
    }

    private static (string? Value, SmallBodyAcquisitionFailure? Failure) TargetCommand(ReadOnlyMemory<byte> sbdb, ReadOnlyMemory<byte> lookup, string spkId)
    {
        try
        {
            using var json = JsonDocument.Parse(sbdb);
            if (json.RootElement.TryGetProperty("list", out _))
                return (null, SmallBodyAcquisitionFailure.AmbiguousDesignation);
            var obj = json.RootElement.GetProperty("object");
            if (obj.GetProperty("spkid").GetString() != spkId)
                return (null, SmallBodyAcquisitionFailure.SolutionMetadataMismatch);
            var kind = obj.GetProperty("kind").GetString();
            var designation = obj.GetProperty("des").GetString();
            if (designation is not { Length: > 0 and <= 64 })
                return (null, SmallBodyAcquisitionFailure.MalformedResponse);
            if (kind is "an" or "au")
                return designation.All(static c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '/' or '-')
                    ? (designation + ";", null) : (null, SmallBodyAcquisitionFailure.MalformedResponse);
            if (kind is not ("cn" or "cu"))
                return (null, SmallBodyAcquisitionFailure.MalformedResponse);

            using var lookupDocument = JsonDocument.Parse(lookup);
            var fragment = Fragment(obj) ?? Fragment(lookupDocument.RootElement.GetProperty("result")[0]);
            var suffix = designation.AsSpan()[(designation.LastIndexOf('-') + 1)..];
            var hasFragment = !string.IsNullOrEmpty(fragment) || designation.Contains('-', StringComparison.Ordinal) &&
                suffix.Length is > 0 and <= 2 && suffix.IndexOfAnyExceptInRange('A', 'Z') < 0;
            return ($"DES={spkId};CAP{(hasFragment ? "" : ";NOFRAG")}", null);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return (null, SmallBodyAcquisitionFailure.MalformedResponse);
        }

        static string? Fragment(JsonElement row) => row.TryGetProperty("fragment", out var fragment) ? fragment.GetString() : null;
    }

    private static (string Key, string Value)[] ObserverQuery(string command, SmallBodyProviderRequest request)
    {
        var site = request.Observer;
        var end = request.PaddedStartUtc.AddSeconds((request.KnotCount - 1) * request.StepSeconds);
        return
        [
            ("format", "json"), ("COMMAND", $"'{command}'"), ("OBJ_DATA", "'YES'"), ("MAKE_EPHEM", "'YES'"),
            ("EPHEM_TYPE", "'OBSERVER'"), ("CENTER", "'coord@399'"), ("COORD_TYPE", "'GEODETIC'"),
            ("SITE_COORD", FormattableString.Invariant($"'{site.LongitudeDegrees:R},{site.LatitudeDegrees:R},{site.ElevationMeters / 1000:R}'")),
            ("START_TIME", Stamp(request.PaddedStartUtc)), ("STOP_TIME", Stamp(end)),
            ("STEP_SIZE", FormattableString.Invariant($"'{request.HalfStepIntervals}'")), ("APPARENT", "'AIRLESS'"),
            ("QUANTITIES", "'1,2,9,20,23,24,36'"), ("TIME_TYPE", "'UT'"), ("CAL_TYPE", "'GREGORIAN'"),
            ("TIME_DIGITS", "'SECONDS'"), ("CSV_FORMAT", "'YES'"), ("ANG_FORMAT", "'DEG'"), ("EXTRA_PREC", "'YES'"),
            ("SKIP_DAYLT", "'NO'"), ("ELEV_CUT", "'-90'")
        ];

        static string Stamp(DateTimeOffset utc) => "'" + utc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "'";
    }

    private static async ValueTask<byte[]?> ReadBoundedAsync(Stream stream, int maximum, CancellationToken cancellationToken)
    {
        using var bytes = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int count;
        while ((count = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (bytes.Length + count > maximum)
                return null;
            await bytes.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
        }
        return bytes.ToArray();
    }

    private static SmallBodyAcquisitionFailure Translate(SmallBodyProviderFailure failure) => failure switch
    {
        SmallBodyProviderFailure.UnsupportedApiVersion => SmallBodyAcquisitionFailure.UnsupportedApiVersion,
        SmallBodyProviderFailure.NoMatchingDesignation => SmallBodyAcquisitionFailure.NoMatchingDesignation,
        SmallBodyProviderFailure.AmbiguousDesignation => SmallBodyAcquisitionFailure.AmbiguousDesignation,
        SmallBodyProviderFailure.ObserverMismatch => SmallBodyAcquisitionFailure.ObserverMismatch,
        SmallBodyProviderFailure.SolutionMetadataMismatch => SmallBodyAcquisitionFailure.SolutionMetadataMismatch,
        SmallBodyProviderFailure.CloseApproachUnsupported => SmallBodyAcquisitionFailure.CloseApproachUnsupported,
        _ => SmallBodyAcquisitionFailure.MalformedResponse
    };

    public void Dispose()
    {
        _requests.Dispose();
        http.Dispose();
    }

    private sealed record Response(ReadOnlyMemory<byte> Decoded = default, SmallBodyRawResponse? Raw = null,
        SmallBodyAcquisitionFailure? Failure = null, int? Status = null, DateTimeOffset? RetryAfterUtc = null);
}
