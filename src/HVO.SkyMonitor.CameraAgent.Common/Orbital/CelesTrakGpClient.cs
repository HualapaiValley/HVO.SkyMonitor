using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;

namespace HVO.SkyMonitor.CameraAgent.Common.Orbital;

/// <summary>
/// Request bounds for <see cref="CelesTrakGpClient"/>. Each bound must be positive and no larger than the
/// <see cref="CelesTrakGpSource"/> maximum; the user agent must be one well-formed printable-ASCII header value.
/// </summary>
public sealed record CelesTrakGpClientSettings(TimeSpan RequestTimeout, int MaximumWireBytes, int MaximumRawBytes, string UserAgent);

/// <summary>
/// Issues exactly one GET of <see cref="CelesTrakGpSource.RequestUri"/> per call. It never retries, never follows a
/// redirect, never sends a conditional or cookie header and never reads a non-200 body. The timeout is an internal
/// <see cref="TimeProvider"/> deadline that covers headers, body and decoding, and is reported distinctly from caller
/// cancellation.
/// </summary>
public sealed class CelesTrakGpClient : IOrbitalElementsProviderClient
{
    internal const int MaximumUserAgentLength = 256;
    private const int InitialBufferBytes = 64 * 1024;
    private const int GzipMinimumLength = 18;
    private const string ReasonRetrieved = "orbital.retrieved";

    private readonly HttpClient httpClient;
    private readonly TimeProvider timeProvider;
    private readonly CelesTrakGpClientSettings settings;

