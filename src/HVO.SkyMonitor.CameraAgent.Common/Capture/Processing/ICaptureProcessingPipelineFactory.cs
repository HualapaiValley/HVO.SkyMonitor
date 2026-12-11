using System.Collections.Generic;
using HVO.SkyMonitor.AgentCore;

namespace HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

public interface ICaptureProcessingPipelineFactory
{
    IReadOnlyList<string> StableStepAliases => [];

    CaptureProcessingGraph CreateGraph(CameraModuleConfig config);

    void SetFilePipeline(CapturePipelineConfig pipeline) { }

    internal void RecordStartupPresentationOmissions(CaptureProcessingGraph graph) { }

    /// <summary>Loads the startup file profile with authored validation and retired-node omission.</summary>
    CaptureProcessingGraph CreateBootstrapGraph(CameraModuleConfig config) => CreateGraph(config);

    /// <summary>Restores an already committed active profile under the current acquisition policy.</summary>
    CaptureProcessingGraph CreateActiveProfileGraph(CameraModuleConfig config) => CreateGraph(config);

    /// <summary>Restores a frozen graph for retained evidence without applying new-acquisition configuration policy.</summary>
    CaptureProcessingGraph CreateRetainedGraph(CameraModuleConfig config) => CreateGraph(config);

    CaptureProcessingGraph CreateGraph(
        CameraModuleConfig config,
        string definitionName,
        string definitionRevision)
        => CreateGraph(config);

    CaptureProcessingPlanPreview PreviewPlan(CameraModuleConfig config);

    /// <summary>Previews a schedule draft with retired-node omission for steps carried forward from its basis.</summary>
    CaptureProcessingPlanPreview PreviewConfiguredPlan(CameraModuleConfig config, IReadOnlyList<CaptureProcessingStepConfig> basisSteps)
        => PreviewPlan(config);

    CaptureProcessingPlanPreview PreviewActiveProfilePlan(CameraModuleConfig config) => PreviewRetainedPlan(config);

    /// <summary>Compiles a saved graph revision preview under retained-capture compatibility without relaxing proposal validation.</summary>
    CaptureProcessingPlanPreview PreviewRetainedPlan(CameraModuleConfig config) => PreviewPlan(config);
}

internal enum CaptureProcessingGraphCompilation
{
    Proposal,
    ConfiguredBootstrap,
    ActiveProfile,
    RetainedCapture
}
