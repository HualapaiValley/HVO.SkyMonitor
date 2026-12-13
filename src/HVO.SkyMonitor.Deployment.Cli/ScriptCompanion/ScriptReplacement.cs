using System.Text;

namespace HVO.SkyMonitor.Deployment;

/// <summary>
/// A Silo replacement has new machine authority. Validate the authenticated archive before any writes.
/// Accept only the exact original or the already-detached copy on retry. Never re-create script approval.
/// </summary>
internal sealed class ScriptReplacement
{
    private const string ActivePath = "config/compose/compose.yml";
    private const string ActiveEnvironment = "config/compose/instance.env";
    private const string PreviousPath = "state/deployment/rollback/previous-compose.yml";
    private const string PreviousEnvironment = "state/deployment/rollback/previous.env";
    internal const string ComposeEntry = BackupArchive.InstancePrefix + ActivePath;
    internal const string EnvironmentEntry = BackupArchive.InstancePrefix + ActiveEnvironment;
    internal const string RollbackEntry = BackupArchive.InstancePrefix + PreviousPath;
    internal const string RollbackEnvironmentEntry = BackupArchive.InstancePrefix + PreviousEnvironment;
    private const int MaximumBytes = 4 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private sealed record Copy(string Path, string EnvironmentPath, string Original, string Detached, string Environment);
    private readonly Copy _active;
    private readonly Copy? _rollback;

    private ScriptReplacement(Copy active, Copy? rollback)
    {
        _active = active;
        _rollback = rollback;
    }

    internal static ScriptReplacement? Plan(IReadOnlyDictionary<string, byte[]> archived, Guid instance, string? digest,
        bool hasPrevious = false)
    {
        var active = Read(ActivePath, ActiveEnvironment, digest);
        var rollback = Read(PreviousPath, PreviousEnvironment, hasPrevious ? digest : null);
        return active is null ? null : new(active, rollback);

        Copy? Read(string path, string environmentPath, string? expected)
        {
            var template = archived.TryGetValue(BackupArchive.InstancePrefix + path, out var bytes) ? Decode(bytes) : string.Empty;
            var environment = archived.TryGetValue(BackupArchive.InstancePrefix + environmentPath, out var values) ? Decode(values) : string.Empty;
            var detached = ScriptDeployment.WithoutAttachment(template, instance, expected);
            CheckEnvironment(environment, digest);
            if (expected is null) return null;
            if (environment.Length == 0) throw ScriptDeployment.InvalidAttachment();
            return new(path, environmentPath, template, detached, environment);
        }
    }

    internal static void VerifyRetained(ComposeFiles files, Guid instance, string digest)
    {
        if (files.ScriptCompanionSha256 != digest) throw ScriptDeployment.InvalidAttachment();
        CheckEnvironment(ReadCopy(files.EnvironmentFile), digest);
        _ = ScriptDeployment.WithoutAttachment(ReadCopy(files.ComposeFile), instance, digest);
    }

    internal static ComposeFiles RollbackFiles(string instanceRoot, ComposeFiles active) => active with
    {
        ComposeFile = Path.Combine(instanceRoot, PreviousPath),
        EnvironmentFile = Path.Combine(instanceRoot, PreviousEnvironment)
    };

    // Check each source model while the staged archive still has its original authenticated bytes.
    // Never bless an unrelated change by computing a fresh model hash after detaching the service.
    internal static async Task VerifyModelsAsync(DockerClient docker, string stagedInstance,
        Contracts.InstanceManifest manifest, CancellationToken cancellationToken)
    {
        await VerifyAsync(ActivePath, ActiveEnvironment, manifest.ComposeModelSha256).ConfigureAwait(false);
        if (manifest.PreviousComposeModelSha256 is { } previous)
            await VerifyAsync(PreviousPath, PreviousEnvironment, previous).ConfigureAwait(false);

        async Task VerifyAsync(string path, string environment, string expected)
        {
            var model = await docker.ComposeAsync(Path.Combine(stagedInstance, path), Path.Combine(stagedInstance, environment),
                ComposeDeployment.ContainerNameFor(manifest.InstanceId), ["config"], cancellationToken).ConfigureAwait(false);
            if (ComposeDeployment.ComputeSha256(model.StandardOutput) != expected)
                throw ScriptDeployment.InvalidAttachment();
        }
    }

    internal Action Prepare(string instanceRoot, Func<string, bool, string> rebindEnvironment)
    {
        // Validate both complete pairs before changing either. Every atomic write is independently retryable.
        var changes = new List<(string Path, string Replacement)>();
        Check(_active, false);
        if (_rollback is not null) Check(_rollback, true);
        return () =>
        {
            foreach (var (path, replacement) in changes) SafeFileSystem.WriteTextAtomic(path, replacement);
        };

        void Check(Copy copy, bool rollback)
        {
            var rebound = rebindEnvironment(copy.Environment, rollback);
            CheckEnvironment(rebound, null);
            PlanWrite(copy.Path, copy.Original, copy.Detached);
            PlanWrite(copy.EnvironmentPath, copy.Environment, rebound);
        }

        void PlanWrite(string relative, string original, string replacement)
        {
            var path = Path.Combine(instanceRoot, relative);
            var current = ReadCopy(path);
            if (current == replacement) return;
            if (current != original) throw ScriptDeployment.InvalidAttachment();
            changes.Add((path, replacement));
        }
    }

    private static string ReadCopy(string path)
    {
        SafeFileSystem.EnsureSafeExistingAncestors(path);
        using var file = SafeFileSystem.OpenOwnerFileRead(path);
        if (file.Length is <= 0 or > MaximumBytes) throw ScriptDeployment.InvalidAttachment();
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1) throw ScriptDeployment.InvalidAttachment();
        return Decode(bytes);
    }

    private static void CheckEnvironment(string text, string? digest)
    {
        if (ScriptDeployment.HasAttachment(text) || digest is not null && text.Contains(digest, StringComparison.Ordinal))
            throw ScriptDeployment.InvalidAttachment();
    }

    private static string Decode(byte[] bytes)
    {
        try { return Utf8.GetString(bytes); }
        catch (DecoderFallbackException) { throw ScriptDeployment.InvalidAttachment(); }
    }
}
