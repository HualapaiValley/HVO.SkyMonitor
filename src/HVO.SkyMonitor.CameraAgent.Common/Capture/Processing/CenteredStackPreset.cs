using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.Imaging;
using HVO.SkyMonitor.Processing;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

/// <summary>Bind the installed catalog once, before the configured graph and acquisition run are frozen.</summary>
internal static class CenteredStackPreset
{
    internal const double CatalogMagnitude = 5;
    private static readonly CaptureProcessingPublicationPolicy Durable = new(CaptureProcessingPersistenceMode.DurableLocal);

    internal static async ValueTask<CameraModuleConfig> BindAsync(
        CameraModuleConfig configuration, IAstrometricCatalogSource? catalog, CancellationToken cancellationToken)
    {
        ValidateReadout(configuration);

        var steps = configuration.Pipeline.Steps.ToList();
        bool HasStep(string alias) => steps.Any(step => string.Equals(step.Type, alias, StringComparison.OrdinalIgnoreCase));

        if (HasStep("RollingCombination") || HasStep("CombinedPreview"))
            throw new InvalidOperationException("Remove the trailing combination and preview before enabling registered stacking.");
        if (!HasStep("Calibration"))
            steps.Add(new("Calibration", "Calibration", DependsOn: ["$raw"], Required: false, Publication: Durable,
                Options: JsonSerializer.SerializeToElement(new { strategy = "None", outputVariant = "qualified-linear" })));

        // A standalone module document can have no pipeline at all (the physical samples).
        // Retain any configured storage policy, otherwise use the local Silo path.
        if (!HasStep("Storage"))
            steps.Add(new("Storage", "LocalStorage", 100, JsonSerializer.SerializeToElement(new { updateLatestFrame = true }), ["$raw"]));

        var data = await (catalog ?? throw new InvalidOperationException("Registered stacking requires an installed star catalog."))
            .ReadAsync(CatalogMagnitude, AstrometricCatalogData.MaximumEntries, cancellationToken).ConfigureAwait(false);
        if (!data.IsCompleteForRequestedMagnitude || data.Provenance is null || data.Stars.Count == 0 ||
            data.Stars.Count > AstrometricCatalogData.MaximumEntries || data.CompletenessMagnitudeLimit < CatalogMagnitude)
            throw new InvalidDataException("The installed catalog cannot supply the registered stack reference field.");

        // ExposureMeasurementGraphPlan supplies the fixed measurement and independent prediction.
        steps.Add(new("MeasuredStellarAssociations", "StackAssociations", DependsOn: ["$raw"],
            Required: false, Publication: Durable));
        steps.Add(new("MeasuredAstrometry", "StackAstrometry", DependsOn: ["StackAssociations"],
            Required: false, Publication: Durable, Options: JsonSerializer.SerializeToElement(new MeasuredAstrometryCaptureOptions
            {
                CaptureStride = 1,
                CatalogSelection = new(data.IdentitySha256, data.SelectionIdentitySha256, CatalogMagnitude),
                Recipe = new(new AstrometricSolverOptions(MaximumCatalogMagnitude: CatalogMagnitude))
            })));
        return configuration with { Pipeline = configuration.Pipeline with { Steps = steps.ToArray() } };
    }

    internal static MeasuredAstrometryCatalogSelection? ReadCatalogPin(IReadOnlyList<CaptureProcessingStepConfig> steps)
    {
        var step = steps.FirstOrDefault(static step => step.Enabled != false &&
            string.Equals(step.Id, "StackAstrometry", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(step.Type, MeasuredAstrometryCaptureProcessingStep.Alias, StringComparison.OrdinalIgnoreCase));
        return step is null ? null : ((ExposureAstrometryCaptureOptions)CaptureProcessingPipelineFactory.CreateOptionsInstance(
            step.Options, typeof(ExposureAstrometryCaptureOptions))).CatalogSelection;
    }

    internal static void ValidateReadout(CameraModuleConfig configuration)
    {
        if (configuration.ModuleType is not ("VirtualSky" or "ZwoAsi") ||
            configuration.Rig.Readout is not { } readout ||
            (long)configuration.Rig.Sensor.WidthPixels * configuration.Rig.Sensor.HeightPixels > LinearRegisteredMean.MaximumPixels ||
            !CenteredLinearQualification.TryResolveLevels(
                SensorReadoutResolver.Resolve(configuration.Rig.Sensor, readout).Layout, out _, out _, out _))
            throw new InvalidOperationException("The registered stack preset requires VirtualSky or ZwoAsi with a characterized linear 16-bit readout of at most 6,500,000 pixels.");
    }
}
