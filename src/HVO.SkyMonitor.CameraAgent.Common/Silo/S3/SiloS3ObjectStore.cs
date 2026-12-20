using HVO.SkyMonitor.CameraAgent.Common.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Mime;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo.S3;

/// <summary>
/// One instance's private, versioned Silo bucket. Writes use a single conditional PUT, including empty objects.
/// The single-PUT ceiling is 5 GiB. This adapter never initiates a multipart upload, so its retries and crashes
/// cannot leave any multipart upload to abort. The publication layer independently reads back and hashes the version.
/// </summary>
internal sealed class SiloS3ObjectStore(
    IAmazonS3 client, SiloStoreDescriptor descriptor, TimeSpan requestTimeout) : ISiloObjectStore, ISiloVersionRemoval, ISiloVersionMetadata
{
    public const long MaximumPutBytes = 5L * 1024 * 1024 * 1024;
    private const int PageSize = 32;

    public SiloStoreDescriptor Descriptor { get; } = descriptor;

    public static AmazonS3Client CreateClient(Uri endpoint, string accessKey, string secretKey, HttpClientFactory? transport = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https") ||
            endpoint.AbsolutePath != "/" || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
        {
            throw new ArgumentException("Silo requires an HTTP(S) service origin without embedded credentials.", nameof(endpoint));
        }

        return new AmazonS3Client(new BasicAWSCredentials(accessKey, secretKey), new AmazonS3Config
        {
            ServiceURL = endpoint.AbsoluteUri,
            ForcePathStyle = true,
            AuthenticationRegion = "us-east-1",
            MaxErrorRetry = 0,
            HttpClientFactory = transport,
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED
        });
    }

    public async ValueTask<bool> HasVersioningAsync(CancellationToken cancellationToken) =>
        await SendAsync("verify bucket versioning", async token =>
        {
            var response = await client.GetBucketVersioningAsync(new GetBucketVersioningRequest
            {
                BucketName = Descriptor.Bucket
            }, token).ConfigureAwait(false);
            return response.VersioningConfig?.Status == VersionStatus.Enabled;
        }, cancellationToken).ConfigureAwait(false);

    public async ValueTask<SiloPutResult> PutCreateOnlyAsync(SiloPutRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegative(request.Length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(request.Length, MaximumPutBytes);
        SiloHash.Require(request.Sha256, nameof(request));
        cancellationToken.ThrowIfCancellationRequested();
        var input = await request.OpenContent(cancellationToken).ConfigureAwait(false);
        await using var inputLease = input.ConfigureAwait(false);
        if (!input.CanSeek || input.Length - input.Position != request.Length)
        {
            throw new SiloChecksumRejectedException(request.Key);
        }

        var put = new PutObjectRequest
        {
            BucketName = Descriptor.Bucket,
            Key = request.Key,
            ContentType = GetContentType(request),
            IfNoneMatch = "*",
            ChecksumAlgorithm = ChecksumAlgorithm.SHA256,
            ChecksumSHA256 = Convert.ToBase64String(Convert.FromHexString(request.Sha256)),
            InputStream = input,
            AutoCloseStream = false,
            AutoResetStreamPosition = false,
            UseChunkEncoding = false
        };
        foreach (var (name, value) in request.Metadata)
        {
            put.Metadata.Add(name, value);
        }

        return await SendAsync("create object", async token =>
        {
            try
            {
                CameraAgentWorkloadTelemetry.RecordSiloRequest("PutObject");
                var response = await client.PutObjectAsync(put, token).ConfigureAwait(false);
                return new SiloPutResult(true, RequireVersion(response.VersionId, "create object", writeMayHaveLanded: true));
            }
            catch (AmazonS3Exception exception) when (exception.StatusCode == HttpStatusCode.PreconditionFailed)
            {
                return new SiloPutResult(false, null);
            }
            catch (AmazonS3Exception exception) when (
                exception.ErrorCode is "BadDigest" or "XAmzContentSHA256Mismatch" or "XAmzContentChecksumMismatch")
            {
                throw new SiloChecksumRejectedException(request.Key);
            }
        }, cancellationToken, writeMayHaveLanded: true).ConfigureAwait(false);
    }

    private static string GetContentType(SiloPutRequest request)
    {
        // Silo records have .json keys. Payload keys encode retention class and digest, regardless of media type.
        if (request.PayloadMediaType is null)
        {
            return request.Key.EndsWith(".json", StringComparison.Ordinal)
                ? MediaTypeNames.Application.Json : MediaTypeNames.Application.Octet;
        }

        var isJson = MediaTypeHeaderValue.TryParse(request.PayloadMediaType, out var header) && header.MediaType is { } mediaType &&
            (mediaType.Equals(MediaTypeNames.Application.Json, StringComparison.OrdinalIgnoreCase) ||
             mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase));
        return isJson ? MediaTypeNames.Application.Json : MediaTypeNames.Application.Octet;
    }

    public async ValueTask<SiloOpenResult> OpenVersionAsync(string key, string versionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(versionId);
        if (versionId == "null")
        {
            throw new ArgumentException("A versioned Silo locator is required.", nameof(versionId));
        }

        return await SendAsync("open exact version", async token =>
        {
            try
            {
                CameraAgentWorkloadTelemetry.RecordSiloRequest("GetObject");
                var response = await client.GetObjectAsync(new GetObjectRequest
                {
                    BucketName = Descriptor.Bucket,
                    Key = key,
                    VersionId = versionId
                }, token).ConfigureAwait(false);
                if (!string.Equals(response.VersionId, versionId, StringComparison.Ordinal) || response.ResponseStream is null)
                {
                    response.Dispose();
                    throw Unavailable("open exact version", writeMayHaveLanded: false);
                }
                return new SiloOpenResult(SiloOpenStatus.Found, new SiloS3ResponseStream(response, Descriptor, requestTimeout));
            }
            catch (AmazonS3Exception exception) when (exception.StatusCode == HttpStatusCode.NotFound &&
                exception.ErrorCode is "NoSuchKey" or "NoSuchVersion")
            {
                return new SiloOpenResult(exception.ErrorCode == "NoSuchVersion" ? SiloOpenStatus.NoSuchVersion : SiloOpenStatus.NoSuchKey, null);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<bool> DeleteVersionAsync(SiloExactLocator locator, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(locator);
        locator.Validate();
        if (locator.StoreId != Descriptor.StoreId || locator.Bucket != Descriptor.Bucket ||
            !(locator.Key.StartsWith("p/", StringComparison.Ordinal) || locator.Key.StartsWith("m/", StringComparison.Ordinal)))
            throw new ArgumentException("The version is outside this Silo's retention namespace.", nameof(locator));

        return await SendAsync("delete exact version", async token =>
        {
            try
            {
                await client.DeleteObjectAsync(new DeleteObjectRequest
                {
                    BucketName = locator.Bucket,
                    Key = locator.Key,
                    VersionId = locator.VersionId
                }, token).ConfigureAwait(false);
                return true;
            }
            catch (AmazonS3Exception exception) when (exception.StatusCode == HttpStatusCode.Forbidden &&
                exception.ErrorCode == "AccessDenied")
            {
                return false;
            }
        }, cancellationToken, writeMayHaveLanded: true).ConfigureAwait(false);
    }

    public async ValueTask<long?> ReadVersionLengthAsync(string key, string versionId, CancellationToken cancellationToken) =>
        await SendAsync<long?>("locate exact version", async token =>
        {
            try
            {
                CameraAgentWorkloadTelemetry.RecordSiloRequest("HeadObject");
                var metadata = await client.GetObjectMetadataAsync(new GetObjectMetadataRequest
                {
                    BucketName = Descriptor.Bucket,
                    Key = key,
                    VersionId = versionId
                }, token).ConfigureAwait(false);
                if (metadata.VersionId != versionId || metadata.ContentLength < 0)
                    throw Unavailable("locate exact version", writeMayHaveLanded: false);
                return metadata.ContentLength;
            }
            catch (AmazonS3Exception exception) when (exception.StatusCode == HttpStatusCode.NotFound &&
                exception.ErrorCode != "NoSuchBucket")
            {
                var bucket = await client.GetBucketVersioningAsync(new GetBucketVersioningRequest { BucketName = Descriptor.Bucket },
                    token).ConfigureAwait(false);
                if (bucket.VersioningConfig?.Status != VersionStatus.Enabled)
                    throw Unavailable("locate exact version", writeMayHaveLanded: false);
                return null;
            }
        }, cancellationToken).ConfigureAwait(false);

    public async ValueTask<string?> LocateCurrentVersionAsync(string key, CancellationToken cancellationToken) =>
        await SendAsync("locate current version", async token =>
        {
            try
            {
                CameraAgentWorkloadTelemetry.RecordSiloRequest("HeadObject");
                var response = await client.GetObjectMetadataAsync(new GetObjectMetadataRequest
                {
                    BucketName = Descriptor.Bucket,
                    Key = key
                }, token).ConfigureAwait(false);
                return RequireVersion(response.VersionId, "locate current version", writeMayHaveLanded: false);
            }
            catch (AmazonS3Exception exception) when (exception.StatusCode == HttpStatusCode.NotFound &&
                exception.ErrorCode != "NoSuchBucket")
            {
                // HEAD has no error body. A bare 404 cannot distinguish an absent key from an absent bucket.
                var bucket = await client.GetBucketVersioningAsync(new GetBucketVersioningRequest
                {
                    BucketName = Descriptor.Bucket
                }, token).ConfigureAwait(false);
                if (bucket.VersioningConfig?.Status != VersionStatus.Enabled)
                {
                    throw Unavailable("locate current version", writeMayHaveLanded: false);
                }
                return null;
            }
        }, cancellationToken).ConfigureAwait(false);

    public async IAsyncEnumerable<string> ListKeysAsync(
        string prefix, string? startAfter, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var request = new ListObjectsV2Request
        {
            BucketName = Descriptor.Bucket,
            Prefix = prefix,
            StartAfter = startAfter,
            MaxKeys = PageSize
        };
        string? previous = startAfter;
        while (true)
        {
            var page = await SendAsync("list keys", token =>
            {
                CameraAgentWorkloadTelemetry.RecordSiloRequest("ListObjectsV2");
                return client.ListObjectsV2Async(request, token);
            }, cancellationToken)
                .ConfigureAwait(false);
            foreach (var entry in page.S3Objects ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!entry.Key.StartsWith(prefix, StringComparison.Ordinal) ||
                    string.CompareOrdinal(entry.Key, previous) <= 0)
                {
                    throw Unavailable("list ordered keys", writeMayHaveLanded: false);
                }
                previous = entry.Key;
                yield return entry.Key;
            }

            if (page.IsTruncated != true)
            {
                yield break;
            }
            if (string.IsNullOrEmpty(page.NextContinuationToken) || page.NextContinuationToken == request.ContinuationToken)
            {
                throw Unavailable("continue listing keys", writeMayHaveLanded: false);
            }
            request.StartAfter = null;
            request.ContinuationToken = page.NextContinuationToken;
        }
    }

    private string RequireVersion(string? versionId, string operation, bool writeMayHaveLanded) =>
        !string.IsNullOrWhiteSpace(versionId) && versionId != "null"
            ? versionId
            : throw Unavailable(operation, writeMayHaveLanded);

    private async Task<T> SendAsync<T>(
        string operation, Func<CancellationToken, Task<T>> send, CancellationToken cancellationToken, bool writeMayHaveLanded = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(requestTimeout);
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            return await send(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (Descriptor.StoreClass == SiloStoreClass.Archive && IsTlsFailure(exception))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw SiloArchiveStore.TlsFailure();
        }
        catch (Exception exception) when (exception is not (SiloChecksumRejectedException or SiloStoreUnavailableException) &&
            IsRequestFailure(exception))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Provider errors can contain endpoint details or untrusted response data.
            throw RequestUnavailable(Descriptor, operation, writeMayHaveLanded, exception);
        }
    }

    private SiloStoreUnavailableException Unavailable(string operation, bool writeMayHaveLanded) =>
        new(Descriptor.StoreId, operation, writeMayHaveLanded);

    internal static SiloStoreUnavailableException RequestUnavailable(SiloStoreDescriptor store, string operation,
        bool writeMayHaveLanded, Exception exception) => new(store.StoreId, operation, writeMayHaveLanded)
        {
            Reason = store.StoreClass == SiloStoreClass.Archive && IsConnectionFailure(exception) ? SiloArchiveStore.UnreachableReason : null
        };

    internal static bool IsRequestFailure(Exception exception) =>
        exception is AmazonServiceException or AmazonClientException or HttpRequestException or IOException ||
        IsConnectionFailure(exception);

    internal static bool IsConnectionFailure(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            if (exception is TimeoutException or SocketException or OperationCanceledException or
                HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError })
                return true;
        }
        return false;
    }

    internal static bool IsTlsFailure(Exception? exception)
    {
        for (var cause = exception; cause is not null; cause = cause.InnerException)
        {
            if (cause is AuthenticationException or HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError })
                return !IsConnectionFailure(exception);
        }
        return false;
    }
}
