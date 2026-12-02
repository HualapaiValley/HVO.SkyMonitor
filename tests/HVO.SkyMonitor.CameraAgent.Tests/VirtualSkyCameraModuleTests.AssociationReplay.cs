using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.CameraAgent.Common.Capture;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Distribution;
using HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;
using HVO.SkyMonitor.CameraAgent.Common.Gallery;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace HVO.SkyMonitor.CameraAgent.Tests;

public sealed partial class VirtualSkyCameraModuleTests
{
    private static async Task VerifyMeasuredAssociationReplayAsync(
        ServiceProvider provider, Guid captureId, ProcessingGraphExecutionState liveExecution,
        string originalOutputIdentity, ProcessingArtifact originalArtifact, CenteredView view,
        CameraAgentLayeredPresentation originalPresentation, CancellationToken token)
    {
        var operations = provider.GetRequiredService<IProcessingGraphOperations>();
        var replay = await operations.SubmitReplayAsync(
            new(captureId, liveExecution.GraphRevisionId, liveExecution.PrimaryArtifactId),
            "verify-526-replay", "test-owner", token).ConfigureAwait(false);
        Assert.AreNotEqual(liveExecution.ExecutionId, replay.Execution.ExecutionId);
        var store = provider.GetRequiredService<SqliteCaptureProcessingStore>();
        var lease = await store.ClaimReplayAsync("test-replay-worker", token).ConfigureAwait(false);
        Assert.IsNotNull(lease);
        Assert.AreEqual(replay.Execution.ExecutionId, lease.Execution.ExecutionId);
        var persistence = provider.GetRequiredService<CaptureProcessingPersistence>();
        var graph = provider.GetRequiredService<ICaptureProcessingPipelineFactory>().CreateRetainedGraph(lease.Configuration);
        try
        {
            var execution = new ProcessingExecutionContext(
                lease.Execution.ExecutionId, ProcessingGraphExecutionClass.Replay,
                lease.Execution.GraphRevisionId, lease.Execution.LocalPlanIdentitySha256,
                false, lease.WorkId, lease.LeaseToken, lease.LeaseOwner,
                lease.Execution.DeadlineUtc, lease.ClaimCount);
            var result = await FrameProcessingWorker.ProcessGraphItemAsync(
                new(lease.Configuration, lease.Submission, lease.RawCapture, lease.WorkId, lease.LeaseToken, execution),
                graph, persistence, provider.GetRequiredService<CaptureProcessingTelemetry>(), lease.Execution.AttemptCount,
                NullLogger.Instance, token, durableAttempt: lease.ClaimCount,
                frozenPlanSuperseded: !lease.Revision.IsCompiledBy(graph)).ConfigureAwait(false);
            Assert.AreEqual(CaptureLaneHandlerOutcome.Completed, result.Outcome, result.Reason);
            await store.CompleteReplayAsync(lease, result, token).ConfigureAwait(false);
        }
        finally
        {
            graph.DisposeSteps();
        }

        var detail = await store.ReadExecutionDetailAsync(lease.Execution.ExecutionId, token).ConfigureAwait(false);
        Assert.IsNotNull(detail);
        var output = Assert.ContainsSingle(detail.Nodes.Single(static node => node.NodeId == "associated").Outputs);
        Assert.AreEqual(originalOutputIdentity, output.OutputIdentitySha256);
        var artifact = await persistence.ReadCenteredViewParentAsync(captureId, output.ArtifactId, token).ConfigureAwait(false);
        Assert.AreEqual(originalArtifact.ContentIdentitySha256, artifact.ContentIdentitySha256);
        CollectionAssert.AreEqual(originalArtifact.Payload.ToArray(), artifact.Payload.ToArray());
        var replayed = MeasuredStellarAssociationJson.Parse(artifact.Payload).Associations;
        Assert.IsNotNull(replayed);
        var prediction = Assert.ContainsSingle(detail.Nodes.Single(static node => node.NodeId == ExposureCatalogPredictionProducts.StepAlias).Outputs);
        Assert.AreEqual(prediction.ArtifactId, artifact.SourceArtifactIds![2]);
        var sceneArtifact = await persistence.ReadCenteredViewParentAsync(captureId, prediction.ArtifactId, token).ConfigureAwait(false);
        var scene = ProjectedSceneJson.Parse(sceneArtifact.Payload).Scene;
        Assert.IsNotNull(scene);
        Assert.AreEqual(replayed.Scene.SceneIdentitySha256, scene.SceneIdentitySha256);

        var manifest = view.Revision.Manifest;
        Assert.ContainsSingle(manifest.Layers.Where(static layer => layer.LayerKind == MeasuredAssociationPresentation.MeasuredLayerKind));
        Assert.ContainsSingle(manifest.Layers.Where(static layer => layer.LayerKind == MeasuredAssociationPresentation.ExpectedNotDetectedLayerKind));
        var payloads = new List<PresentationLayerPayloadV1>(manifest.Layers.Count);
        foreach (var layer in manifest.Layers)
        {
            var generated = layer.LayerKind switch
            {
                MeasuredAssociationPresentation.MeasuredLayerKind => MeasuredAssociationPresentation.CreateMeasuredPayload(replayed, scene),
                MeasuredAssociationPresentation.ExpectedNotDetectedLayerKind => MeasuredAssociationPresentation.CreateExpectedNotDetectedPayload(replayed, scene),
                _ => null
            };
            PresentationLayerPayloadV1? payload;
            if (generated is not null)
            {
                payload = CenteredViewLayerProducer.MapPayload(generated, replayed.AssociationIdentitySha256,
                    view.Base.Definition.Preview.Transform, registration: null, contributor: false, isReference: true);
            }
            else
            {
                // The other groups are source layers outside this association replay.
                var retained = await persistence.ReadCenteredViewParentAsync(captureId, layer.SourceProduct.ArtifactId, token)
                    .ConfigureAwait(false);
                payload = PresentationLayerPayloadJson.Parse(retained.Payload).Payload;
            }
            Assert.IsNotNull(payload);
            Assert.AreEqual(layer.SourceProduct.ProductIdentitySha256, payload.ContentIdentitySha256, layer.LayerKind);
            payloads.Add(payload);
        }
        var rendered = CameraAgentLayeredPresentationService.Render(captureId, manifest, payloads, view.Base.Definition.Preview.PayloadSha256);
        Assert.AreEqual(CameraAgentLayeredPresentationStatus.Found, rendered.Status, rendered.Reason);
        Assert.IsNotNull(rendered.Presentation);
        Assert.AreEqual(originalPresentation.PresentationIdentitySha256, rendered.Presentation.PresentationIdentitySha256);
        CollectionAssert.AreEqual(originalPresentation.Svg.ToArray(), rendered.Presentation.Svg.ToArray());
    }
}
