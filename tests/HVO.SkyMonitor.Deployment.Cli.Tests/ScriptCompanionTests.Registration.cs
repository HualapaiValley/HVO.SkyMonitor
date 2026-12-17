using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class ScriptCompanionTests
{
    private static ScriptBinding CompanionBinding(params CustomScriptRegistration[] scripts) => new(
        Instance, Guid.Parse("289c3cc1-312c-42e2-be8e-b2f00bf97fa7"), ScriptBinding.CurrentBuild!, "sha256:" + new string('c', 64),
        CustomScriptSyscallPolicy.Native.Identity, Digest, new string('B', 64),
        1001, 1002, 1101, 1102, new string('C', 64), [.. scripts.Select(ScriptSlot.From)]);

    [TestMethod]
    public void CompanionTypedInventoryAuthenticatesCanonicalSlotsAcrossRegistrationReordering()
    {
        const string typed = """{"kind":"Boolean","value":"true"},{"kind":"WholeNumber","value":"-7"}""";
        var first = Entry.Replace("example", "alpha", StringComparison.Ordinal)
            .Replace("""{"kind":"Text","value":"literal $1"}""", typed, StringComparison.Ordinal);
        static byte[] Pair(string entries) => Encoding.UTF8.GetBytes(Document.Replace(Entry, entries, StringComparison.Ordinal));

        var registrations = ScriptInventory.Parse(Pair(Entry + "," + first), Instance);
        Assert.HasCount(2, registrations);
        Assert.AreEqual("alpha", registrations[0].Id);
        Assert.AreEqual("example", registrations[1].Id);
        var alpha = registrations[0];
        Assert.AreEqual(new CustomScriptArgument(CustomScriptArgumentKind.Boolean, "true"), alpha.Arguments[0]);
        Assert.AreEqual(new CustomScriptArgument(CustomScriptArgumentKind.WholeNumber, "-7"), alpha.Arguments[1]);
        var x64 = CustomScriptSyscallPolicy.ForArchitecture(Architecture.X64)!;
        var arm64 = CustomScriptSyscallPolicy.ForArchitecture(Architecture.Arm64)!;
        Assert.AreNotEqual(alpha.TargetFor(x64), alpha.TargetFor(arm64));

        var binding = CompanionBinding(registrations);
        var ordered = Pair(first + "," + Entry);
        CollectionAssert.AreEqual(binding.Slots, ScriptInventory.Verify(ordered, binding).Select(ScriptSlot.From).ToArray());
        var wrongOrder = binding with { Slots = [binding.Slots[1], binding.Slots[0]] };
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptInventory.Verify(ordered, wrongOrder));
        foreach (var (original, replacement) in new[] { ("true", "false"), ("Boolean", "Text"), ("-7", "-8"), ("65536", "131072") })
        {
            var changed = Pair(first.Replace(original, replacement, StringComparison.Ordinal) + "," + Entry);
            Assert.ThrowsExactly<InvalidDataException>(() => ScriptInventory.Verify(changed, binding));
        }
    }

    [TestMethod]
    [DataRow("Boolean", "True")]
    [DataRow("WholeNumber", "01")]
    [DataRow("WholeNumber", "+7")]
    [DataRow("WholeNumber", "9223372036854775808")]
    public void CompanionInventoryRejectsNonCanonicalPositionalData(string kind, string value)
    {
        var argument = JsonSerializer.Serialize(new { kind, value });
        var json = Document.Replace("""{"kind":"Text","value":"literal $1"}""", argument, StringComparison.Ordinal);
        Assert.ThrowsExactly<InvalidDataException>(() => ScriptInventory.Parse(Encoding.UTF8.GetBytes(json), Instance));
    }

    [TestMethod]
    public void CompanionInventoryLimitsBothTheSlotTableAndEachArgumentVector()
    {
        const string argument = """{"kind":"Text","value":"literal $1"}""";
        var arguments = string.Join(',', Enumerable.Repeat(argument, 16));
        var full = Entry.Replace(argument, arguments, StringComparison.Ordinal);
        var entries = string.Join(',', "abcdefghijklmnop".Select(id =>
            full.Replace("example", id.ToString(), StringComparison.Ordinal)));
        var maximum = Parse(entries);
        Assert.HasCount(16, maximum);
        Assert.IsTrue(maximum.All(script => script.Arguments.Count == 16));
        Assert.ThrowsExactly<InvalidDataException>(() => Parse(entries + "," + Entry));
        Assert.ThrowsExactly<InvalidDataException>(() => Parse(Entry.Replace(argument, arguments + "," + argument, StringComparison.Ordinal)));
        Assert.ThrowsExactly<InvalidDataException>(() => Parse(Entry.Replace(argument, "null", StringComparison.Ordinal)));
        Assert.ThrowsExactly<InvalidDataException>(() => Parse("null"));
        Assert.ThrowsExactly<InvalidDataException>(() => Parse(string.Empty));

        static CustomScriptRegistration[] Parse(string values) =>
            ScriptInventory.Parse(Encoding.UTF8.GetBytes(Document.Replace(Entry, values, StringComparison.Ordinal)), Instance);
    }

    [TestMethod]
    public void CompanionReceiptChecksBothIdentitiesAndAllSlotBudgetsEvenWithAMatchingHash()
    {
        var binding = CompanionBinding(ScriptInventory.Parse(Encoding.UTF8.GetBytes(Document), Instance));
        Assert.AreEqual(binding.Slots.Single(), Parse(binding).Slots.Single());
        Reject(binding with { PackageSha256 = new string('a', 64) });
        Reject(binding with { MachineSha256 = string.Empty });
        Reject(binding with { KeySha256 = Digest[..63] });
        foreach (var id in new[] { 0u, uint.MaxValue })
        {
            Reject(binding with { ClientUid = id });
            Reject(binding with { ClientGid = id });
            Reject(binding with { ServiceUid = id });
            Reject(binding with { ServiceGid = id });
        }
        var slot = binding.Slots.Single();
        Reject(binding with { Slots = [slot with { Target = slot.Id + "." + new string('a', 64) }] });
        Reject(binding with { Slots = [slot with { TimeoutSeconds = 0 }] });
        Reject(binding with { Slots = [slot with { ScratchBytes = 4095 }] });
        Reject(binding with { Slots = [slot with { ScratchBytes = 8_388_609 }] });
        Reject(binding with { Slots = [slot with { OutputBytes = 255 }] });
        Reject(binding with { Slots = [slot with { OutputBytes = 1_048_577 }] });
        Reject(binding with { Slots = [slot with { ArgumentCount = -1 }] });
        Reject(binding with { Slots = [slot with { ArgumentCount = 17 }] });

        static ScriptBinding Parse(ScriptBinding receipt)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(receipt, ScriptBinding.Strict);
            return ScriptBinding.Parse(bytes, Instance, ScriptBinding.Hash(bytes));
        }

        static void Reject(ScriptBinding receipt) =>
            Assert.ThrowsExactly<InvalidDataException>(() => Parse(receipt));
    }

    [TestMethod]
    public void CompanionAnswerRequiresOneExplicitDigestForANamedInProcessSiloRelease()
    {
        var omitted = Answers(string.Empty);
        Assert.IsNull(omitted.ScriptCompanionSha256);
        var explicitSelection = $",\"scriptCompanionSha256\":\"{Digest}\"";
        var selected = Answers(explicitSelection);
        Assert.AreEqual(Digest, selected.ScriptCompanionSha256);
        Assert.AreEqual(Instance, selected.InstanceId);
        Assert.ThrowsExactly<InstallUsageException>(() => Answers(explicitSelection + explicitSelection));
        Assert.ThrowsExactly<InstallUsageException>(() => Answers(",\"scriptCompanionPath\":\"/fixture\""));
        Reject(selected with { InstanceId = null });
        Reject(selected with { InstanceId = Guid.Empty });
        Reject(selected with { StorageLayout = CameraAgentStorageLayout.Filesystem });
        Reject(selected with { ReplayProfile = CameraAgentReplayProfile.LocalRunner });
        Reject(selected with { ScriptCompanionSha256 = new string('a', 64) });

        static InstallRequest Answers(string extra)
        {
            var json = $$$"""
                {"schemaVersion":1,"instanceId":"{{{Instance:D}}}","friendlyName":"VirtualSky",
                 "catalogBundle":"/fixture/catalog","release":"/fixture/release"{{{extra}}}
                }
                """;
            var request = InstallAnswers.Parse(Encoding.UTF8.GetBytes(json), "answers.json").ToRequest("/fixture/product")
                with
            { AllowTestProductRoot = true };
            request.Validate();
            return request;
        }

        static void Reject(InstallRequest request)
        {
            var exception = Assert.ThrowsExactly<InstallUsageException>(request.Validate);
            Assert.Contains("scriptCompanionSha256", exception.Message, StringComparison.Ordinal);
        }
    }
}
