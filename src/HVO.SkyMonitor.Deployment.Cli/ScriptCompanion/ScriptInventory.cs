using System.Text.Json;
using HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;

namespace HVO.SkyMonitor.Deployment;

/// <summary>The protected registration document is never bound through the mutable configuration stack.</summary>
internal static class ScriptInventory
{
    internal const int MaximumBytes = 8 * 1024 * 1024;

    private sealed record Document(Guid Instance, bool Enabled, bool OwnerAuthorized, Entry[] Scripts);
    private sealed record Entry(string Id, string Interpreter, string Content, Argument[] Arguments,
        int TimeoutSeconds, int ScratchBytes, int OutputBytes);
    private sealed record Argument(string Kind, string Value);

    internal static CustomScriptRegistration[] Parse(ReadOnlySpan<byte> bytes, Guid instance)
    {
        if (bytes.Length is 0 or > MaximumBytes || instance == Guid.Empty ||
            JsonSerializer.Deserialize<Document>(bytes, ScriptBinding.Strict) is not
            { Enabled: true, OwnerAuthorized: true, Scripts.Length: > 0 and <= 16 } document ||
            document.Instance != instance)
            throw new InvalidDataException();

        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        var registrations = new List<CustomScriptRegistration>();
        foreach (var entry in document.Scripts)
        {
            if (entry is not { Interpreter: nameof(CustomScriptInterpreter.PosixShell), Arguments.Length: <= 16 } ||
                !identifiers.Add(entry.Id))
                throw new InvalidDataException();
            var registration = new CustomScriptRegistration
            {
                Id = entry.Id,
                Interpreter = CustomScriptInterpreter.PosixShell,
                Content = entry.Content,
                Arguments = entry.Arguments.Select(static argument => argument is null
                    ? throw new InvalidDataException()
                    : new CustomScriptArgument(argument.Kind switch
                    {
                        nameof(CustomScriptArgumentKind.Text) => CustomScriptArgumentKind.Text,
                        nameof(CustomScriptArgumentKind.Boolean) => CustomScriptArgumentKind.Boolean,
                        nameof(CustomScriptArgumentKind.WholeNumber) => CustomScriptArgumentKind.WholeNumber,
                        _ => throw new InvalidDataException()
                    }, argument.Value)).ToArray(),
                TimeoutSeconds = entry.TimeoutSeconds,
                ScratchBytes = entry.ScratchBytes,
                OutputBytes = entry.OutputBytes
            };
            if (!registration.IsValid()) throw new InvalidDataException();
            registrations.Add(registration);
        }
        return [.. registrations.OrderBy(static registration => registration.Id, StringComparer.Ordinal)];
    }

    internal static CustomScriptRegistration[] Verify(ReadOnlySpan<byte> bytes, ScriptBinding binding)
    {
        var scripts = Parse(bytes, binding.Instance);
        if (!scripts.Select(ScriptSlot.From).SequenceEqual(binding.Slots)) throw new InvalidDataException();
        return scripts;
    }
}
