namespace HVO.SkyMonitor.CameraAgent.Common.Capture.Processing;

internal enum CaptureProcessingFaultPoint
{
    AfterSchemaTransactionBegan,
    BeforeSchemaCommit,
    BeforeReadIndexCreation,
    BeforeNodeExecution,
    AfterOutputsPublishedBeforeNodeCommit,
    BeforeCenteredWindowCloseCommit,
    AfterAstrometrySeedRowMaterialized,
    BeforeAstrometrySeedPublished,
    AfterAstrometryAssessmentLookup,
    AfterArchiveCopyStaged,
    AfterArchiveCopyCommittedBeforeReceipt,
    BeforeDatabaseValidation,
    AfterCenteredViewPruneBatchCommit,
    BeforePresentationComposition,
    BeforePresentationPublicationLease
}

internal interface ICaptureProcessingFaultInjector
{
    void Inject(CaptureProcessingFaultPoint point, string nodeId);
}

internal sealed class NullCaptureProcessingFaultInjector : ICaptureProcessingFaultInjector
{
    internal static NullCaptureProcessingFaultInjector Instance { get; } = new();

    public void Inject(CaptureProcessingFaultPoint point, string nodeId)
    {
    }
}
