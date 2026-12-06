using System.Text;
using System.Text.Json;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.Astronomy.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Options;
using HVO.SkyMonitor.CameraAgent.Common.OrbitalPlanning;
using HVO.SkyMonitor.CameraAgent.Common.SmallBodies;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using static HVO.SkyMonitor.CameraAgent.Tests.SmallBodies.SmallBodyTestData;

namespace HVO.SkyMonitor.CameraAgent.Tests.SmallBodies;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", CameraAgentTestAreas.OrbitalPlanning)]
public sealed class SmallBodyObservingTests
{
    [TestMethod]
    public async Task PlanningUsesGeometricHorizonAndPinsProvenanceForExactReplay()
    {
        using var temp = new TempDirectory();
        using var store = new SmallBodySnapshotStore(temp.Root);
        var snapshot = await ImportAsync(store).ConfigureAwait(false);
        var options = EnabledOptions(AsteroidTarget, CometTarget);
        var location = new Locations(Site());
        var clock = new Clock();
        var bundle = FixtureTime();
        var resolver = new TimeData(bundle);
        var service = new SmallBodyObservingService(store, resolver, location, Options.Create(options), clock);
        var utc = Start.AddMinutes(5);

        var plan = await service.ObserveAsync(utc, Token, refraction: new RefractionOptions(true)).ConfigureAwait(false);
        Assert.AreEqual(SmallBodyObservingState.Available, plan.State);
        var position = plan.Samples.Single().Bodies[0].Position!;
        Assert.IsTrue(double.IsFinite(position.GeometricDirection.AltitudeDegrees));
        Assert.IsTrue(position.GeometricDirection.AzimuthDegrees is >= 0 and < 360);
        Assert.IsNotNull(position.ApparentDirection);
        Assert.AreEqual(snapshot.Manifest.ManifestSha256, position.Provenance.ManifestSha256);
        Assert.AreEqual(bundle.Data.EarthOrientationSha256, position.Provenance.EarthOrientationSha256);
        Assert.AreEqual(bundle.Data.LeapSecondsSha256, position.Provenance.LeapSecondsSha256);
        Assert.AreEqual(bundle.Id, position.Provenance.TimeDataBundleId);
        Assert.AreEqual(SmallBodyUncertaintyStatus.Formal3SigmaAvailable, position.Uncertainty.UncertaintyStatus);
        Assert.AreEqual(SmallBodyUncertaintyStatus.Unavailable, plan.Samples[0].Bodies[1].Position?.Uncertainty.UncertaintyStatus);
        var pinned = await service.ObservePinnedAsync(utc, bundle, Token).ConfigureAwait(false);
        Assert.AreEqual(position.GeometricDirection, pinned.Samples[0].Bodies[0].Position?.GeometricDirection);

        var window = await service.ObserveWindowAsync(new(Start, Start.AddMinutes(9)), TimeSpan.FromMinutes(4), Token).ConfigureAwait(false);
        CollectionAssert.AreEqual(new[] { Start, Start.AddMinutes(4), Start.AddMinutes(8), Start.AddMinutes(9) },
            window.Samples.Select(sample => sample.Utc).ToArray());

        location.Active = Site(4);
        Assert.AreEqual(SmallBodyObservingState.ObserverMismatch, (await service.ObserveAsync(utc, Token).ConfigureAwait(false)).State);
        var request = new SmallBodyPositionRequest(Asteroid, Observer, utc, Start, options.MaximumFreshAge,
            SmallBodyPredictionUse.Planning, null, DisplayRefraction: new RefractionOptions(true));
        var replay = await service.ReplayExactAsync(request, position.Provenance, Token).ConfigureAwait(false);
        Assert.IsNotNull(replay.Position);
        Assert.AreEqual(position.Provenance, replay.Position.Provenance);
        Assert.AreEqual(position.GeometricDirection, replay.Position.GeometricDirection);
        Assert.AreEqual(position.ApparentDirection, replay.Position.ApparentDirection);
        resolver.ExactAvailable = false;
        Assert.AreEqual(SmallBodyEvaluationUnavailableReason.TimeDataUnavailable,
            (await service.ReplayExactAsync(request, position.Provenance, Token).ConfigureAwait(false)).Reason);
        Assert.AreEqual(SmallBodyEvaluationUnavailableReason.SnapshotMismatch,
            (await service.ReplayExactAsync(request, position.Provenance with { ManifestSha256 = new string('A', 64) }, Token).ConfigureAwait(false)).Reason);
    }

