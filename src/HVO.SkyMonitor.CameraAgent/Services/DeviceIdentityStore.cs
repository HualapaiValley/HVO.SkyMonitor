using System;
using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using HVO.SkyMonitor.CameraAgent.Configuration;

namespace HVO.SkyMonitor.CameraAgent.Services;

internal interface IDeviceIdentityStore
{
    Task<DeviceIdentity?> ReadAsync(CancellationToken cancellationToken = default);
    Task<DeviceIdentity> GetOrCreateAsync(CancellationToken cancellationToken = default);
}

internal sealed record DeviceIdentity(
    string DeviceId,
    DateTimeOffset CreatedUtc);

internal sealed class DeviceIdentityStore(
    IOptions<DeviceProvisioningOptions> optionsAccessor,
    TimeProvider timeProvider,
    ILogger<DeviceIdentityStore> logger) : IDeviceIdentityStore, IDisposable
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly DeviceProvisioningOptions options = optionsAccessor.Value;
    private readonly SemaphoreSlim mutex = new(1, 1);
    private DeviceIdentity? cached;

    public async Task<DeviceIdentity?> ReadAsync(CancellationToken cancellationToken = default)
    {
        await mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = options.GetIdentityPath();
            return cached ?? (File.Exists(path)
                ? await ReadFileAsync(path, cancellationToken).ConfigureAwait(false)
                : null);
        }
        finally
        {
            mutex.Release();
        }
    }

    public async Task<DeviceIdentity> GetOrCreateAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = cached;
        if (snapshot is not null)
        {
            return snapshot;
        }

        await mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            snapshot = cached;
            if (snapshot is not null)
            {
                return snapshot;
            }

            var path = options.GetIdentityPath();
            DeviceStateFilePermissions.RestrictDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path))
            {
                DeviceStateFilePermissions.RestrictFile(path);
                cached = await ReadFileAsync(path, cancellationToken).ConfigureAwait(false);
                return cached;
            }

            var identity = new DeviceIdentity(
                Guid.NewGuid().ToString("N"),
                timeProvider.GetUtcNow());

            await using (var stream = File.Create(path))
            {
                await JsonSerializer.SerializeAsync(stream, identity, SerializerOptions, cancellationToken).ConfigureAwait(false);
            }
            DeviceStateFilePermissions.RestrictFile(path);

            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("Generated new device identity {DeviceId}", identity.DeviceId);
            }
            cached = identity;
            return identity;
        }
        finally
        {
            mutex.Release();
        }
    }

    private static async Task<DeviceIdentity> ReadFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<DeviceIdentity>(stream, SerializerOptions, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Device identity file was empty or malformed.");
    }

    public void Dispose() => mutex.Dispose();

}
