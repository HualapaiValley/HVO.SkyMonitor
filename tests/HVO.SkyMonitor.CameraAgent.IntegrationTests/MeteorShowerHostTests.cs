using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using HVO.SkyMonitor.Astronomy.MeteorShowers;
using HVO.SkyMonitor.CameraAgent.Common.MeteorShowers;
using HVO.SkyMonitor.CameraAgent.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace HVO.SkyMonitor.CameraAgent.IntegrationTests;

[TestClass]
[TestCategory("Integration")]
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
public sealed class MeteorShowerHostTests
{
    [TestMethod]
    public async Task HostImportsAtStartupAndRendersTheRetainedSnapshotAfterRejectingAReplacementAsync()
    {
        var input = Path.Combine(AppContext.BaseDirectory, "Fixtures", "meteor-showers", "identity-only.json");
        var digest = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(input).ConfigureAwait(false)));
        var root = Directory.CreateTempSubdirectory("meteor-host-").FullName;
        try
        {
            using (var first = new CameraAgentIntegrationFixture { KeepStorageOnDispose = true })
            {
                await first.InitializeAsync(settings: Settings(input, digest), storageRoot: root).ConfigureAwait(false);
                using var scope = first.CreateCameraAgentScope();
                var reader = scope.ServiceProvider.GetRequiredService<IMeteorShowerSnapshotReader>();
                var active = await reader.ReadAsync().ConfigureAwait(false);
                Assert.AreEqual("identity-only", active.Snapshot?.SnapshotId);
                Assert.AreEqual(digest, active.RawSha256);
                using var client = OwnerClient(first);
                var observatory = await client.GetStringAsync(new Uri("/operations/site", UriKind.Relative)).ConfigureAwait(false);
                Assert.Contains("hvo-meteor-shower-card-v1", observatory, StringComparison.Ordinal);
                Assert.Contains("identity/radiant snapshot only", observatory, StringComparison.Ordinal);
            }

            using var restarted = new CameraAgentIntegrationFixture { KeepStorageOnDispose = true };
            // An HTTP address is an invalid local import. The host never dereferences it.
            await restarted.InitializeAsync(settings: Settings("https://example.invalid/meteor.json", digest), storageRoot: root)
                .ConfigureAwait(false);
            using var retainedScope = restarted.CreateCameraAgentScope();
            var status = retainedScope.ServiceProvider.GetRequiredService<MeteorShowerSnapshotStore>().Status;
            Assert.AreEqual(MeteorShowerSnapshotUnavailableReason.InvalidSchema, status.ImportFailure);
            Assert.AreEqual(digest, status.Active.RawSha256);
            using var restartedClient = OwnerClient(restarted);
            var software = await restartedClient.GetStringAsync(new Uri("/operations/software", UriKind.Relative)).ConfigureAwait(false);
            Assert.Contains("Last known good", software, StringComparison.Ordinal);
            Assert.Contains(digest, software, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static HttpClient OwnerClient(CameraAgentIntegrationFixture fixture)
    {
        var client = fixture.CreateCameraAgentClient();
        client.DefaultRequestHeaders.Add(IntegrationUserAuthenticationHandler.UserIdHeader, fixture.OwnerId);
        return client;
    }

    private static Dictionary<string, string?> Settings(string path, string digest) => new()
    {
        [MeteorShowerOptions.Section + ":Enabled"] = "true",
        [MeteorShowerOptions.Section + ":SnapshotPath"] = path,
        [MeteorShowerOptions.Section + ":SnapshotSha256"] = digest
    };
}
