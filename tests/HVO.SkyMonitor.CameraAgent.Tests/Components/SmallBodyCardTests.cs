using Bunit;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.CameraAgent.Common.Configuration;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Scheduling;
using HVO.SkyMonitor.CameraAgent.Common.SkyMap;
using HVO.SkyMonitor.CameraAgent.Common.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Components.Operations;
using HVO.SkyMonitor.CameraAgent.Tests.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Tests.Services;
using HVO.SkyMonitor.Processing.Tests;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using static HVO.SkyMonitor.CameraAgent.Tests.SmallBodies.SmallBodyTestData;

namespace HVO.SkyMonitor.CameraAgent.Tests.Components;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Ui")]
public sealed class SmallBodyCardTests
{
    [TestMethod]
    public async Task ToggleShowsOnlySiteBoundPredictionsAndKeepsOfflineAndCarriedForwardVisible()
    {
        using var directory = new TempDirectory();
        using var store = new SmallBodySnapshotStore(directory.Root);
        var snapshot = await ImportAsync(store, version: 2).ConfigureAwait(false);
        var settings = EnabledOptions(AsteroidTarget, CometTarget);
        settings.NetworkEnabled = false;
        var options = Options.Create(settings);
        var site = Site();
        var locations = new Locations(site);
        var accessor = new CameraAgentConfigurationAccessor();
        var fixture = new CaptureSatelliteFixture();
        var config = fixture.Configuration with { DeploymentLocation = site };
        accessor.SetConfiguration(config);

        var clock = new Clock(Start.AddMinutes(25));
        var resolver = new TimeData(SmallBodyObservingTests.FixtureTime());
        using var schedule = new CaptureScheduleRuntimeCoordinator(null!, null!, null!, null!, null!, clock);
        using var context = new BunitContext();
        context.Services.AddSingleton(options);
        context.Services.AddSingleton<IDeploymentLocationStore>(locations);
        context.Services.AddSingleton<ICameraAgentConfigurationAccessor>(accessor);
        context.Services.AddSingleton(schedule);
        context.Services.AddSingleton(new SmallBodyObservingService(store, resolver, locations, options, clock));
        var source = SkyMapTestData.Result(clock.Now);
        var scene = source with
        {
            Observer = source.Observer with { LocationId = site.LocationId, Version = site.Version, CanonicalSha256 = site.CanonicalSha256, TimeZoneId = site.TimeZoneId },
            Geometry = source.Geometry with { RigProfileHashSha256 = CameraRigProfileIdentity.ComputeSha256(config.Rig), WidthPixels = 640, HeightPixels = 640 }
        };
        var card = context.Render<SmallBodyCard>(parameters => parameters.Add(component => component.Scene, scene));
        Assert.DoesNotContain("NASA/JPL-Caltech", card.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Predicted magnitude", card.Markup, StringComparison.Ordinal);

        await card.Find("input").ChangeAsync(new ChangeEventArgs { Value = true }).ConfigureAwait(false);
        card.WaitForAssertion(() =>
        {
            Assert.Contains("Offline", card.Markup, StringComparison.Ordinal);
            Assert.Contains("Carried forward", card.Markup, StringComparison.Ordinal);
            Assert.Contains("Altitude", card.Markup, StringComparison.Ordinal);
            Assert.Contains("Predicted magnitude", card.Markup, StringComparison.Ordinal);
            Assert.Contains("estimates of brightness", card.Markup, StringComparison.Ordinal);
            Assert.Contains("Valid through", card.Markup, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(snapshot.Manifest.AttributionText, card.Markup.Replace("&#x27;", "'", StringComparison.Ordinal), StringComparison.Ordinal);
        });

        card.Render(parameters => parameters.Add(component => component.Scene, scene with { AtUtc = Start.AddDays(2) }));
        card.WaitForAssertion(() => Assert.Contains("outside the verified ephemeris range", card.Markup, StringComparison.Ordinal));
        locations.Active = Site(4);
        card.Render(parameters => parameters.Add(component => component.Scene, scene));
        card.WaitForAssertion(() => Assert.Contains("different site revision", card.Markup, StringComparison.Ordinal));

        await card.Find("input").ChangeAsync(new ChangeEventArgs { Value = false }).ConfigureAwait(false);
        Assert.DoesNotContain("NASA/JPL-Caltech", card.Markup, StringComparison.Ordinal);
    }
}
