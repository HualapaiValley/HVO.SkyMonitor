using System.Buffers.Binary;
using System.Runtime.InteropServices;
using HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;

namespace HVO.SkyMonitor.CameraAgent.Tests.Automation;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", "Automation")]
public sealed class CustomScriptInterpreterTests
{
    [TestMethod]
    [DataRow(Architecture.X64, (ushort)62, (ushort)183)]
    [DataRow(Architecture.Arm64, (ushort)183, (ushort)62)]
    public void OnlyTheMatchingNativeStaticExecutableIsAccepted(Architecture architecture, ushort native, ushort foreign)
    {
        var policy = CustomScriptSyscallPolicy.ForArchitecture(architecture)!;
        Assert.IsTrue(Accepts(Elf(native), policy));
        Assert.IsFalse(Accepts(Elf(foreign), policy));
        Assert.IsFalse(Accepts(Elf(40), policy), "EM_ARM is a different ABI.");
        Assert.IsFalse(Accepts(Elf(native, 2), policy), "PT_DYNAMIC without PT_INTERP must still fail.");
        Assert.IsFalse(Accepts(Elf(native, 3), policy), "PT_INTERP must fail.");
    }

    [TestMethod]
    [DataRow("short-header")]
    [DataRow("magic")]
    [DataRow("elf32")]
    [DataRow("big-endian")]
    [DataRow("ident-version")]
    [DataRow("relocatable")]
    [DataRow("version")]
    [DataRow("header-size")]
    [DataRow("table-overlap")]
    [DataRow("offset-overflow")]
    [DataRow("segment-size")]
    [DataRow("empty-table")]
    [DataRow("truncated-table")]
    [DataRow("segment-outside-file")]
    [DataRow("entry-outside-load")]
    [DataRow("non-executable-load")]
    public void MalformedAndNonExecutableInterpretersAreRefused(string fault)
    {
        var bytes = Elf(183);
        switch (fault)
        {
            case "short-header": Array.Resize(ref bytes, 63); break;
            case "magic": bytes[0] = 0; break;
            case "elf32": bytes[4] = 1; break;
            case "big-endian": bytes[5] = 2; break;
            case "ident-version": bytes[6] = 0; break;
            case "relocatable": bytes[16] = 1; break;
            case "version": bytes[20] = 0; break;
            case "header-size": bytes[52] = 0; break;
            case "table-overlap": bytes[32] = 0; break;
            case "offset-overflow": BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(32), ulong.MaxValue); break;
            case "segment-size": bytes[54] = 55; break;
            case "empty-table": bytes[56] = 0; break;
            case "truncated-table": Array.Resize(ref bytes, 119); break;
            case "segment-outside-file": bytes[72] = 200; break;
            case "entry-outside-load": bytes[24] = 200; break;
            case "non-executable-load": bytes[68] = 4; break;
            default: Assert.Fail(fault); break;
        }
        Assert.IsFalse(Accepts(bytes, CustomScriptSyscallPolicy.ForArchitecture(Architecture.Arm64)!));
    }

    private static bool Accepts(byte[] bytes, CustomScriptSyscallPolicy policy)
    {
        using var stream = new MemoryStream(bytes);
        return LinuxCustomScriptSandbox.IsStaticElf(stream, policy);
    }

    internal static byte[] Elf(ushort machine, uint extraSegment = 0)
    {
        // ELF64 header followed by one executable PT_LOAD containing the entry, and one additional program header.
        var bytes = new byte[176];
        "\u007fELF\u0002\u0001\u0001"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(16), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(18), machine);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(24), 0x400080);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(32), 64);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(52), 64);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(54), 56);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(56), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(64), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(68), 5);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(80), 0x400000);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(96), (uint)bytes.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(104), (uint)bytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(120), extraSegment);
        return bytes;
    }
}
