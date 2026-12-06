using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.Astronomy.SmallBodies;
using HVO.SkyMonitor.CameraAgent.Common.DeploymentLocation;
using HVO.SkyMonitor.CameraAgent.Common.Modules.VirtualSky;
using HVO.SkyMonitor.CameraAgent.Common.SmallBodies;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;
using Microsoft.Extensions.Options;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

/// <summary>An explicit post-admission, metadata-only overlay. The live branch reads only verified in-memory inputs.</summary>
internal sealed class CaptureSmallBodyLayerProcessingStep(
    CaptureProcessingStepMetadata metadata, CaptureSmallBodyLayerOptions options,
    IOptions<SmallBodyOptions> settings, SmallBodyRefreshService refresh,
    ISmallBodySnapshotReader snapshots, ISmallBodyTimeDataResolver timeData, IDeploymentLocationStore locations)
    : ConfigurableCaptureProcessingStep<CaptureSmallBodyLayerOptions>(metadata, options), ICaptureProcessingGraphStep,
      IMultiOutputCaptureProcessingGraphStep, IFrozenAuxiliaryInputCaptureProcessingStep, IDescriptorOnlyCaptureProcessingStep
{
    public bool Enabled => true;
    public string RecipeName => PresentationProcessingProducts.LayerRecipeName;
    public string OutputVariant => Options.OutputVariant;
    public FrameArtifactRole OutputRole => FrameArtifactRole.Metadata;
    public string? OutputSchemaVersion => PresentationLayerPayloadV1.CurrentSchemaVersion;
    public string? OutputMediaType => PresentationLayerPayloadJson.MediaType;
    public string? SharedStepVersion => PredictedSmallBodyLayer.ProducerVersion;
    public ProcessingOperationKind? SharedOperationKind => ProcessingOperationKind.Transform;
    public IReadOnlySet<FrameArtifactRole> AcceptedInputRoles { get; } = new HashSet<FrameArtifactRole> { FrameArtifactRole.Raw };
    public IReadOnlyList<CaptureProcessingOutputDescriptor> Outputs =>
    [
        new(OutputRole, OutputVariant, RecipeName, OutputSchemaVersion,
            new(RecipeName, "1.0.0", PredictedSmallBodyLayer.ProducerVersion, ProcessingOperationKind.Transform), MediaType: OutputMediaType),
        new(OutputRole, OutputVariant + "-evidence", PredictedSmallBodyLayer.EvidenceRecipe, PredictedSmallBodyLayer.EvidenceSchema,
            new(PredictedSmallBodyLayer.EvidenceRecipe, "1.0.0", PredictedSmallBodyLayer.ProducerVersion, ProcessingOperationKind.Transform),
            MediaType: PredictedSmallBodyLayer.EvidenceMediaType)
    ];

    public override ValueTask ProcessAsync(CaptureProcessingContext context, CancellationToken cancellationToken)
        => ProcessAsync(new CaptureDescriptorProcessingContext(context), cancellationToken);

    public async ValueTask ProcessAsync(CaptureDescriptorProcessingContext context, CancellationToken cancellationToken)
    {
        if (context.ReconstructionDescriptor is not { } descriptor)
        {
            context.AddProcessingOutcome(ProcessingOutcome.Skipped("small-body.capture-descriptor-unavailable"));
            return;
        }

        var descriptorHash = CaptureContractJson.ComputeDescriptorSha256(descriptor);
        var exposure = ResolveExposure(context, descriptor);
        SmallBodyLayerEvidence evidence;
        if (context.IsReplayExecution)
        {
            var frozen = context.FrozenAuxiliaryInputs.SingleOrDefault(static artifact =>
                artifact.SchemaVersion == PredictedSmallBodyLayer.EvidenceSchema);
            if (frozen is null || context.FrozenAuxiliaryInputFailure is not null)
            {
                context.AddProcessingOutcome(ProcessingOutcome.TerminalFailure("small-body.retained-evidence-unavailable"));
                return;
            }
            try
            {
                evidence = PredictedSmallBodyLayer.ReadEvidence(frozen.Payload.Span);
            }
            catch (InvalidDataException)
            {
                context.AddProcessingOutcome(ProcessingOutcome.TerminalFailure("small-body.retained-evidence-invalid"));
                return;
            }
            if (evidence.Exposure != exposure)
            {
                context.AddProcessingOutcome(ProcessingOutcome.TerminalFailure("small-body.retained-exposure-mismatch"));
                return;
            }
        }
        else
        {
            evidence = await EvaluateAsync(context.Config, descriptor, descriptorHash, exposure, cancellationToken).ConfigureAwait(false);
        }

        var raw = new ProcessingArtifact(descriptor.Artifact.ArtifactId, FrameArtifactRole.Raw, descriptor.Artifact.Variant,
            ProcessingIdentity.CreateRecipeIdentity(descriptor.Artifact.Recipe).IdentitySha256,
            descriptor.Artifact.MediaType, descriptor.Layout, ReadOnlyMemory<byte>.Empty, descriptor.Artifact.CreatedUtc,
            descriptor.Controls.EffectiveExposure, CameraAgentRecipeExecutionAdapter.CreateCompatibility(descriptor),
            CaptureSequence: descriptor.Capture.CaptureSequence, ObservationStartedUtc: descriptor.Timing.ExposureStartedUtc,
            ObservationEndedUtc: descriptor.Timing.ExposureEndedUtc)
        {
            CaptureId = descriptor.Capture.CaptureId,
            DescriptorIdentitySha256 = descriptorHash
        };
        var facts = PredictedSmallBodyLayer.CreateEvidence(evidence, Options.OutputVariant + "-evidence", raw);
        context.RecordCanonicalInput("small-body-evidence", PredictedSmallBodyLayer.EvidenceSchema, facts.ContentIdentitySha256!);
        var payload = PredictedSmallBodyLayer.CreatePayload(evidence, facts.ContentIdentitySha256!,
            descriptor.Layout.Width, descriptor.Layout.Height);
        var source = raw with
        {
            ArtifactId = ProcessingIdentity.CreateArtifactId(facts.OutputIdentitySha256),
            Role = facts.Role,
            Variant = facts.Variant,
            RecipeIdentitySha256 = facts.Recipe.IdentitySha256,
            MediaType = facts.MediaType,
            Layout = null,
            Payload = facts.Payload,
            ProductKind = facts.Kind,
            SchemaVersion = facts.SchemaVersion,
            ContentIdentitySha256 = facts.ContentIdentitySha256,
            SourceArtifactIds = facts.SourceArtifactIds,
            DescriptorIdentitySha256 = null,
            RecipeDescriptor = facts.Recipe.Descriptor
        };
        context.RegisterMetadataProducts(facts, PresentationProcessingProducts.CreateLayerProduct(payload,
            OutputVariant, [source], PredictedSmallBodyLayer.ProducerVersion));
    }

    private static OrbitalUtcInterval ResolveExposure(CaptureDescriptorProcessingContext context, ReconstructionDescriptor descriptor)
    {
        var scene = context.SceneProvenance;
        var shutter = scene?.VirtualExposure is { } retained && retained.MatchesObservedShutter(descriptor) ? retained : null;
        return CaptureOrbitalPredictionInput.BindTiming(descriptor, shutter).Exposure;
    }

    internal async ValueTask<SmallBodyLayerEvidence> EvaluateAsync(CameraModuleConfig configuration, ReconstructionDescriptor descriptor,
        string descriptorHash, OrbitalUtcInterval exposure, CancellationToken cancellationToken)
    {
        var watchlist = refresh.CurrentWatchlist;
        if (!settings.Value.Enabled || watchlist.Count == 0)
            return Unavailable(SmallBodyLayerState.Disabled);

        var rig = configuration.Rig;
        var geometry = RigProjectionContextFactory.Create(rig);
        if (geometry.WidthPixels != descriptor.Layout.Width || geometry.HeightPixels != descriptor.Layout.Height ||
            descriptor.Profiles.Rig.Sha256 != CameraRigProfileIdentity.ComputeSha256(rig))
            return Unavailable(SmallBodyLayerState.GeometryUnavailable);

        var site = configuration.DeploymentLocation;
        if (configuration.DeploymentLocationRedacted && descriptor.Location is { } provenance)
        {
            // The durable lane retains provenance while coordinates stay in protected location history.
            try { site = locations.Resolve(provenance, exposure.StartUtc); }
            catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException)
            {
                return Unavailable(SmallBodyLayerState.ObserverMismatch);
            }
        }
        if (site is null || descriptor.Location != site.ToProvenance() || !site.IsEffectiveAt(exposure.StartUtc) ||
            SmallBodyOptions.Bind(site) is not { } observer)
            return Unavailable(SmallBodyLayerState.ObserverMismatch);
        var read = await snapshots.ReadCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (read.Snapshot is not { } snapshot || snapshot.Manifest.RetrievedUtc > descriptor.Timing.DurableIngressUtc)
            return Unavailable(SmallBodyLayerState.SnapshotUnavailable);
        if (snapshot.Manifest.ObserverBinding != observer)
            return Unavailable(SmallBodyLayerState.ObserverMismatch);
        var duration = exposure.EndUtc - exposure.StartUtc;
        var midpoint = exposure.StartUtc + TimeSpan.FromTicks(duration.Ticks / 2);
        // Sparse samples are appropriate for short trails. Longer exposures retain a midpoint position.
        var sampleWindow = duration <= TimeSpan.FromMinutes(10) ? exposure : new OrbitalUtcInterval(midpoint, midpoint);
        if (timeData.GetCached(sampleWindow) is not { } bundle)
            return Unavailable(SmallBodyLayerState.TimeDataUnavailable);
        try
        {
            bundle.Data.ValidatePropagationInterval(midpoint, sampleWindow);
        }
        catch (ArgumentException)
        {
            return Unavailable(SmallBodyLayerState.TimeDataUnavailable);
        }

        var horizon = rig.HorizonObstruction is { } profile
            ? new HorizonObstructionEvaluator(profile, rig, observer.ToObserverLocation(), site.ToProvenance()) : null;
        var projector = SmallBodyImageProjection.Configured(rig);
        var samples = new[] { sampleWindow.StartUtc, midpoint, sampleWindow.EndUtc }.Distinct().ToArray();
        var tracks = ImmutableArray.CreateBuilder<SmallBodyLayerTrack>(watchlist.Count);
        foreach (var body in watchlist)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var points = ImmutableArray.CreateBuilder<SmallBodyLayerPoint>(samples.Length);
            SmallBodyPositionProduct? previous = null;
            foreach (var utc in samples)
            {
                var evaluated = SmallBodyPositionEvaluator.Evaluate(snapshot, new(body.SpkId, observer, utc,
                    descriptor.Timing.DurableIngressUtc, settings.Value.MaximumFreshAge, SmallBodyPredictionUse.Planning,
                    bundle, projector, horizon));
                var position = evaluated.Position;
                var join = Eligible(previous) && Eligible(position) &&
                    (horizon is null || horizon.IsSegmentClear(previous!.GeometricDirection, position!.GeometricDirection));
                points.Add(new(utc, position, evaluated.Reason, join));
                previous = position;
            }
            tracks.Add(new(body.SpkId, points.MoveToImmutable()));
        }
        return new(descriptorHash, exposure, snapshot.Manifest.ManifestSha256, SmallBodyLayerState.Evaluated, tracks.MoveToImmutable());

        SmallBodyLayerEvidence Unavailable(SmallBodyLayerState state) => new(descriptorHash, exposure, null, state, []);
        static bool Eligible(SmallBodyPositionProduct? point) =>
            point is { Pixel: not null, LabelDisposition: not SmallBodyLabelDisposition.Withheld };
    }
}

public sealed class CaptureSmallBodyLayerOptions
{
    [Required, MinLength(1), MaxLength(96)]
    public string OutputVariant { get; init; } = "capture-small-bodies-v1";
}
