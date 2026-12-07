using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Imaging;

namespace HVO.SkyMonitor.CameraAgent.Common.RawIngress;

internal static class RawCaptureDescriptorFactory
{
    private static readonly JsonElement NoneOptions = JsonSerializer.SerializeToElement(new { mode = "none" });
    private static readonly RecipeIdentityDescriptor RawRecipe = RecipeIdentityDescriptor.Create(
        "capture-raw",
        "1.0.0",
        "raw-ingress-v1",
        JsonSerializer.SerializeToElement(new { normalization = "module-native-immutable" }));

    internal static (Guid CaptureId, Guid ArtifactId) CreateStableIds(
        CameraModuleConfig configuration,
        CaptureLoopSubmission submission,
        long writerGeneration = 1)
    {
        var frame = submission.Result.Frame ?? throw new ArgumentException("A raw frame is required.", nameof(submission));
        var key = string.Join('\n',
            configuration.AgentId,
            submission.Request.RequestedStartUtc.ToUniversalTime().ToString("O"),
            frame.TimestampUtc.ToUniversalTime().ToString("O"),
            frame.Metadata.SourceId);
        if (configuration.CenteredExposure is { } centered)
        {
            key = string.Join('\n', CenteredExposureProfile.CurrentExecutionVersion, centered.CameraId, key);
        }
        if (writerGeneration > 1)
            key = string.Join('\n', writerGeneration.ToString(CultureInfo.InvariantCulture), key);
        var captureId = CreateStableGuid("capture", key);
        return (captureId, CreateRawArtifactId(captureId));
    }

    internal static Guid CreateRawArtifactId(Guid captureId) => CreateStableGuid("raw-artifact", captureId.ToString("N"));

    internal static DateTimeOffset ResolveExposureStartedUtc(CaptureLoopSubmission submission, CameraFrame frame)
        => ToMilliseconds(submission.Result.AcquisitionTiming?.ExposureStartedUtc ?? frame.TimestampUtc);

