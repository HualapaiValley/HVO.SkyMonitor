using System.Text.Json;
using System.Text.Json.Serialization;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.OrbitalPlanning;
using HVO.SkyMonitor.CameraAgent.Common.SkyMap;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;

/// <summary>Freezes the planning inputs without changing the Kestrel host's operational clock or camera.</summary>
internal sealed class SatellitePlanningFixture : TimeProvider, ICameraAgentConfigurationAccessor, IOrbitalSnapshotReader
{
    private static readonly JsonSerializerOptions SettingsJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string timeDirectory;
    private readonly OrbitalSnapshot snapshot;

    internal SatellitePlanningFixture(string site, string snapshotName, DateTimeOffset now)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "HVO.SkyMonitor.v9.slnx")))
            root = root.Parent;
        if (root is null) throw new DirectoryNotFoundException("The orbital browser fixtures require the SkyMonitor source checkout.");
        var fixtures = Path.Combine(root.FullName, "tests", "fixtures", "orbital-prediction-v1");
        timeDirectory = Path.Combine(fixtures, "time");
        var camera = Path.Combine(fixtures, "virtual-camera");
        var settings = JsonSerializer.Deserialize<CameraModuleConfig>(File.ReadAllBytes(Path.Combine(camera, $"settings-{site}.json")), SettingsJson)
            ?? throw new InvalidDataException("Missing virtual-camera settings.");
        var location = settings.Observatory;
        Configuration = settings with
        {
            DeploymentLocation = DeploymentLocationSnapshot.Create(site, 1, "startup-seed", null, DateTimeOffset.UnixEpoch,
                null, location.LatitudeDegrees, location.LongitudeDegrees, location.ElevationMeters, location.TimeZoneId)
        };
        var directory = Path.Combine(camera, "snapshots", snapshotName);
        var parsed = OrbitalSnapshot.Parse(File.ReadAllBytes(Path.Combine(directory, "manifest.json")), File.ReadAllBytes(Path.Combine(directory, "records.json")));
        snapshot = parsed.Snapshot ?? throw new InvalidDataException(parsed.Reason);
        Now = now;
    }

    internal CameraModuleConfig Configuration { get; private set; }
    internal DateTimeOffset Now { private get; set; }
    internal bool HasCurrentSnapshot { private get; set; } = true;
    public override DateTimeOffset GetUtcNow() => Now;
    public bool IsConfigured => true;
    public void SetConfiguration(CameraModuleConfig config) => Configuration = config;

    public ValueTask<CameraModuleConfig> WaitForConfigurationAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Configuration);
    }

    public ValueTask<OrbitalSnapshotReadResult> ReadCurrentAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(HasCurrentSnapshot ? OrbitalSnapshotReadResult.Available(snapshot)
            : OrbitalSnapshotReadResult.Unavailable(OrbitalSnapshotUnavailableReason.NoActiveSnapshot));
    }

    public ValueTask<OrbitalSnapshotReadResult> ReadExactAsync(string snapshotSha256, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(snapshot.Manifest.ManifestSha256 == snapshotSha256 ? OrbitalSnapshotReadResult.Available(snapshot)
            : OrbitalSnapshotReadResult.Unavailable(OrbitalContract.IsSha256(snapshotSha256)
                ? OrbitalSnapshotUnavailableReason.UnknownIdentity : OrbitalSnapshotUnavailableReason.InvalidIdentity));
    }

    internal void Register(IServiceCollection services)
    {
        services.PostConfigure<CameraAgentSatellitePlanningOptions>(options =>
        {
            options.Enabled = true;
            options.EarthOrientationPath = Path.Combine(timeDirectory, "predicted-2026.finals2000A");
            options.EarthOrientationSha256 = "A11AD9627063DC10FA59FE25B9F9C07F0BACF81EA65F9405F40E4055DAA42E8B";
            options.LeapSecondsPath = Path.Combine(timeDirectory, "leap-seconds.list");
            options.LeapSecondsSha256 = "DB5A895F16853B03BFC865E8D68F9FC8710EF1740E3400C701CD46A5BBBC3433";
        });
        services.AddSingleton<ICameraAgentSkyMapProjection>(provider => new CameraAgentSkyMapProjection(
            this, provider.GetRequiredService<ICelestialCatalog>(), this));
        services.AddSingleton<ICameraAgentSatellitePlanner>(provider => new CameraAgentSatellitePlanner(
            provider.GetRequiredService<ICameraAgentSkyMapProjection>(), this, provider.GetRequiredService<ICameraAgentOrbitalTimeSource>(),
            new CameraAgentOrbitalPlanningEngineFactory(this), provider.GetRequiredService<IOptionsMonitor<CameraAgentSatellitePlanningOptions>>(),
            this, this));
    }
}
