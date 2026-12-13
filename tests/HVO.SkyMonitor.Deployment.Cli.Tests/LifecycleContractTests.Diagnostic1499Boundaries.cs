using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HVO.SkyMonitor.CameraAgent.Common.Automation.Scripts;
using HVO.SkyMonitor.Deployment;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

public sealed partial class LifecycleContractTests
{
    [TestMethod]
    [DataRow("host", false)]
    [DataRow("host", true)]
    [DataRow("state", false)]
    [DataRow("state", true)]
    public void Diagnostic1499_DirectReportRenderersFormatUntrustedFields(string kind, bool json)
    {
        var hostile = "source\tname\0 token=\"a " + Diagnostic1499Secret + " b\"";
        var remedy = hostile + new string('r', 320) + " complete-remedy";
        var host = new HostPrerequisiteReport(1, "refused", false, hostile,
            [new("finding", "boundary", true, hostile, hostile, hostile, remedy)], DateTimeOffset.UtcNow);
        var state = new CameraAgentStatePreflightReport(1, "refused", Guid.NewGuid(), hostile, hostile, hostile, hostile, hostile,
            false, [new("finding", "boundary", true, hostile, hostile, hostile, remedy)], DateTimeOffset.UtcNow);
        var report = json
            ? kind == "host" ? JsonSerializer.Serialize(HostPrerequisites.ForOutput(host)) : JsonSerializer.Serialize(CameraAgentStatePreflight.ForOutput(state))
            : kind == "host"
            ? HostPrerequisites.Render(host)
            : CameraAgentStatePreflight.Render(state);
        StringAssert.Contains(report, "complete-remedy", StringComparison.Ordinal);
        Assert.IsFalse(report.Contains(Diagnostic1499Secret, StringComparison.Ordinal), report);
        Assert.IsFalse(report.Any(c => char.IsControl(c) && c is not ('\r' or '\n')), report);
        StringAssert.Contains(report, json ? "source\\\\tname\\\\u0000" : "source\\tname\\u0000", StringComparison.Ordinal);
    }

    [TestMethod]
    public void Diagnostic1499_HostWarningsFormatUntrustedFields()
    {
        var hostile = "source\tname token=\"a " + Diagnostic1499Secret + " b\"";
        var report = new HostPrerequisiteReport(1, "satisfied", true, "/product",
            [new("finding", "boundary", false, hostile, hostile, hostile, hostile)], DateTimeOffset.UtcNow);
        var warning = HostPrerequisites.Warnings(report).Single();
        Assert.IsFalse(warning.Message.Contains(Diagnostic1499Secret, StringComparison.Ordinal));
        Assert.IsFalse(warning.Message.Any(char.IsControl));
        var recovery = report with { Findings = [new("docker-memory-limit-unsupported", "resource-limits", false, hostile, hostile, hostile, hostile)] };
        var recoveryWarning = HostPrerequisites.RollbackWarning(recovery, "rollback")!;
        Assert.IsFalse(recoveryWarning.Contains(Diagnostic1499Secret, StringComparison.Ordinal));
        Assert.IsFalse(recoveryWarning.Any(c => char.IsControl(c) && c is not ('\r' or '\n')));
    }

    [TestMethod]
    public void Diagnostic1499_ControlWorkerDiagnosticsUseSharedOutputFormatting()
    {
        var message = CameraAgentLifecycleManager.FormatControlWorkerDiagnostic(
            "stage=lifecycle-worker\toperation=probe token=\"a " + Diagnostic1499Secret + " b\"\nforged-line");
        Assert.IsFalse(message.Contains(Diagnostic1499Secret, StringComparison.Ordinal));
        Assert.IsFalse(message.Any(char.IsControl), message);
        StringAssert.Contains(message, "stage=lifecycle-worker", StringComparison.Ordinal);
        StringAssert.Contains(message, "\\t", StringComparison.Ordinal);
        Assert.IsFalse(message.Contains("forged-line", StringComparison.Ordinal), "The shared diagnostic contract emits only the first line.");
    }

    private const string CompanionRefusal = "Script companion unavailable. Verify the approved installation, identity and delegated service.";

