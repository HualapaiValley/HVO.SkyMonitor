using System.Diagnostics.CodeAnalysis;
using System.Text;
using HVO.SkyMonitor.CameraAgent.AcceptanceTests.Infrastructure;

namespace HVO.SkyMonitor.CameraAgent.AcceptanceTests;

/// <summary>#2581: a long TMPDIR must not push the fixture's recovery socket past the Linux sun_path limit.</summary>
[TestClass]
[TestCategory("Unit")]
[SuppressMessage("Performance", "CA1515:Consider making type internal", Justification = "MSTest requires public test classes.")]
public sealed class CameraAgentKestrelFixtureRootTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [DataRow(4, null, "hvo-cameraagent-browser-")]
    [DataRow(30, null, "hvo-cameraagent-browser-")]
    [DataRow(31, null, "iv-")]
    [DataRow(51, null, "iv-")]
    [DataRow(52, "/tmp", "iv-")]
    [DataRow(200, "/tmp", "iv-")]
    public void DefaultRootStaysInTheTemporaryDirectoryUntilTheSocketCannotFit(int length, string? expectedParent, string prefix)
    {
        var temporary = "/" + new string('t', length - 1);

        var root = CameraAgentKestrelFixture.ChooseRoot(null, temporary);

        AssertRoot(root, expectedParent ?? temporary, prefix);
        Assert.IsTrue(CameraAgentKestrelFixture.IsGeneratedRoot(root));
        Assert.AreNotEqual(root, CameraAgentKestrelFixture.ChooseRoot(null, temporary), "Every fixture owns its root.");
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public void TheLimitCountsEncodedBytes()
    {
        var temporary = "/" + new string('\u00e9', 40);
        AssertRoot(CameraAgentKestrelFixture.ChooseRoot(null, temporary), "/tmp", "iv-");
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public void ADirectoryTheCallerChoseIsNeverReplaced()
    {
        var evidence = "/" + new string('e', 90);
        Assert.AreEqual(evidence, Path.GetDirectoryName(CameraAgentKestrelFixture.ChooseRoot(evidence, "/short")));
        Assert.AreEqual(evidence, Path.GetDirectoryName(CameraAgentKestrelFixture.ChooseRoot(evidence, evidence)),
            "A chosen directory stays chosen when it is also the temporary directory.");
    }

    /// <summary>A generated scratch directory reserves its own name, the fixture root and the socket.</summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    [DataRow("warm-", 't', 38, true)]
    [DataRow("join-", 't', 38, true)]
    [DataRow("warm-", 't', 39, false)]
    [DataRow("join-", 't', 40, false)]
    [DataRow("warm-", 't', 136, false)]
    [DataRow("warm-", '\u00e9', 19, true)]
    [DataRow("warm-", '\u00e9', 20, false)]
    public void AGeneratedScratchDirectoryFitsOnlyWithRoomForItsNestedSocket(string prefix, char fill, int count, bool fits)
    {
        var temporary = "/" + new string(fill, count);
        var nested = CameraAgentKestrelFixture.ChooseRoot($"{temporary}/{prefix}XXXXXX", temporary);

        Assert.AreEqual(fits, CameraAgentKestrelFixture.ScratchDirectoryFits(prefix, temporary));
        Assert.AreEqual(fits, CameraAgentKestrelFixture.ScratchDirectoryFits(prefix, temporary + "/"));
        Assert.AreEqual(fits, Encoding.UTF8.GetByteCount(nested + "/identity/owner.sock") <= CameraAgentKestrelFixture.MaximumSocketPathBytes);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public void ScratchDirectoriesArePrivateKeepTheFixtureInsideAndCanBeRemoved()
    {
        var fallback = CameraAgentKestrelFixture.CreateFallbackScratchDirectory("warm-");
        try
        {
            Assert.AreEqual("/tmp", fallback.Parent!.FullName);
            AssertScratch(fallback);
        }
        finally
        {
            fallback.Delete(recursive: true);
        }
        Assert.IsFalse(Directory.Exists(fallback.FullName));

        var scratch = CameraAgentKestrelFixture.CreateScratchDirectory("join-");
        try
        {
            AssertScratch(scratch);
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
        Assert.IsFalse(Directory.Exists(scratch.FullName));

        static void AssertScratch(DirectoryInfo directory)
        {
            Assert.IsTrue(directory.Exists);
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, directory.UnixFileMode);
            Assert.IsEmpty(directory.EnumerateFileSystemInfos().ToArray());
            AssertRoot(CameraAgentKestrelFixture.ChooseRoot(directory.FullName, Path.GetTempPath()), directory.FullName, "iv-");
        }
    }

    private static void AssertRoot(string root, string parent, string prefix)
    {
        Assert.AreEqual(parent, Path.GetDirectoryName(root));
        StringAssert.StartsWith(Path.GetFileName(root), prefix, StringComparison.Ordinal);
        Assert.IsLessThanOrEqualTo(CameraAgentKestrelFixture.MaximumSocketPathBytes,
            Encoding.UTF8.GetByteCount(root + "/identity/owner.sock"));
        _ = new System.Net.Sockets.UnixDomainSocketEndPoint(root + "/identity/owner.sock");
    }
}