    public CelesTrakGpClient(HttpClient httpClient, TimeProvider timeProvider, CelesTrakGpClientSettings settings)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.RequestTimeout <= TimeSpan.Zero || settings.RequestTimeout > CelesTrakGpSource.MaximumRequestTimeout)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "RequestTimeout must be positive and at most 30 seconds.");
        }
        if (settings.MaximumWireBytes is <= 0 or > CelesTrakGpSource.MaximumWireBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "MaximumWireBytes must be positive and at most 32 MiB.");
        }
        if (settings.MaximumRawBytes is <= 0 or > CelesTrakGpSource.MaximumRawBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "MaximumRawBytes must be positive and at most 32 MiB.");
        }
        if (!IsValidUserAgent(settings.UserAgent))
        {
            throw new ArgumentException("UserAgent must be one well-formed printable-ASCII product value.", nameof(settings));
        }
        // Default headers would be merged into the request, which is how a conditional, cookie or credential header
        // could be added by configuration. The request must carry exactly the headers this client sets.
        if (httpClient.DefaultRequestHeaders.NonValidated.Count != 0)
        {
            throw new ArgumentException("The orbital-elements HttpClient must not configure default request headers.",
                nameof(httpClient));
        }
        this.httpClient = httpClient;
        this.timeProvider = timeProvider;
        this.settings = settings;
    }

    public ValueTask<OrbitalFetchResult> FetchAsync(CancellationToken cancellationToken) =>
        FetchCsvAsync(CelesTrakGpSource.RequestUri, null, cancellationToken);

    internal async ValueTask<OrbitalFetchResult> FetchCsvAsync(Uri uri, string? sessionCookie, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var state = new AttemptState(timeProvider.GetUtcNow().ToUniversalTime());
        using var timeout = new CancellationTokenSource(settings.RequestTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            return await FetchCoreAsync(state, uri, sessionCookie, linked.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsTransportOutcome(exception))
        {
            // Caller cancellation always wins, even when it races a transport failure.
            cancellationToken.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested)
            {
                return state.Complete(this, OrbitalFetchDisposition.TimedOut, "orbital.request-timeout",
                    FormattableString.Invariant($"timeout-ms={(long)settings.RequestTimeout.TotalMilliseconds}"));
            }
            if (exception is OperationCanceledException { InnerException: TimeoutException })
            {
                return state.Complete(this, OrbitalFetchDisposition.TimedOut, "orbital.http-client-timeout",
                    DescribeException(exception));
            }
            var reason = exception is OperationCanceledException ? "orbital.transport-cancelled" : ClassifyTransport(exception);
            return state.Complete(this, OrbitalFetchDisposition.TransportFailure, reason, DescribeException(exception));
        }
    }

    private async Task<OrbitalFetchResult> FetchCoreAsync(AttemptState state, Uri uri, string? sessionCookie, CancellationToken token)
    {
        using var request = CreateRequest(uri, sessionCookie);
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        var status = (int)response.StatusCode;
        state.HttpStatusCode = status;
        if (sessionCookie is null)
        {
            state.EntityTag = CelesTrakGpSource.SanitizeValidator(
                CelesTrakGpSource.SingleHeaderValue(response.Headers, "ETag"), CelesTrakGpSource.MaximumEntityTagLength);
            state.LastModified = CelesTrakGpSource.SanitizeValidator(
                CelesTrakGpSource.SingleHeaderValue(response.Content.Headers, "Last-Modified"),
                CelesTrakGpSource.MaximumLastModifiedLength);
        }

        // RFC 9110 defines status codes only in 100..599; anything else is not a status the halt record can name, but
        // the request did reach something answering for the provider. Fail safe: it halts provider-wide with no
        // recorded status (orbital.invalid-http-status) until an operator resumes, and the body is not read.
        if (status is < 100 or > 599)
        {
            return state.Complete(this, OrbitalFetchDisposition.HttpStatusHalt, "orbital.invalid-http-status",
                FormattableString.Invariant($"status={status}"));
        }

        // Every other non-200, including 1xx leftovers, other 2xx, 304 and every 3xx, is a provider-wide halt. The
        // body is not read: the response is disposed without touching its content stream.
        if (status != (int)HttpStatusCode.OK)
        {
            return state.Complete(this, OrbitalFetchDisposition.HttpStatusHalt, "orbital.non-200-response",
                FormattableString.Invariant($"status={status}"));
        }
        if (!IsAcceptedMediaType(response.Content.Headers))
        {
            return state.Complete(this, OrbitalFetchDisposition.ResponseRejected, "orbital.media-type",
                "content-type-not-csv-or-plain-text");
        }
        if (!TryReadContentEncoding(response.Content.Headers, out var encoding))
        {
            return state.Complete(this, OrbitalFetchDisposition.ResponseRejected, "orbital.content-encoding",
                "content-encoding-not-identity-or-gzip");
        }
        state.ContentEncoding = encoding;

        var declaredLength = response.Content.Headers.ContentLength;
        if (declaredLength is < 0 || declaredLength > settings.MaximumWireBytes)
        {
            return state.Complete(this, OrbitalFetchDisposition.ResponseRejected, "orbital.wire-bound",
                FormattableString.Invariant($"declared-bytes={declaredLength} limit={settings.MaximumWireBytes}"));
        }

        var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        BoundedBuffer wire;
        await using (stream.ConfigureAwait(false))
        {
            wire = await ReadBoundedAsync(stream, settings.MaximumWireBytes, (int)(declaredLength ?? InitialBufferBytes), token)
                .ConfigureAwait(false);
        }
        state.WireLengthBytes = wire.Length;
        if (wire.Exceeded)
        {
            return state.Complete(this, OrbitalFetchDisposition.ResponseRejected, "orbital.wire-bound",
                FormattableString.Invariant($"read-bytes>{settings.MaximumWireBytes}"));
        }
        if (declaredLength is long declared && declared != wire.Length)
        {
            return state.Complete(this, OrbitalFetchDisposition.ResponseRejected, "orbital.length-mismatch",
                FormattableString.Invariant($"declared-bytes={declared} read-bytes={wire.Length}"));
        }

        byte[] raw;
        // A zero-byte body is empty whatever its label; only a non-empty body is held to the gzip framing rules.
        if (encoding == "gzip" && wire.Length > 0)
        {
            var decoded = DecodeGzip(wire.Bytes, settings.MaximumRawBytes, token);
            if (decoded.ReasonCode is not null)
            {
                return state.Complete(this, OrbitalFetchDisposition.ResponseRejected, decoded.ReasonCode, decoded.Detail);
            }
            raw = decoded.Bytes!;
        }
        else
        {
            if (wire.Length > settings.MaximumRawBytes)
            {
                return state.Complete(this, OrbitalFetchDisposition.ResponseRejected, "orbital.raw-bound",
                    FormattableString.Invariant($"raw-bytes>{settings.MaximumRawBytes}"));
            }
            raw = wire.Bytes;
        }
        if (raw.Length == 0)
        {
            return state.Complete(this, OrbitalFetchDisposition.ResponseRejected, "orbital.empty-body", "raw-bytes=0");
        }

        state.RawBytes = raw;
        state.RawSha256 = Convert.ToHexString(SHA256.HashData(raw));
        return state.Complete(this, OrbitalFetchDisposition.Retrieved, ReasonRetrieved,
            FormattableString.Invariant($"status=200 raw-bytes={raw.Length} wire-bytes={wire.Length}"));
    }

    private HttpRequestMessage CreateRequest(Uri uri, string? sessionCookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        // The constructor proved the value parses, so the exact configured text goes on the wire unaltered.
        request.Headers.TryAddWithoutValidation("User-Agent", settings.UserAgent);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/csv"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/csv"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/plain", 0.9));
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
        if (sessionCookie is not null)
        {
            request.Headers.Add("Cookie", sessionCookie);
        }
        return request;
    }

    internal static bool IsValidUserAgent(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumUserAgentLength ||
            value.Any(static c => c is < ' ' or > '~'))
        {
            return false;
        }
        using var probe = new HttpRequestMessage();
        return probe.Headers.UserAgent.TryParseAdd(value);
    }

    /// <summary>
    /// Accepts <c>text/csv</c>, <c>application/csv</c> or <c>text/plain</c>, optionally with exactly one UTF-8
    /// charset parameter. The CSV parser verifies the body.
    /// </summary>
    internal static bool IsAcceptedMediaType(HttpContentHeaders headers)
    {
        var value = CelesTrakGpSource.SingleHeaderValue(headers, "Content-Type");
        if (value is null || !MediaTypeHeaderValue.TryParse(value, out var parsed) ||
            !(string.Equals(parsed.MediaType, "text/csv", StringComparison.OrdinalIgnoreCase) ||
              string.Equals(parsed.MediaType, "application/csv", StringComparison.OrdinalIgnoreCase) ||
              string.Equals(parsed.MediaType, "text/plain", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        if (parsed.Parameters.Count == 0)
        {
            return true;
        }
        if (parsed.Parameters.Count != 1)
        {
            return false;
        }
        var parameter = parsed.Parameters.First();
        var charset = parameter.Value is { Length: >= 2 } quoted && quoted[0] == '"' && quoted[^1] == '"'
            ? quoted[1..^1]
            : parameter.Value;
        return string.Equals(parameter.Name, "charset", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(charset, "utf-8", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Absent, or exactly one coding of <c>identity</c> or <c>gzip</c>. Returns the lowercase token.</summary>
    internal static bool TryReadContentEncoding(HttpContentHeaders headers, out string? encoding)
    {
        encoding = null;
        if (!headers.NonValidated.TryGetValues("Content-Encoding", out var values))
        {
            return true;
        }
        string? token = null;
        var count = 0;
        foreach (var value in values)
        {
            foreach (var element in value.Split(','))
            {
                count++;
                token = element.Trim(' ', '\t');
            }
        }
        if (count != 1 || token is null)
        {
            return false;
        }
        if (string.Equals(token, "gzip", StringComparison.OrdinalIgnoreCase))
        {
            encoding = "gzip";
            return true;
        }
        if (string.Equals(token, "identity", StringComparison.OrdinalIgnoreCase))
        {
            encoding = "identity";
            return true;
        }
        return false;
    }

    private static async Task<BoundedBuffer> ReadBoundedAsync(Stream stream, int maximum, int capacityHint,
        CancellationToken token)
    {
        var buffer = new byte[Math.Clamp(capacityHint, 0, maximum)];
        var length = 0;
        var probe = new byte[1];
        while (true)
        {
            if (length == buffer.Length)
            {
                // Full: one more byte decides between an exact fit and an over-bound body.
                var extra = await stream.ReadAsync(probe, token).ConfigureAwait(false);
                if (extra == 0)
                {
                    break;
                }
                if (length == maximum)
                {
                    return new BoundedBuffer(buffer, length + 1, Exceeded: true);
                }
                Array.Resize(ref buffer, Grow(buffer.Length, maximum));
                buffer[length++] = probe[0];
                continue;
            }
            var read = await stream.ReadAsync(buffer.AsMemory(length), token).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            length += read;
        }
        if (length != buffer.Length)
        {
            Array.Resize(ref buffer, length);
        }
        return new BoundedBuffer(buffer, length, Exceeded: false);
    }

    /// <summary>
    /// Decodes exactly one gzip member under <paramref name="maximum"/>. The header is parsed here, raw deflate receives
    /// only the bytes between the header and the final eight, and the deflate stream must end exactly where those eight
    /// trailer bytes begin; the trailer's CRC-32 and ISIZE are then verified against the bytes actually decoded. A
    /// truncated member, a concatenated member and trailing bytes are rejected even when the final four bytes equal the
    /// decoded length. The raw bound is enforced while decoding, before any framing verdict.
    /// </summary>
    internal static DecodeOutcome DecodeGzip(byte[] wire, int maximum, CancellationToken token)
    {
        if (wire.Length < GzipMinimumLength || !CelesTrakGpGzipMember.TryReadHeader(
                wire.AsSpan(0, wire.Length - CelesTrakGpGzipMember.TrailerLength), out var headerLength))
        {
            return DecodeOutcome.Reject("orbital.gzip-invalid", "gzip-header");
        }
        var trailerStart = wire.Length - CelesTrakGpGzipMember.TrailerLength;
        var declaredSize = BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(trailerStart + 4));
        using var input = new CelesTrakGpGzipMember.DeflateInput(wire, headerLength, trailerStart - headerLength);
        try
        {
            using var inflater = new DeflateStream(input, CompressionMode.Decompress, leaveOpen: true);
            var buffer = new byte[Math.Clamp(declaredSize, 1u, (uint)maximum)];
            var length = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (length == buffer.Length)
                {
                    var extra = inflater.ReadByte();
                    if (extra < 0)
                    {
                        break;
                    }
                    if (length == maximum)
                    {
                        return DecodeOutcome.Reject("orbital.raw-bound",
                            FormattableString.Invariant($"decoded-bytes>{maximum}"));
                    }
                    Array.Resize(ref buffer, Grow(buffer.Length, maximum));
                    buffer[length++] = (byte)extra;
                    continue;
                }
                var read = inflater.Read(buffer, length, buffer.Length - length);
                if (read == 0)
                {
                    break;
                }
                length += read;
            }
            if (input.Starved)
            {
                return DecodeOutcome.Reject("orbital.gzip-invalid", "gzip-truncated");
            }
            if (!input.FinalByteDelivered)
            {
                return DecodeOutcome.Reject("orbital.gzip-invalid", "gzip-trailing-bytes");
            }
            if (BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(trailerStart)) !=
                CelesTrakGpGzipMember.ComputeCrc32(buffer.AsSpan(0, length)))
            {
                return DecodeOutcome.Reject("orbital.gzip-invalid", "gzip-crc-mismatch");
            }
            if ((uint)length != declaredSize)
            {
                return DecodeOutcome.Reject("orbital.gzip-invalid",
                    FormattableString.Invariant($"gzip-size-mismatch decoded-bytes={length}"));
            }
            if (length != buffer.Length)
            {
                Array.Resize(ref buffer, length);
            }
            return new DecodeOutcome(buffer, null, string.Empty);
        }
        catch (InvalidDataException)
        {
            // A strict inflater reports exhausted input as invalid data; the input knows whether that is what happened.
            return DecodeOutcome.Reject("orbital.gzip-invalid", input.Starved ? "gzip-truncated" : "gzip-stream");
        }
    }

    private static int Grow(int current, int maximum) => (int)Math.Min((long)maximum, Math.Max(current * 2L, InitialBufferBytes));

    internal static bool IsTransportOutcome(Exception exception) => exception is HttpRequestException or IOException or
        AuthenticationException or SocketException or OperationCanceledException;

    internal static string ClassifyTransport(Exception exception)
    {
        var error = exception switch
        {
            HttpRequestException request => request.HttpRequestError,
            HttpIOException io => io.HttpRequestError,
            _ => HttpRequestError.Unknown
        };
        switch (error)
        {
            case HttpRequestError.SecureConnectionError:
                return "orbital.transport-tls";
            case HttpRequestError.UserAuthenticationError or HttpRequestError.ProxyTunnelError:
                return "orbital.transport-authentication";
            case HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError:
                return "orbital.transport-connection";
            case HttpRequestError.HttpProtocolError or HttpRequestError.InvalidResponse or HttpRequestError.ResponseEnded or
                HttpRequestError.VersionNegotiationError:
                return "orbital.transport-protocol";
            case HttpRequestError.ConfigurationLimitExceeded:
                return "orbital.transport-limit";
        }
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is AuthenticationException)
            {
                return "orbital.transport-tls";
            }
            if (current is SocketException)
            {
                return "orbital.transport-connection";
            }
        }
        return exception is IOException ? "orbital.transport-io" : "orbital.transport-failure";
    }

    /// <summary>Type names and enum values only. Exception messages can echo request or response headers.</summary>
    internal static string DescribeException(Exception exception)
    {
        var builder = new StringBuilder();
        var depth = 0;
        for (var current = exception; current is not null && depth < 4; current = current.InnerException, depth++)
        {
            if (depth > 0)
            {
                builder.Append(" <- ");
            }
            builder.Append(current.GetType().Name);
            switch (current)
            {
                case HttpRequestException { HttpRequestError: not HttpRequestError.Unknown } request:
                    builder.Append(':').Append(request.HttpRequestError.ToString());
                    break;
                case HttpIOException { HttpRequestError: not HttpRequestError.Unknown } io:
                    builder.Append(':').Append(io.HttpRequestError.ToString());
                    break;
                case SocketException socket:
                    builder.Append(':').Append(socket.SocketErrorCode.ToString());
                    break;
            }
        }
        return builder.ToString();
    }

    internal readonly record struct DecodeOutcome(byte[]? Bytes, string? ReasonCode, string Detail)
    {
        public static DecodeOutcome Reject(string reasonCode, string detail) => new(null, reasonCode, detail);
    }

    private readonly record struct BoundedBuffer(byte[] Bytes, int Length, bool Exceeded);

    private sealed class AttemptState(DateTimeOffset startedUtc)
    {
        public int? HttpStatusCode { get; set; }
        public long WireLengthBytes { get; set; }
        public string? ContentEncoding { get; set; }
        public string? EntityTag { get; set; }
        public string? LastModified { get; set; }
        public byte[]? RawBytes { get; set; }
        public string? RawSha256 { get; set; }

        public OrbitalFetchResult Complete(CelesTrakGpClient client, OrbitalFetchDisposition disposition, string reasonCode,
            string detail)
        {
            var retrieved = disposition == OrbitalFetchDisposition.Retrieved;
            return new OrbitalFetchResult(disposition, HttpStatusCode, startedUtc,
                client.timeProvider.GetUtcNow().ToUniversalTime(), retrieved ? RawBytes : null, retrieved ? RawSha256 : null,
                WireLengthBytes, ContentEncoding, EntityTag, LastModified, reasonCode, detail);
        }
    }
}
