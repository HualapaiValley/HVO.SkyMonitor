namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class ScriptCompanionTests
{
    [TestMethod]
    public void CompanionPublicationUsesOnePrivateStageAndPreservesAnExistingGeneration()
    {
        var root = Directory.CreateTempSubdirectory();
        var final = Path.Combine(root.FullName, Instance.ToString("N"));
        try
        {
            using var parent = NativeLinux.OpenDirectoryNoFollow(root.FullName);
            var stage = Path.Combine(root.FullName, "stage");
            var content = "approved fixture";

            ScriptProvisioning.PublishStage(new ScriptProvisioning.LinuxStage(stage, parent, Instance, () =>
            {
                Assert.AreEqual(ScriptPackage.Private, File.GetUnixFileMode(stage));
                File.WriteAllText(Path.Combine(stage, "binding.json"), content);
            }));
            Assert.IsFalse(Directory.Exists(stage));
            Assert.AreEqual(ScriptPackage.Traverse, File.GetUnixFileMode(final));
            Assert.AreEqual(content, File.ReadAllText(Path.Combine(final, "binding.json")));

            Assert.ThrowsExactly<InstallerException>(() =>
                ScriptProvisioning.PublishStage(new ScriptProvisioning.LinuxStage(stage, parent, Instance, () =>
                    Directory.CreateDirectory(Path.Combine(stage, "ipc")))));
            Assert.IsFalse(Directory.Exists(stage));
            Assert.AreEqual(content, File.ReadAllText(Path.Combine(final, "binding.json")));
        }
        finally
        {
            if (Directory.Exists(final))
                File.SetUnixFileMode(final, ScriptPackage.Private);
            root.Delete(recursive: true);
        }
    }

    private const string PublicationSequence = "inspect,create,contents,traverse,flush-stage,rename,flush-parent";

    [TestMethod]
    public void CompanionPublicationFlushesThePrivateContentsThenTheStageThenTheParent()
    {
        var stage = new PublicationStage();
        ScriptProvisioning.PublishStage(stage);
        Assert.AreEqual(PublicationSequence, stage.Trace);
        Assert.AreEqual("new", stage.Published);
        Assert.IsFalse(stage.Staged);
    }

    [TestMethod]
    public void CompanionPublicationRefusesAnOccupiedStageWithoutClaimingCleanup()
    {
        var stage = new PublicationStage { Staged = true };
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptProvisioning.PublishStage(stage));
        Assert.AreEqual("inspect", stage.Trace);
        Assert.IsTrue(stage.Staged);
        Assert.IsNull(stage.Published);
    }

    [TestMethod]
    [DataRow("create", "inspect,create")]
    [DataRow("contents", "inspect,create,contents,exists,restrict,ipc,remove-tree")]
    [DataRow("traverse", "inspect,create,contents,traverse,exists,restrict,ipc,remove-ipc,remove-tree")]
    [DataRow("flush-stage", "inspect,create,contents,traverse,flush-stage,exists,restrict,ipc,remove-ipc,remove-tree")]
    public void CompanionPublicationCleansOnlyAnAcquiredStageAndRethrowsTheOriginalFailure(string fault, string order)
    {
        var stage = new PublicationStage { FailAt = fault };
        var error = Assert.ThrowsExactly<IOException>(() => ScriptProvisioning.PublishStage(stage));
        Assert.AreSame(stage.Failure, error);
        Assert.AreEqual(order, stage.Trace);
        Assert.IsFalse(stage.Staged);
        Assert.IsNull(stage.Published);
    }

    [TestMethod]
    public void CompanionPublicationDoesNotCleanThroughAMissingStage()
    {
        var stage = new PublicationStage { FailAt = "flush-stage", LostStage = true };
        var error = Assert.ThrowsExactly<IOException>(() => ScriptProvisioning.PublishStage(stage));
        Assert.AreSame(stage.Failure, error);
        Assert.AreEqual("inspect,create,contents,traverse,flush-stage,exists", stage.Trace);
        Assert.IsNull(stage.Published);
    }

    [TestMethod]
    public void CompanionPublicationPreservesTheWinningGenerationOnRenameConflict()
    {
        var stage = new PublicationStage { Published = "prior" };
        var error = Assert.ThrowsExactly<InstallerException>(() => ScriptProvisioning.PublishStage(stage));
        Assert.AreSame(stage.Conflict, error);
        Assert.AreEqual("inspect,create,contents,traverse,flush-stage,rename,exists,restrict,ipc,remove-ipc,remove-tree", stage.Trace);
        Assert.AreEqual("prior", stage.Published);
        Assert.IsFalse(stage.Staged);
    }

    [TestMethod]
    public void CompanionPublicationStopsCleanupAtNonemptyIpcAndRetainsTheRestrictedStage()
    {
        var stage = new PublicationStage { Published = "prior", NonemptyIpc = true };
        var error = Assert.ThrowsExactly<IOException>(() => ScriptProvisioning.PublishStage(stage));
        Assert.AreSame(stage.IpcFailure, error);
        Assert.AreEqual("inspect,create,contents,traverse,flush-stage,rename,exists,restrict,ipc,remove-ipc", stage.Trace);
        Assert.IsTrue(stage.Staged);
        Assert.IsTrue(stage.Restricted);
        Assert.IsTrue(stage.IpcPresent);
        Assert.AreEqual("prior", stage.Published);
    }

    [TestMethod]
    public void CompanionPublicationPreservesThePublishedGenerationWhenParentFlushFails()
    {
        var stage = new PublicationStage { FailAt = "flush-parent" };
        var error = Assert.ThrowsExactly<IOException>(() => ScriptProvisioning.PublishStage(stage));
        Assert.AreSame(stage.Failure, error);
        Assert.AreEqual(PublicationSequence, stage.Trace);
        Assert.AreEqual("new", stage.Published);
        Assert.IsFalse(stage.Staged);
    }

    // One synthetic stage. Effect failures model OS outcomes, never a live directory or account.
    private sealed class PublicationStage : ScriptProvisioning.IStage
    {
        private readonly List<string> _calls = [];
        internal string Trace => string.Join(',', _calls);
        internal string? FailAt { get; init; }
        internal bool LostStage { get; init; }
        internal bool NonemptyIpc { get; init; }
        internal bool Staged { get; set; }
        internal bool Restricted { get; private set; }
        internal bool IpcPresent { get; private set; }
        internal string? Published { get; set; }
        internal IOException Failure { get; } = new("Synthetic staging failure.");
        internal InstallerException Conflict { get; } = new("Synthetic destination conflict.");
        internal IOException IpcFailure { get; } = new("Synthetic nonempty IPC.");

        public bool Occupied => Observe("inspect", Staged);
        public bool StageDirectoryExists => Observe("exists", Staged && !LostStage);
        public bool IpcDirectoryExists => Observe("ipc", IpcPresent);

        public void CreatePrivate()
        {
            Step("create");
            Staged = true;
            Restricted = true;
        }

        public void WriteAndFlushContents()
        {
            Step("contents");
            IpcPresent = true;
        }

        public void AllowTraversal()
        {
            Step("traverse");
            Restricted = false;
        }

        public void FlushStage() => Step("flush-stage");

        public void RenameNoReplace()
        {
            Step("rename");
            if (Published is not null) throw Conflict;
            Staged = false;
            Published = "new";
        }

        public void RestrictAccess()
        {
            Step("restrict");
            Restricted = true;
        }

        public void RemoveEmptyIpc()
        {
            Step("remove-ipc");
            if (NonemptyIpc) throw IpcFailure;
            IpcPresent = false;
        }

        public void RemovePrivateTree()
        {
            Step("remove-tree");
            Staged = false;
        }

        public void FlushParent() => Step("flush-parent");

        private bool Observe(string name, bool present)
        {
            Step(name);
            return present;
        }

        private void Step(string name)
        {
            _calls.Add(name);
            if (FailAt == name) throw Failure;
        }
    }
}
