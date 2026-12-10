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
    [DataRow(SiloArchiveScratchAdvice.Sequential)]
    [DataRow(SiloArchiveScratchAdvice.WillNeed)]
    public void LinuxAcceptsArchiveScratchReadAdvice(int advice)
    {
        if (!OperatingSystem.IsLinux() || !Environment.Is64BitProcess)
            return;

        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        using var handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.DeleteOnClose);

        Assert.AreEqual(0, SiloArchiveScratchAdvice.Advise(handle, 0, 0, advice));
    }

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
