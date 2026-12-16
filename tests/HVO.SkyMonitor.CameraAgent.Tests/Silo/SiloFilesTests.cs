using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using HVO.SkyMonitor.CameraAgent.Common.Silo;

namespace HVO.SkyMonitor.CameraAgent.Tests.Silo;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Silo")]
public sealed class SiloFilesTests
{
    [TestMethod]
    [DataRow("symlink-main")]
    [DataRow("symlink-wal")]
    [DataRow("dangling")]
    [DataRow("hard-link")]
    [DataRow("directory")]
    [DataRow("fifo")]
    public void PhysicalFileValidationRefusesUnsafePaths(string kind)
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var main = Path.Combine(directory.FullName, "main.db");
            var target = Path.Combine(directory.FullName, "target");
            File.WriteAllBytes(target, [1]);
            switch (kind)
            {
                case "symlink-main":
                    File.CreateSymbolicLink(main, target);
                    break;
                case "symlink-wal":
                    File.WriteAllBytes(main, [1]);
                    File.CreateSymbolicLink(main + "-wal", target);
                    break;
                case "dangling":
                    File.CreateSymbolicLink(main, target + ".absent");
                    break;
                case "hard-link":
                    Assert.AreEqual(0, Link(target, main));
                    break;
                case "directory":
                    Directory.CreateDirectory(main);
                    break;
                case "fifo":
                    Assert.AreEqual(0, MakeFifo(main, 0x180)); // 0600
                    break;
            }

            var error = Assert.ThrowsExactly<IOException>(() => SiloFiles.Capture(main, main + "-wal"));
            StringAssert.Contains(error.Message, "regular physical files", StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void RegularFilesHaveAnIdentityAndMissingPathsDoNot()
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "main.db");
            Assert.IsNull(SiloFiles.Identity(path));
            File.WriteAllBytes(path, [1]);
            Assert.IsNotNull(SiloFiles.Identity(path));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void AnUnlinkedRegularInodeIsAbsent()
    {
        const ushort regularFile = 0x81a4;
        Assert.IsFalse(SiloFiles.IsLinkedRegularFile(regularFile, 0));
        Assert.IsTrue(SiloFiles.IsLinkedRegularFile(regularFile, 1));
    }

    [SuppressMessage("Interoperability", "SYSLIB1054", Justification = "Match the existing libc fixture boundary.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("libc", EntryPoint = "link", CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int Link(string path, string link);

    [SuppressMessage("Interoperability", "SYSLIB1054", Justification = "Match the existing libc fixture boundary.")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("libc", EntryPoint = "mkfifo", CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int MakeFifo(string path, uint mode);
}