    [TestMethod]
    public async Task Diagnostic1499_OutputAndMarkerBoundariesAreClosed()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "HVO.SkyMonitor.v9.slnx"))) root = root.Parent;
        Assert.IsNotNull(root);
        var sourceRoot = Path.Combine(root.FullName, "src", "HVO.SkyMonitor.Deployment.Cli");
        string[] formattedOwners =
        [
            "CameraAgentStateSnapshot.cs", "CameraAgentLifecycleManager.Backup.cs", "CameraAgentLifecycleManager.Restore.cs",
            "BackupArchive.cs", "BackupInventory.cs", "RestoredCredentials.cs", "BackupVault.cs", "InstallerException.cs",
            "CameraConfigurationRefusals.cs", "CameraAgentLifecycleManager.cs",
            "CameraAgentLifecycleManager.UpgradeStorage.cs", "OwnerBootstrapClient.cs"
        ];
        var sourceFiles = Directory.GetFiles(sourceRoot, "*.cs", SearchOption.AllDirectories)
            .Where(file => !Path.GetRelativePath(sourceRoot, file).Split(Path.DirectorySeparatorChar).Any(part => part is "obj" or "bin"));
        var directExceptions = 0;
        var companionRefusals = 0;
        foreach (var file in sourceFiles)
        {
            var source = await File.ReadAllTextAsync(file);
            var name = Path.GetFileName(file);
            if (Regex.IsMatch(source, @"InstallerException\.(?:Formatted|RefusedFormatted)\(", RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(1)))
                CollectionAssert.Contains(formattedOwners, name, "Add a source-composed message to the hostile interpolation sweep before marking it: " + name);
            foreach (Match site in Regex.Matches(source, @"(?:Console\.Error|interactive\.Error|error)\.Write(?:Line)?(?:Async)?\(([^\r\n]*)",
                RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            {
                var expression = site.Groups[1].Value;
                if (expression.StartsWith("CameraAgentStateDiagnostics.Message(exception.Message)", StringComparison.Ordinal))
                {
                    directExceptions++;
                    continue;
                }
                if (file == Path.Combine(sourceRoot, "Program.cs") &&
                    site.Value == $"Console.Error.WriteLineAsync(\"{CompanionRefusal}\").ConfigureAwait(false);")
                {
                    companionRefusals++;
                    continue;
                }
                var known = name switch
                {
                    "CameraAgentStateSnapshot.cs" or "CameraAgentLifecycleManager.Backup.cs" or
                        "CameraAgentLifecycleManager.Restore.cs" => true, // Covered by the hostile interpolation sweep.
                    "CameraAgentLifecycleManager.Admission.cs" => expression.StartsWith("warning", StringComparison.Ordinal),
                    "UpgradeNotes.cs" => expression.StartsWith("Event(plan)", StringComparison.Ordinal), // Release content, not a failure/warning.
                    "Program.cs" => expression.StartsWith("json", StringComparison.Ordinal) ||
                        expression.StartsWith("HostPrerequisites.Render(report)", StringComparison.Ordinal) ||
                        expression.StartsWith("exception.Usage", StringComparison.Ordinal) ||
                        expression.Contains("CameraAgentStateDiagnostics.Message(warning.Message)", StringComparison.Ordinal),
                    "CameraAgentLifecycleManager.ControlWorker.cs" => expression.StartsWith("FormatControlWorkerDiagnostic(message)", StringComparison.Ordinal), // Hostile diagnostic probe above.
                    "CameraAgentInstaller.cs" => expression.StartsWith("HostPrerequisites.Render(report)", StringComparison.Ordinal),
                    "CameraAgentStatePreflight.cs" => expression.StartsWith("Render(report)", StringComparison.Ordinal),
                    "InstallWizardRunner.cs" => expression.Contains("CameraAgentStateDiagnostics.Message(exception.Message)", StringComparison.Ordinal) ||
                        expression.StartsWith("text.Notice(HvoNotice.Info,", StringComparison.Ordinal),
                    _ => false
                };
                Assert.IsTrue(known, $"Classify and test a new direct diagnostic output boundary: {name}: {expression}");
            }
        }
        Assert.AreEqual(7, directExceptions, "All helper catches plus the usage error must pass the shared formatter.");
        Assert.AreEqual(1, companionRefusals, "Both script commands share one fixed refusal.");
    }

    private const string CompanionInstance = "fa3bfffe3c4a4d20acfe6b2148b78cd4";
    private const string CompanionHostile = "/private/path token=\"" + Diagnostic1499Secret + "\"\r\n\u001b[31mforged";

    [TestMethod]
    [DoNotParallelize]
    [DataRow(nameof(InstallerException))]
    [DataRow(nameof(InvalidDataException))]
    [DataRow(nameof(IOException))]
    [DataRow(nameof(UnauthorizedAccessException))]
    [DataRow(nameof(JsonException))]
    [DataRow(nameof(PlatformNotSupportedException))]
    [DataRow(nameof(SocketException))]
    public async Task Diagnostic1499_ScriptCompanionRefusalNeverEchoesInputs(string kind)
    {
        Exception failure = kind switch
        {
            nameof(InstallerException) => InstallerException.Refused(CompanionHostile, new IOException(CompanionHostile)),
            nameof(InvalidDataException) => new InvalidDataException(CompanionHostile),
            nameof(IOException) => new IOException(CompanionHostile),
            nameof(UnauthorizedAccessException) => new UnauthorizedAccessException(CompanionHostile),
            nameof(JsonException) => new JsonException(CompanionHostile),
            nameof(PlatformNotSupportedException) => new PlatformNotSupportedException(CompanionHostile),
            nameof(SocketException) => new SocketException((int)SocketError.AccessDenied),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        failure.Data["detail"] = CompanionHostile;
        var refusal = CompanionRefusal + Environment.NewLine;
        await AssertCompanionCommandAsync(["prepare-script-companion", CompanionInstance], 3,
            expectedError: refusal, prepare: () => throw failure);
        await AssertCompanionCommandAsync(["internal-script-companion", CompanionInstance, CompanionHostile], 3,
            expectedError: refusal, execute: () => Task.FromException(failure));
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task Diagnostic1499_ScriptCompanionWritesOnlyThePreparationDigest()
    {
        var bytes = Encoding.UTF8.GetBytes(CompanionHostile);
        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        await AssertCompanionCommandAsync(["prepare-script-companion", CompanionInstance], 0,
            expectedOutput: digest + Environment.NewLine, prepare: () => ScriptBinding.Hash(bytes));
        await AssertCompanionCommandAsync(["internal-script-companion", CompanionInstance, digest], 0,
            execute: () => Task.CompletedTask);
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task Diagnostic1499_ScriptCompanionRefusesMalformedPreparationOutput()
    {
        string[] invalid =
        [
            CompanionHostile, new string('A', 63), new string('A', 65), new string('a', 64),
            new string('G', 64), new string('A', 64) + CompanionHostile
        ];
        foreach (var value in invalid)
            await AssertCompanionCommandAsync(["prepare-script-companion", CompanionInstance], 3,
                expectedError: CompanionRefusal + Environment.NewLine, prepare: () => value);
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task Diagnostic1499_ScriptCompanionInterruptionIsSilent()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await AssertCompanionCommandAsync(["prepare-script-companion", CompanionInstance], 130,
            prepare: () => throw new OperationCanceledException(CompanionHostile, cancellation.Token),
            cancellationToken: cancellation.Token);
        await AssertCompanionCommandAsync(["internal-script-companion", CompanionInstance, CompanionHostile], 130,
            execute: () => Task.FromCanceled(cancellation.Token), cancellationToken: cancellation.Token);

        // A concurrent stop must not turn an installation refusal into an interruption.
        await AssertCompanionCommandAsync(["internal-script-companion", CompanionInstance, CompanionHostile], 3,
            expectedError: CompanionRefusal + Environment.NewLine,
            execute: () => Task.FromException(new InvalidDataException(CompanionHostile)), cancellationToken: cancellation.Token);
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task Diagnostic1499_ScriptCompanionUsageIsSilentAndDoesNotDispatch()
    {
        var empty = Guid.Empty.ToString("N");
        var dashed = Guid.ParseExact(CompanionInstance, "N").ToString("D");
        await AssertCompanionCommandAsync(["prepare-script-companion"], 2);
        await AssertCompanionCommandAsync(["prepare-script-companion", CompanionHostile], 2);
        await AssertCompanionCommandAsync(["prepare-script-companion", empty], 2);
        await AssertCompanionCommandAsync(["prepare-script-companion", dashed], 2);
        await AssertCompanionCommandAsync(["prepare-script-companion", CompanionInstance, CompanionHostile], 2);
        await AssertCompanionCommandAsync(["internal-script-companion", CompanionInstance], 2);
        await AssertCompanionCommandAsync(["internal-script-companion", CompanionHostile, CompanionHostile], 2);
        await AssertCompanionCommandAsync(["internal-script-companion", empty, CompanionHostile], 2);
        await AssertCompanionCommandAsync(["internal-script-companion", dashed, CompanionHostile], 2);
        await AssertCompanionCommandAsync(["internal-script-companion", CompanionInstance, CompanionHostile, "extra"], 2);
    }

    private static async Task AssertCompanionCommandAsync(string[] args, int expectedExit,
        string expectedOutput = "", string expectedError = "", Func<string>? prepare = null,
        Func<Task>? execute = null, CancellationToken cancellationToken = default)
    {
        var calls = 0;
        string Prepare(Guid instance)
        {
            calls++;
            Assert.IsNotNull(prepare);
            Assert.AreEqual(CompanionInstance, instance.ToString("N"));
            return prepare();
        }

        Task ExecuteAsync(Guid instance, string digest, CancellationToken token)
        {
            calls++;
            Assert.IsNotNull(execute);
            Assert.AreEqual(CompanionInstance, instance.ToString("N"));
            Assert.AreEqual(args[2], digest);
            Assert.AreEqual(cancellationToken, token);
            return execute();
        }

        var originalOutput = Console.Out;
        var originalError = Console.Error;
        using var output = new StringWriter();
        using var error = new StringWriter();
        int exit;
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            exit = await Program.ScriptCommandAsync(args, Prepare, ExecuteAsync, cancellationToken);
        }
        finally
        {
            Console.SetOut(originalOutput);
            Console.SetError(originalError);
        }
        Assert.AreEqual(prepare is null && execute is null ? 0 : 1, calls);
        Assert.AreEqual(expectedExit, exit);
        Assert.AreEqual(expectedOutput, output.ToString());
        Assert.AreEqual(expectedError, error.ToString());
    }
}
