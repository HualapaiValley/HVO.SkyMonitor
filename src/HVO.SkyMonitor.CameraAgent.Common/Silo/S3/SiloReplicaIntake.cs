using System.Net.Http.Headers;
using Amazon;
using Amazon.Runtime;
using Amazon.Runtime.Signing;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo.S3;

/// <summary>Offline intake preserves stock Silo's exact source version and marks it as an inbound replica.</summary>
internal sealed class SiloReplicaIntake : IDisposable
{
    private readonly Uri _origin;
    private readonly HttpClient _client;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "HttpClient owns the signing and socket handlers.")]
    internal SiloReplicaIntake(Uri origin, string access, string secret)
    {
        _origin = origin;
        _client = new HttpClient(new SigV4SigningHandler(
            new BasicAWSCredentials(access, secret), RegionEndpoint.USEast1, "s3",
            new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }))
        {
            Timeout = TimeSpan.FromMinutes(2)
        };
    }

    internal async ValueTask<SiloExactLocator> RestoreAsync(ISiloObjectStore source, SiloExactLocator sourceLocator,
        ISiloObjectStore target, long length, string sha256, string bindingId, string scratchDirectory,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        var to = sourceLocator with { StoreId = target.Descriptor.StoreId, Bucket = target.Descriptor.Bucket };
        var existing = await SiloVerifier.ProbeAsync(target, to, length, sha256, clock, false, cancellationToken)
            .ConfigureAwait(false);
        if (existing.Status == SiloProbeStatus.Verified) return to;
        if (existing.Status != SiloProbeStatus.Absent || !Guid.TryParseExact(sourceLocator.VersionId, "D", out _) ||
            length is < 0 or > SiloS3ObjectStore.MaximumPutBytes)
            throw new SiloConflictException("silo.recovery-replica-conflict", "The expected exact version cannot be safely restored.");

        // Hash the independent copy before giving its bytes to the privileged, one-shot receiver.
        var file = Path.Combine(scratchDirectory, $"replica-{Guid.NewGuid():N}.tmp");
        var scratch = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
        await using var scratchLease = scratch.ConfigureAwait(false);
        File.Delete(file);
        var copy = await SiloVerifier.CopyVerifiedAsync(source, sourceLocator, length, sha256, clock, scratch, cancellationToken).ConfigureAwait(false);
        if (copy.Status != SiloProbeStatus.Verified)
            throw new SiloConflictException("silo.recovery-replica-unverified", "The independent exact copy failed SHA-256 verification.");
        scratch.Position = 0;

        var key = string.Join('/', to.Key.Split('/').Select(Uri.EscapeDataString));
        using var request = new HttpRequestMessage(HttpMethod.Put,
            new Uri(_origin, $"/{Uri.EscapeDataString(to.Bucket)}/{key}?versionId={to.VersionId}"));
        request.Content = new StreamContent(scratch);
        request.Content.Headers.ContentLength = length;
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", sha256);
        request.Headers.TryAddWithoutValidation("x-amz-checksum-sha256", Convert.ToBase64String(Convert.FromHexString(sha256)));
        request.Headers.TryAddWithoutValidation("x-minio-source-replication-request", "true");
        request.Headers.TryAddWithoutValidation("x-amz-replication-status", "REPLICA");
        request.Headers.TryAddWithoutValidation("x-amz-meta-" + SiloObjectHeaders.Binding, bindingId);
        request.Headers.TryAddWithoutValidation("x-amz-meta-" + SiloObjectHeaders.Sha256, sha256);
        using var result = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccessStatusCode || !result.Headers.TryGetValues("x-amz-version-id", out var versions) ||
            versions.SingleOrDefault() != to.VersionId ||
            (await SiloVerifier.ProbeAsync(target, to, length, sha256, clock, false, cancellationToken).ConfigureAwait(false)).Status != SiloProbeStatus.Verified)
            throw new SiloConflictException("silo.recovery-replica-unconfirmed", "Stock Silo did not confirm the exact restored version.");
        return to;
    }

    public void Dispose() => _client.Dispose();
}
