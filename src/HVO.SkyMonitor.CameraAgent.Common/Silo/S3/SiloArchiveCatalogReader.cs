namespace HVO.SkyMonitor.CameraAgent.Common.Silo.S3;

/// <summary>Reads only receipted archive locators and respects the archive owner's exact-version disposition.</summary>
internal sealed class SiloArchiveCatalogReader(SiloArchiveStore archive) : ISiloObjectStore, ISiloVersionMetadata
{
    public SiloStoreDescriptor Descriptor => archive.Objects.Descriptor;

    internal ValueTask<bool> WasExpiredAsync(SiloExactLocator locator, CancellationToken cancellationToken) =>
        archive.WasExpiredAsync(locator, cancellationToken);

    public async ValueTask<SiloOpenResult> OpenVersionAsync(string key, string versionId, CancellationToken cancellationToken)
    {
        try
        {
            if (await WasExpiredAsync(new(Descriptor.StoreId, Descriptor.Bucket, key, versionId), cancellationToken).ConfigureAwait(false))
                return new(SiloOpenStatus.NoSuchVersion, null);
            return await archive.Objects.OpenVersionAsync(key, versionId, cancellationToken).ConfigureAwait(false);
        }
        catch (SiloArchiveException)
        {
            // Archive qualification still receives its original errors. Catalog reads need a retryable route outcome.
            throw new SiloStoreUnavailableException(Descriptor.StoreId, "open archive version for restore", writeMayHaveLanded: false);
        }
    }

    public ValueTask<long?> ReadVersionLengthAsync(string key, string versionId, CancellationToken cancellationToken) =>
        archive.Objects.ReadVersionLengthAsync(key, versionId, cancellationToken);

    public ValueTask<SiloPutResult> PutCreateOnlyAsync(SiloPutRequest request, CancellationToken cancellationToken) =>
        ValueTask.FromException<SiloPutResult>(new NotSupportedException("The catalog archive route is read-only."));

    public ValueTask<string?> LocateCurrentVersionAsync(string key, CancellationToken cancellationToken) =>
        archive.Objects.LocateCurrentVersionAsync(key, cancellationToken);

    public IAsyncEnumerable<string> ListKeysAsync(string prefix, string? startAfter, CancellationToken cancellationToken) =>
        archive.Objects.ListKeysAsync(prefix, startAfter, cancellationToken);
}