    internal static ReconstructionDescriptor Create(
        CameraModuleConfig configuration,
        CaptureLoopSubmission submission,
        RawCaptureIdentity identity,
        string payloadSha256,
        DateTimeOffset durableIngressUtc,
        CapturePipelineConfig? boundPipeline = null)
    {
        var frame = submission.Result.Frame ?? throw new ArgumentException("A raw frame is required.", nameof(submission));
        var timing = ResolveTiming(submission, frame, durableIngressUtc);
        _ = configuration.ResolveObservatory(timing.ExposureStartedUtc);
        ValidateScheduleEvidence(configuration,
            submission.CenteredAcquisition?.ScheduleAdmission ?? submission.CycleEvidence?.ScheduleAdmission);
        var requestedSetpoint = submission.Request.RequestedSetpoint;
        var rigElement = CaptureContractJson.SerializeToElement(configuration.Rig);
        var effectiveProcessing = boundPipeline is null ? configuration : configuration with { Pipeline = boundPipeline };
        var processingSteps = effectiveProcessing.Pipeline.Steps;
        var processingProfile = CreateProcessingProfile(effectiveProcessing);
        var calibrationSteps = processingSteps
            .Where(static step => step.Type.Contains("Calibration", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var calibrationElement = calibrationSteps.Length == 0
            ? NoneOptions
            : JsonSerializer.SerializeToElement(calibrationSteps);
        var rigHash = CameraRigProfileIdentity.ComputeSha256(configuration.Rig);
        var layout = ResolveLayout(configuration, frame);

        var syntheticCalibrationIdentity = ResolveIdentity(frame, "syntheticCalibrationModelSha256");
        var syntheticCalibrationSchema = ResolveText(frame, "syntheticCalibrationSchema");
        var virtualCalibrationIdentity = ResolveRequiredIdentity(frame, "virtualCalibrationModelSha256");
        var virtualCalibrationSchema = ResolveText(frame, "virtualCalibrationSchema");
        var virtualCalibrationAlgorithm = ResolveText(frame, "virtualCalibrationAlgorithm");
        if (syntheticCalibrationIdentity is not null && virtualCalibrationIdentity is not null)
        {
            throw new InvalidDataException("A raw frame cannot declare multiple calibration corruption models.");
        }
        if (HasMetadata(
                frame,
                "virtualCalibrationModelSha256",
                "virtualCalibrationSchema",
                "virtualCalibrationAlgorithm") &&
            (virtualCalibrationIdentity is null || virtualCalibrationSchema is null ||
             !string.Equals(
                 virtualCalibrationAlgorithm,
                 VirtualCalibrationSourceGenerator.LightCorruptionAlgorithmVersion,
                 StringComparison.Ordinal)))
        {
            throw new InvalidDataException(
                "Virtual calibration metadata requires an identity, schema, and supported light algorithm.");
        }
        var calibrationProfile = virtualCalibrationIdentity is not null
            ? new ProfileIdentityDescriptor(
                "virtual-calibration-source-model",
                virtualCalibrationSchema ?? throw new InvalidDataException(
                    "Virtual calibration model metadata requires a schema version."),
                virtualCalibrationIdentity)
            : syntheticCalibrationIdentity is null
            ? Profile(
                calibrationSteps.Length == 0 ? "calibration" : "configured-calibration",
                calibrationSteps.Length == 0 ? "none-v1" : "configured-v1",
                calibrationElement)
            : new ProfileIdentityDescriptor(
                "synthetic-calibration-model",
                syntheticCalibrationSchema ?? "unknown",
                syntheticCalibrationIdentity);

        return new ReconstructionDescriptor(
            new CaptureIdentityDescriptor(identity.AgentId, $"rig-{rigHash[..16].ToUpperInvariant()}", identity.CaptureSequence, identity.CaptureId),
            timing,
            new CaptureControlDescriptor(
                requestedSetpoint?.Exposure ?? frame.Metadata.Exposure,
                frame.Metadata.Exposure,
                requestedSetpoint?.Gain ?? frame.Metadata.Gain,
                frame.Metadata.Gain,
                null,
                frame.Metadata.Offset,
                configuration.Rig.ControlPolicy?.Temperature.TargetC,
                double.IsFinite(frame.Metadata.TemperatureC) ? frame.Metadata.TemperatureC : null),
            new CaptureProfileSet(
                Profile("rig", configuration.Rig.ProfileVersion, rigElement),
                calibrationProfile,
                Profile("mask", "none-v1", NoneOptions),
                new ProfileIdentityDescriptor(
                    configuration.Rig.Sensor.Name,
                    configuration.Rig.Sensor.SensorRecipeVersion,
                    SensorProfileIdentity.ComputeSha256(configuration.Rig.Sensor)),
                processingProfile),
            layout,
            new ArtifactDescriptor(
                identity.ArtifactId,
                FrameArtifactRole.Raw,
                frame.Metadata.SourceId ?? configuration.ModuleType,
                "source",
                timing.ReadoutCompletedUtc,
                [],
                RawRecipe,
                MediaTypeFor(frame.PixelFormat),
                payloadSha256))
        {
            CycleEvidence = NormalizeEvidence(submission.CycleEvidence),
            CenteredAcquisition = configuration.CenteredExposure is null ? null : CreateCenteredAcquisition(configuration, submission),
            Location = configuration.DeploymentLocation?.ToProvenance()
        };
    }

    private static CenteredCaptureAcquisitionEvidence CreateCenteredAcquisition(
        CameraModuleConfig configuration, CaptureLoopSubmission submission)
    {
        var acquisition = submission.CenteredAcquisition ?? new(
            configuration.Rig.Pipeline.CadenceMode, submission.EffectiveInterval,
            submission.CaptureStartedUtc, submission.LoopDuration, null, false, null, null);
        return acquisition with
        {
            ModuleCallStartedUtc = acquisition.ModuleCallStartedUtc.ToUniversalTime(),
            Module = new(submission.Request.Mode, submission.Request.TargetInterval, submission.Result.Mode,
                submission.Result.NextSetpoint, submission.Result.ProcessingLatency, submission.Result.RequiresImmediateUpload)
            {
                RequestedSetpoint = submission.Request.RequestedSetpoint
            }
        };
    }

    private static void ValidateScheduleEvidence(
        CameraModuleConfig configuration,
        CaptureScheduleAdmissionEvidence? evidence)
    {
        if (evidence is null)
        {
            return;
        }
        var schedule = configuration.Schedule ?? throw new InvalidDataException(
            "Schedule admission evidence requires an effective local schedule.");
        var profileSha256 = LocalCaptureProfileContract.ComputeEffectiveSha256(configuration);
        var scheduleSha256 = CaptureScheduleContract.ComputeSha256(schedule);
        if (!string.Equals(evidence.LocalProfileSha256, profileSha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(evidence.ScheduleRevisionSha256, scheduleSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Schedule admission evidence does not match the effective local profile.");
        }
    }

    private static CaptureTimingDescriptor ResolveTiming(
        CaptureLoopSubmission submission,
        CameraFrame frame,
        DateTimeOffset durableIngressUtc)
    {
        var reported = submission.Result.AcquisitionTiming;
        var reportedExposureStarted = reported?.ExposureStartedUtc ?? frame.TimestampUtc;
        var reportedExposureEnded = reported?.ExposureEndedUtc ?? reportedExposureStarted.Add(frame.Metadata.Exposure);
        var exposureStarted = ToMilliseconds(reportedExposureStarted);
        var exposureEnded = ToMilliseconds(reportedExposureEnded);
        var readoutCompleted = ToMilliseconds(reported?.ReadoutCompletedUtc ?? reportedExposureEnded);
        var requested = ToMilliseconds(submission.Request.RequestedStartUtc);
        durableIngressUtc = ToMilliseconds(durableIngressUtc);
        if (exposureStarted > exposureEnded || exposureEnded > readoutCompleted || readoutCompleted > durableIngressUtc)
        {
            throw new InvalidOperationException("Camera module acquisition timing is not ordered before durable ingress.");
        }
        var timing = new CaptureTimingDescriptor(requested, exposureStarted, exposureEnded, readoutCompleted, durableIngressUtc)
        {
            SetpointAppliedUtc = reported?.SetpointAppliedUtc is { } applied ? ToMilliseconds(applied) : null
        };
        return frame.Metadata.TimingProvenance is { } provenance && provenance.IsValidFor(timing)
            ? timing with { Provenance = provenance }
            : timing;
    }

    private static CaptureCycleEvidence? NormalizeEvidence(CaptureCycleEvidence? evidence)
    {
        if (evidence is null)
        {
            return null;
        }
        var metering = evidence.Metering is null
            ? null
            : evidence.Metering with
            {
                StartedUtc = ToMilliseconds(evidence.Metering.StartedUtc),
                CompletedUtc = ToMilliseconds(evidence.Metering.CompletedUtc)
            };
        var scheduleAdmission = evidence.ScheduleAdmission is null
            ? null
            : evidence.ScheduleAdmission with
            {
                ScheduleRevisionSha256 = evidence.ScheduleAdmission.ScheduleRevisionSha256.ToUpperInvariant(),
                LocalProfileSha256 = evidence.ScheduleAdmission.LocalProfileSha256.ToUpperInvariant(),
                ExpansionSha256 = evidence.ScheduleAdmission.ExpansionSha256.ToUpperInvariant(),
                TimeZoneRuleSha256 = evidence.ScheduleAdmission.TimeZoneRuleSha256.ToUpperInvariant(),
                DecisionUtc = ToMilliseconds(evidence.ScheduleAdmission.DecisionUtc),
                EffectiveStartUtc = ToMilliseconds(evidence.ScheduleAdmission.EffectiveStartUtc),
                EffectiveEndUtc = ToMilliseconds(evidence.ScheduleAdmission.EffectiveEndUtc)
            };
        return evidence with
        {
            ModuleCallStartedUtc = ToMilliseconds(evidence.ModuleCallStartedUtc),
            Metering = metering,
            Decision = evidence.Decision with
            {
                StartedUtc = ToMilliseconds(evidence.Decision.StartedUtc),
                CompletedUtc = ToMilliseconds(evidence.Decision.CompletedUtc),
                SetpointAppliedUtc = evidence.Decision.SetpointAppliedUtc is { } applied
                    ? ToMilliseconds(applied)
                    : null
            },
            IngressHandoffStartedUtc = ToMilliseconds(evidence.IngressHandoffStartedUtc),
            ScheduleAdmission = scheduleAdmission
        };
    }

    private static DateTimeOffset ToMilliseconds(DateTimeOffset value)
        => DateTimeOffset.FromUnixTimeMilliseconds(value.ToUniversalTime().ToUnixTimeMilliseconds());

    private static ProfileIdentityDescriptor Profile(string name, string version, JsonElement value)
        => new(name, version, CaptureContractJson.ComputeCanonicalJsonSha256(value));

    internal static ProfileIdentityDescriptor CreateProcessingProfile(CameraModuleConfig configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var steps = configuration.Pipeline.Steps;
        var explicitPipeline = configuration.Pipeline.SchemaVersion == CapturePipelineSchemaVersions.ExplicitV2;
        var element = explicitPipeline
            ? CaptureContractJson.SerializeToElement(new
            {
                schemaVersion = CapturePipelineSchemaVersions.ExplicitV2,
                // The bound revision's policy is part of the retained processing identity.
                dependencyPolicy = configuration.Pipeline.DependencyPolicy,
                steps
            })
            : JsonSerializer.SerializeToElement(steps);
        return Profile(
            "processing",
            explicitPipeline ? CapturePipelineSchemaVersions.ExplicitV2 : "configured-v1",
            element);
    }

    private static Guid CreateStableGuid(string domain, string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(domain, "\0", value)));
        bytes[7] = (byte)((bytes[7] & 0x0f) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3f) | 0x80);
        return new Guid(bytes.AsSpan(0, 16));
    }

    private static int GetPackedStride(int width, CameraPixelFormat pixelFormat)
        => checked(width * (pixelFormat switch
        {
            CameraPixelFormat.Mono8 or CameraPixelFormat.BayerRggb8 => 1,
            CameraPixelFormat.Mono16 or CameraPixelFormat.BayerRggb16 => 2,
            CameraPixelFormat.Rgb24 => 3,
            _ => throw new ArgumentOutOfRangeException(nameof(pixelFormat))
        }));

    private static FrameLayoutDescriptor ResolveLayout(CameraModuleConfig configuration, CameraFrame frame)
    {
        if (frame.Layout is { } authoritative)
        {
            var effectiveStride = frame.StrideBytes ?? authoritative.StrideBytes;
            if (authoritative.Width != frame.Width || authoritative.Height != frame.Height ||
                authoritative.PixelFormat != frame.PixelFormat || authoritative.StrideBytes != effectiveStride ||
                authoritative.ByteLength != frame.PixelData.Length)
            {
                throw new InvalidOperationException("Camera frame fields do not match its authoritative layout.");
            }
            var validation = authoritative.Validate();
            if (!validation.IsValid)
            {
                throw new InvalidOperationException(
                    $"Camera frame authoritative layout is invalid ({validation.ReasonCode}).");
            }
            return authoritative;
        }

        var stride = frame.StrideBytes ?? GetPackedStride(frame.Width, frame.PixelFormat);
        var (byteOrder, sampleDepth, containerDepth, cfa) = LayoutFacts(
            frame.PixelFormat,
            configuration.Rig.Sensor.ByteOrder);
        return new FrameLayoutDescriptor(
            frame.Width,
            frame.Height,
            stride,
            frame.PixelFormat,
            byteOrder,
            sampleDepth,
            containerDepth,
            FrameSamplePacking.ByteAligned,
            cfa,
            ResolveLevel(frame, "blackLevelAdu"),
            ResolveLevel(frame, "whiteLevelAdu"),
            frame.PixelData.Length);
    }

    private static (FrameByteOrder, int, int, ColorFilterArrayPattern) LayoutFacts(
        CameraPixelFormat pixelFormat,
        SampleByteOrder configuredByteOrder)
        => pixelFormat switch
        {
            CameraPixelFormat.Mono8 => (FrameByteOrder.NotApplicable, 8, 8, ColorFilterArrayPattern.None),
            CameraPixelFormat.BayerRggb8 => (FrameByteOrder.NotApplicable, 8, 8, ColorFilterArrayPattern.Rggb),
            CameraPixelFormat.Mono16 => (ToFrameByteOrder(configuredByteOrder), 16, 16, ColorFilterArrayPattern.None),
            CameraPixelFormat.Rgb24 => (FrameByteOrder.NotApplicable, 8, 8, ColorFilterArrayPattern.None),
            CameraPixelFormat.BayerRggb16 => (ToFrameByteOrder(configuredByteOrder), 16, 16, ColorFilterArrayPattern.Rggb),
            _ => throw new ArgumentOutOfRangeException(nameof(pixelFormat))
        };

    private static FrameByteOrder ToFrameByteOrder(SampleByteOrder byteOrder) => byteOrder switch
    {
        SampleByteOrder.LittleEndian => FrameByteOrder.LittleEndian,
        SampleByteOrder.BigEndian => FrameByteOrder.BigEndian,
        _ => throw new ArgumentOutOfRangeException(nameof(byteOrder))
    };

    private static double? ResolveLevel(CameraFrame frame, string key)
        => frame.Metadata.Extra is not null && frame.Metadata.Extra.TryGetValue(key, out var value) &&
           double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;

    private static string? ResolveText(CameraFrame frame, string key)
        => frame.Metadata.Extra is not null && frame.Metadata.Extra.TryGetValue(key, out var value) &&
           !string.IsNullOrWhiteSpace(value)
             ? value
             : null;

    private static bool HasMetadata(CameraFrame frame, params string[] keys)
        => frame.Metadata.Extra is not null && keys.Any(frame.Metadata.Extra.ContainsKey);

    private static string? ResolveIdentity(CameraFrame frame, string key)
    {
        var value = ResolveText(frame, key);
        return value is { Length: 64 } && value.All(Uri.IsHexDigit) ? value.ToUpperInvariant() : null;
    }

    private static string? ResolveRequiredIdentity(CameraFrame frame, string key)
    {
        var value = ResolveText(frame, key);
        if (value is null)
        {
            return null;
        }
        if (value.Length != 64 || value.Any(static character => !Uri.IsHexDigit(character)))
        {
            throw new InvalidDataException($"Raw frame metadata '{key}' is not a SHA-256 identity.");
        }
        return value.ToUpperInvariant();
    }

    private static string MediaTypeFor(CameraPixelFormat pixelFormat) => pixelFormat switch
    {
        CameraPixelFormat.Mono8 => "application/x-skymonitor-mono8",
        CameraPixelFormat.Mono16 => "application/x-skymonitor-mono16",
        CameraPixelFormat.Rgb24 => "application/x-skymonitor-rgb24",
        CameraPixelFormat.BayerRggb16 => "application/x-skymonitor-bayer-rggb16",
        CameraPixelFormat.BayerRggb8 => "application/x-skymonitor-bayer-rggb8",
        _ => "application/octet-stream"
    };
}