    [TestMethod]
    public async Task ReportsUnconfiguredUnavailableStaleOutOfRangeAndMissingTime()
    {
        using var temp = new TempDirectory();
        using var store = new SmallBodySnapshotStore(temp.Root);
        var options = new SmallBodyOptions();
        var clock = new Clock();
        var locations = new Locations(Site());
        var service = new SmallBodyObservingService(store, new TimeData(FixtureTime()), locations, Options.Create(options), clock);
        Assert.AreEqual(SmallBodyObservingState.Unconfigured, (await service.ObserveAsync(Start, Token).ConfigureAwait(false)).State);
        options.Enabled = true;
        Assert.AreEqual(SmallBodyObservingState.Unconfigured, (await service.ObserveAsync(Start, Token).ConfigureAwait(false)).State);
        options.Watchlist = [AsteroidTarget, new SmallBodyWatchTarget { SpkId = "1" }];
        Assert.AreEqual(SmallBodyObservingState.Unavailable, (await service.ObserveAsync(Start, Token).ConfigureAwait(false)).State);
        await ImportAsync(store).ConfigureAwait(false);
        var missingTime = await service.ObservePinnedAsync(Start, null, Token).ConfigureAwait(false);
        Assert.AreEqual(SmallBodyEvaluationUnavailableReason.TimeDataUnavailable, missingTime.Samples[0].Bodies[0].Reason);
        Assert.AreEqual(SmallBodyEvaluationUnavailableReason.UnknownIdentity, missingTime.Samples[0].Bodies[1].Reason);
        Assert.AreEqual(SmallBodyEvaluationUnavailableReason.OutOfRange,
            (await service.ObserveAsync(Start.AddMinutes(-1), Token).ConfigureAwait(false)).Samples[0].Bodies[0].Reason);
        clock.Now = Start.AddDays(3);
        var expired = await service.ObserveAsync(Start, Token).ConfigureAwait(false);
        Assert.AreEqual(SmallBodyObservingState.Stale, expired.State);
        Assert.AreEqual(SmallBodyEvaluationUnavailableReason.Expired, expired.Samples[0].Bodies[0].Reason);
        locations.Active = null;
        Assert.AreEqual(SmallBodyObservingState.Unconfigured, (await service.ObserveAsync(Start, Token).ConfigureAwait(false)).State);
        locations.Active = Site();
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() =>
            service.ObserveWindowAsync(new(Start, Start.AddHours(25)), TimeSpan.FromMinutes(10), Token).AsTask()).ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() =>
            service.ObserveWindowAsync(new(Start, Start.AddHours(1)), TimeSpan.FromSeconds(1), Token).AsTask()).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task ResolverMatchesBundledThenArchivedBytesAndRejectsPrunedPairs()
    {
        using var temp = new TempDirectory();
        var options = EnabledOptions(AsteroidTarget);
        options.TimeDataArchiveDirectory = Path.Combine(temp.Root, "archive");
        var managed = new CameraAgentManagedTimeDataStore(Path.Combine(temp.Root, "managed"));
        var bundled = Path.Combine(temp.Root, "bundled");
        var resolver = new SmallBodyTimeDataResolver(managed, Options.Create(options), bundled);
        Assert.IsNull(await resolver.ResolveAsync(new(Start, Start), Token).ConfigureAwait(false));
        await WriteTimeFilesAsync(bundled, CameraAgentPinnedOrbitalTimeSource.ProvenanceSchema).ConfigureAwait(false);
        var bundle = await resolver.ResolveAsync(new(Start, Start), Token).ConfigureAwait(false);
        Assert.IsNotNull(bundle);
        var pin = new SmallBodyPositionProvenance(new string('A', 64), new string('B', 64), Observer.ObserverBindingSha256,
            bundle.Data.EarthOrientationSha256, bundle.Data.LeapSecondsSha256, bundle.Id, bundle.Data.Evaluate(Start).Status);
        Assert.AreEqual(bundle.Id, (await resolver.ResolveExactAsync(pin, Token).ConfigureAwait(false))?.Id);
        Assert.IsNull(await resolver.ResolveExactAsync(pin with { EarthOrientationSha256 = null }, Token).ConfigureAwait(false));
        Assert.IsNull(await resolver.ResolveExactAsync(pin with { TimeDataBundleId = "wrong" }, Token).ConfigureAwait(false));

        Directory.Delete(bundled, recursive: true);
        Assert.IsNull(await resolver.ResolveExactAsync(pin, Token).ConfigureAwait(false));
        var archive = Path.Combine(options.TimeDataArchiveDirectory, bundle.Id);
        await WriteTimeFilesAsync(archive, CameraAgentManagedTimeDataStore.ProvenanceSchema).ConfigureAwait(false);
        Assert.AreEqual(bundle.Id, (await resolver.ResolveExactAsync(pin, Token).ConfigureAwait(false))?.Id);
        await File.WriteAllTextAsync(Path.Combine(archive, "eop"), "altered", Token).ConfigureAwait(false);
        Assert.IsNull(await resolver.ResolveExactAsync(pin, Token).ConfigureAwait(false));
    }

    [TestMethod]
    public async Task StandaloneDiBindsConfigurationAndHealthFromTheSameStore()
    {
        using var temp = new TempDirectory();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SmallBodies:Enabled"] = "true",
            ["SmallBodies:Watchlist:0:SpkId"] = Asteroid,
            ["SmallBodies:Watchlist:0:Designation"] = "999999"
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOptions<CameraAgentHostOptions>>(Options.Create(new CameraAgentHostOptions { RawIngressRoot = temp.Root }));
        var locations = new Locations(Site());
        services.AddSingleton<IDeploymentLocationStore>(locations);
        services.AddSingleton<TimeProvider>(new Clock());
        services.AddSmallBodyEphemeris(configuration);
        using var provider = services.BuildServiceProvider();
        var configured = provider.GetRequiredService<IOptions<SmallBodyOptions>>().Value;
        Assert.IsTrue(configured.Enabled);
        Assert.IsFalse(configured.NetworkEnabled);
        Assert.AreEqual(Asteroid, configured.Watchlist.Single().SpkId);
        Assert.AreSame(provider.GetRequiredService<ISmallBodySnapshotStore>(), provider.GetRequiredService<ISmallBodySnapshotReader>());
        Assert.IsNotNull(provider.GetRequiredService<SmallBodyObservingService>());
        foreach (var service in provider.GetServices<IHostedService>())
        {
            await service.StartAsync(Token).ConfigureAwait(false);
            await service.StopAsync(Token).ConfigureAwait(false);
        }
        var report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync(Token).ConfigureAwait(false);
        Assert.AreEqual(HealthStatus.Degraded, report.Entries["small-body-ephemeris"].Status);
        Assert.AreEqual("Offline", report.Entries["small-body-ephemeris"].Description);

        await ImportAsync(provider.GetRequiredService<SmallBodySnapshotStore>()).ConfigureAwait(false);
        var health = provider.GetRequiredService<HealthCheckService>();
        Assert.AreEqual(HealthStatus.Healthy, (await health.CheckHealthAsync(Token).ConfigureAwait(false)).Status);
        locations.Active = Site(4);
        Assert.AreEqual(HealthStatus.Degraded, (await health.CheckHealthAsync(Token).ConfigureAwait(false)).Status);
        locations.Active = Site();
        configured.Watchlist = [new SmallBodyWatchTarget { SpkId = "1" }];
        Assert.AreEqual(HealthStatus.Degraded, (await health.CheckHealthAsync(Token).ConfigureAwait(false)).Status);
        configured.Watchlist = [];
        Assert.AreEqual(HealthStatus.Healthy, (await health.CheckHealthAsync(Token).ConfigureAwait(false)).Status);
        configured.Enabled = false;
        Assert.AreEqual(HealthStatus.Healthy, (await health.CheckHealthAsync(Token).ConfigureAwait(false)).Status);
    }

    [TestMethod]
    public async Task ManagedTimePredecessorCanReplayWithoutTheCurrentPair()
    {
        using var temp = new TempDirectory();
        var managed = new CameraAgentManagedTimeDataStore(Path.Combine(temp.Root, "managed"));
        var resolver = new SmallBodyTimeDataResolver(managed, Options.Create(EnabledOptions(AsteroidTarget)), Path.Combine(temp.Root, "absent"));
        const string current = "20261127T010000Z-00000001";
        const string predecessor = "20261127T000000Z-00000000";
        await WriteTimeFilesAsync(managed.PairDirectory(predecessor), CameraAgentManagedTimeDataStore.ProvenanceSchema).ConfigureAwait(false);
        var pointer = Path.Combine(managed.RootDirectory, CameraAgentManagedTimeDataStore.PointerFile);
        var fixture = FixtureTime().Data;
        var settings = new
        {
            schema = CameraAgentManagedTimeDataStore.PointerSchema,
            pair = current,
            previous = predecessor,
            adoptedUtc = Start,
            history = new[] { new { pair = current, retrievedUtc = Start, adoptedUtc = Start,
                earthOrientationSha256 = fixture.EarthOrientationSha256, leapSecondsSha256 = fixture.LeapSecondsSha256 } }
        };
        await File.WriteAllBytesAsync(pointer, JsonSerializer.SerializeToUtf8Bytes(settings), Token).ConfigureAwait(false);
        var resolution = await resolver.ResolveAsync(new(Start, Start), Token).ConfigureAwait(false);
        Assert.IsNotNull(resolution);
        Assert.AreEqual(fixture.EarthOrientationSha256, resolution.Data.EarthOrientationSha256);
        var pin = new SmallBodyPositionProvenance(new string('A', 64), new string('B', 64), Observer.ObserverBindingSha256,
            fixture.EarthOrientationSha256, fixture.LeapSecondsSha256, resolution.Id, fixture.Evaluate(Start).Status);
        Assert.AreEqual(resolution.Id, (await resolver.ResolveExactAsync(pin, Token).ConfigureAwait(false))?.Id);
        await File.WriteAllTextAsync(pointer, "corrupt", Token).ConfigureAwait(false);
        Assert.IsNull(await resolver.ResolveExactAsync(pin, Token).ConfigureAwait(false));
    }

    internal static SmallBodyTimeBundle FixtureTime()
    {
        using var vectors = JsonDocument.Parse(Fixture("evaluation/cases.json"));
        var (eop, leap) = TimeParts(vectors);
        return new("fixture-eop", OrbitalTimeData.FromFinals2000A(Encoding.UTF8.GetBytes(eop.GetProperty("bytes").GetString()!),
            Encoding.UTF8.GetBytes(leap.GetProperty("bytes").GetString()!)));
    }

    private async Task WriteTimeFilesAsync(string directory, string schema)
    {
        Directory.CreateDirectory(directory);
        using var vectors = JsonDocument.Parse(Fixture("evaluation/cases.json"));
        var (eop, leap) = TimeParts(vectors);
        await File.WriteAllTextAsync(Path.Combine(directory, "eop"), eop.GetProperty("bytes").GetString()!, Token).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(directory, "leap"), leap.GetProperty("bytes").GetString()!, Token).ConfigureAwait(false);
        await File.WriteAllBytesAsync(Path.Combine(directory, CameraAgentPinnedOrbitalTimeSource.ProvenanceFileName),
            JsonSerializer.SerializeToUtf8Bytes(new { schema, earthOrientation = Entry("eop", eop), leapSeconds = Entry("leap", leap) }), Token).ConfigureAwait(false);

        static object Entry(string file, JsonElement data) => new
        {
            file,
            sourceUrl = "https://example.invalid/",
            retrievedUtc = "2026-11-27T00:00:00Z",
            sha256 = data.GetProperty("sha256").GetString(),
            terms = "Synthetic"
        };
    }

    private static (JsonElement Eop, JsonElement Leap) TimeParts(JsonDocument vectors)
    {
        var time = vectors.RootElement.GetProperty("timeData");
        return (time.GetProperty("eops")[0], time.GetProperty("leapSeconds"));
    }

    public TestContext TestContext { get; set; } = null!;
    private CancellationToken Token => TestContext.CancellationToken;
}
