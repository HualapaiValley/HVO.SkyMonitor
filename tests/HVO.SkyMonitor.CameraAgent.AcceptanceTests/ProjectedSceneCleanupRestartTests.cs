using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.RawIngress;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests;

[TestClass]
[TestCategory("Integration")]
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
public sealed class ProjectedSceneCleanupRestartTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ProjectedSceneCleanupCancellationLeavesExactMarkerForRestartReconciliationAsync()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        using var warning = new CleanupWarning();
        var restarting = false;
        var host = await CameraAgentKestrelFixture.CreateAsync(services =>
        {
            // Drive reconciliation explicitly so the marker can be inspected before the restart pass.
            var reconcile = services.Single(service => service.ImplementationType == typeof(ProjectedSceneStageReconciliationService));
            services.Remove(reconcile);
            services.AddSingleton<ProjectedSceneStageReconciliationService>();
            if (restarting)
            {
                var capture = services.Single(service => service.ServiceType == typeof(IHostedService) &&
                    service.ImplementationType == typeof(CameraCaptureService));
                services.Remove(capture);
            }
            else
            {
                services.AddSingleton<IProjectedSceneStagingStore>(provider =>
                    new CancelFirstCleanup(provider.GetRequiredService<ProjectedSceneStagingStore>()));
                services.AddSingleton<ILoggerProvider>(warning);
            }
        }, scratchRoot: Path.GetTempPath()).ConfigureAwait(false);
        await using var fixtureScope = host.ConfigureAwait(false);

        var failure = await warning.Observed.Task.WaitAsync(token).ConfigureAwait(false);
        var stageKey = failure.StageKey;
        var stage = Path.Combine("staging", "projected-scenes", stageKey + ".json");
        var marker = Path.Combine("staging", "projected-scenes", stageKey + ".completed.json");
        var captureId = await ReadStageCaptureAsync(host.Root, stageKey, token).ConfigureAwait(false);
        var markerHash = await ReadMarkerHashAsync().ConfigureAwait(false);
        Assert.IsFalse(File.Exists(Path.Combine(host.Root, stage)));
        TestContext.WriteLine($"cancelled stage={stage} marker={marker} sha256={markerHash} capture={captureId:D} warning=2087 {failure.Message}");

        var journal = new SqliteRawCaptureJournal(Path.Combine(host.Root, "journal", "raw-ingress.db"), 30, usesSilo: true);
        var processing = host.Services.GetRequiredService<SqliteCaptureProcessingStore>();
        while (await journal.HasPendingSiloAdmissionAsync(captureId, token).ConfigureAwait(false))
            await Task.Delay(50, token).ConfigureAwait(false);

        DurableCaptureProduct? projectedScene;
        while (true)
        {
            var products = await processing.ReadCaptureProductsAsync(captureId, null, 50, token).ConfigureAwait(false);
            projectedScene = products.SingleOrDefault(product => product.NodeId == "ProjectedScene");
            if (projectedScene is not null)
                break;

            await Task.Delay(50, token).ConfigureAwait(false);
        }

        var original = await ReadCaptureAsync().ConfigureAwait(false);
        var beforeProduct = await ReadArtifactHashAsync(projectedScene.ArtifactId).ConfigureAwait(false);
        var raw = original.Artifacts.Single(artifact => artifact.Role == HVO.SkyMonitor.AgentCore.FrameArtifactRole.Raw);
        var beforeRaw = await ReadArtifactHashAsync(raw.ArtifactId).ConfigureAwait(false);
        TestContext.WriteLine($"before restart capture={captureId:D} raw_state={original.RawState} product={projectedScene.ArtifactId:D} sha256={beforeProduct} raw={raw.ArtifactId:D} sha256={beforeRaw}");

        restarting = true;
        await host.RestartAsync().ConfigureAwait(false);

        Assert.AreEqual(captureId, await ReadStageCaptureAsync(host.Root, stageKey, token).ConfigureAwait(false));
        Assert.AreEqual(markerHash, await ReadMarkerHashAsync().ConfigureAwait(false));
        TestContext.WriteLine($"after restart capture={captureId:D} persisted_marker={marker} sha256={markerHash}");

        var ingress = host.Services.GetRequiredService<IRawCaptureIngress>();
        while (!await ingress.InitializeForOperationsAsync(token).ConfigureAwait(false))
            await Task.Delay(50, token).ConfigureAwait(false);

        var reconciler = host.Services.GetRequiredService<ProjectedSceneStageReconciliationService>();
        ProjectedSceneStageReconciliationResult result;
        do
        {
            result = await reconciler.ReconcileOnceAsync(token).ConfigureAwait(false);
            if (File.Exists(Path.Combine(host.Root, marker)))
                await Task.Delay(50, token).ConfigureAwait(false);
        } while (File.Exists(Path.Combine(host.Root, marker)));

        Assert.IsGreaterThan(0, result.Deleted);
        Assert.IsFalse(File.Exists(Path.Combine(host.Root, stage)));
        Assert.IsFalse(File.Exists(Path.Combine(host.Root, marker)));
        var retained = await ReadCaptureAsync().ConfigureAwait(false);
        Assert.AreEqual(original.RawState, retained.RawState);
        var retainedProducts = await host.Services.GetRequiredService<SqliteCaptureProcessingStore>()
            .ReadCaptureProductsAsync(captureId, null, 50, token).ConfigureAwait(false);
        Assert.AreEqual(projectedScene, retainedProducts.Single(product => product.NodeId == "ProjectedScene"));
        Assert.AreEqual(beforeProduct, await ReadArtifactHashAsync(projectedScene.ArtifactId).ConfigureAwait(false));
        Assert.AreEqual(beforeRaw, await ReadArtifactHashAsync(raw.ArtifactId).ConfigureAwait(false));
        TestContext.WriteLine($"after retry marker_present=false stage_present=false inspected={result.Inspected} deleted={result.Deleted} raw_and_product_sha256_unchanged=true");

        async Task<string> ReadMarkerHashAsync() =>
            Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(host.Root, marker), token).ConfigureAwait(false)));

        async Task<CameraAgentGalleryCapture> ReadCaptureAsync()
        {
            var capture = await host.Services.GetRequiredService<ICameraAgentGallery>().GetCaptureAsync(captureId, token)
                .ConfigureAwait(false);
            Assert.IsNotNull(capture);
            Assert.AreEqual("committed", capture.RawState);
            return capture;
        }

        async Task<string> ReadArtifactHashAsync(Guid artifact)
        {
            var content = await host.Services.GetRequiredService<ICameraAgentArtifactService>().OpenContentAsync(artifact, token)
                .ConfigureAwait(false);
            Assert.AreEqual(CameraAgentArtifactReadStatus.Found, content.Status);
            Assert.IsNotNull(content.Content);
            var reader = content.Content;
            await using var contentScope = reader.ConfigureAwait(false);
            Assert.AreEqual(captureId, reader.CaptureId);
            using var bytes = new MemoryStream();
            await reader.CopyToAsync(bytes, token).ConfigureAwait(false);
            return Convert.ToHexString(SHA256.HashData(bytes.ToArray()));
        }
    }

    private static async Task<Guid> ReadStageCaptureAsync(string root, string stageKey, CancellationToken token)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "journal", "raw-ingress.db"),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ConnectionString);
        await connection.OpenAsync(token).ConfigureAwait(false);
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT capture_id FROM raw_captures WHERE state = 'committed' AND instr(CAST(manifest_json AS TEXT), $stage) > 0;";
        query.Parameters.AddWithValue("$stage", stageKey);
        using var rows = await query.ExecuteReaderAsync(token).ConfigureAwait(false);
        Assert.IsTrue(await rows.ReadAsync(token).ConfigureAwait(false));
        var captureId = Guid.Parse(rows.GetString(0));
        Assert.IsFalse(await rows.ReadAsync(token).ConfigureAwait(false));
        return captureId;
    }

    private sealed class CancelFirstCleanup(IProjectedSceneStagingStore inner) : IProjectedSceneStagingStore
    {
        private int _cancelled;

        public ValueTask StageAsync(string stageKey, string sceneId, VisibleScene scene, CancellationToken cancellationToken) =>
            inner.StageAsync(stageKey, sceneId, scene, cancellationToken);

        public ValueTask StageAsync(string stageKey, string sceneId, VisibleScene scene, CaptureProjectedSceneStageFacts facts,
            CancellationToken cancellationToken) =>
            inner.StageAsync(stageKey, sceneId, scene, facts, cancellationToken);

        public ValueTask<VisibleScene> StageVirtualSceneAsync(string stageKey, string sceneId, VisibleScene scene,
            CancellationToken cancellationToken) =>
            inner.StageVirtualSceneAsync(stageKey, sceneId, scene, cancellationToken);

        public ValueTask DeleteAsync(string stageKey, CancellationToken cancellationToken) =>
            inner.DeleteAsync(stageKey, cancellationToken);

        public ValueTask MarkCompletedAsync(string stageKey, CancellationToken cancellationToken) =>
            inner.MarkCompletedAsync(stageKey, cancellationToken);

        public ValueTask DeleteCompletedAsync(string stageKey, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _cancelled, 1) == 0)
                throw new CleanupCancelled(stageKey);

            return inner.DeleteCompletedAsync(stageKey, cancellationToken);
        }
    }

    [SuppressMessage("Design", "CA1032:Implement standard exception constructors", Justification = "This test-only exception always identifies the injected stage.")]
    private sealed class CleanupCancelled(string stageKey) : OperationCanceledException(
        $"Injected cancellation after publishing marker for stage {stageKey}.", new CancellationToken(true))
    {
        internal string StageKey { get; } = stageKey;
    }

    private sealed class CleanupWarning : ILoggerProvider, ILogger
    {
        internal TaskCompletionSource<(string StageKey, string Message)> Observed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id == 2087 && exception is CleanupCancelled cancelled)
                Observed.TrySetResult((cancelled.StageKey, formatter(state, exception)));
        }

        public void Dispose()
        {
        }
    }
}
