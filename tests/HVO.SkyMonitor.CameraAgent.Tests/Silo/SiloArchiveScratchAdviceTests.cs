using System.IO.Pipes;
using HVO.SkyMonitor.CameraAgent.Common.Silo;
using Microsoft.Win32.SafeHandles;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
public sealed class SiloArchiveScratchAdviceTests
{
    [TestMethod]
    public void AdviceIsOptionalOnInvalidDescriptorsAndDescriptorsThatRejectIt()
    {
        using var invalid = new SafeFileHandle(new IntPtr(-1), ownsHandle: false);
        SiloArchiveScratchAdvice.PrepareForRead(invalid);

        using var pipe = new AnonymousPipeServerStream(PipeDirection.Out);
        using var pipeHandle = new SafeFileHandle(pipe.SafePipeHandle.DangerousGetHandle(), ownsHandle: false);
        SiloArchiveScratchAdvice.PrepareForRead(pipeHandle);
        Assert.IsTrue(pipe.CanWrite);
    }
}
