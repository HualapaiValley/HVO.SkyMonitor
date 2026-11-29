using System.Text.Json;
using System.Text.Json.Nodes;
using HVO.SkyMonitor.Deployment.Contracts;

namespace HVO.SkyMonitor.Deployment;

internal sealed partial class CameraAgentLifecycleManager
{
    private const string NativeArchiveRule = "hvo-independent-archive-v1";

    private static async Task<SiloArchiveRetirement?> ReadArchiveRetirementAsync(SiloCommandRequest request,
        InstallationPaths paths, SiloInstallationIdentity silo, CancellationToken cancellationToken)
    {
        if (silo.Archive is not { } configured)
        {
            if (request.ArchiveAdminCredentialFile is not null)
                throw InstallerException.Refused("The installed Silo has no independent archive.");
            return null;
        }
        if (request.ArchiveAdminCredentialFile is null || request.FormerReplicationCredentialFile is null)
            throw InstallerException.Refused("Supply the archive administrator and former replication credential files for the installed rule.");

        var (admin, _) = SiloArchiveProbe.ReadCredential(request.ArchiveAdminCredentialFile);
        var (former, _) = SiloArchiveProbe.ReadCredential(request.FormerReplicationCredentialFile);
        var secrets = Path.Combine(paths.ConfigRoot, "secrets");
        var reader = await ReadSecretAsync(Path.Combine(secrets, "CameraAgent__SiloArchive__AccessKey"), cancellationToken)
            .ConfigureAwait(false);
        var endpoint = await ReadSecretAsync(Path.Combine(secrets, "CameraAgent__SiloArchive__Endpoint"), cancellationToken)
            .ConfigureAwait(false);
        var bucket = await ReadSecretAsync(Path.Combine(secrets, "CameraAgent__SiloArchive__Bucket"), cancellationToken)
            .ConfigureAwait(false);
        var store = await ReadSecretAsync(Path.Combine(secrets, "CameraAgent__SiloArchive__StoreId"), cancellationToken)
            .ConfigureAwait(false);
        var binding = await ReadSecretAsync(Path.Combine(secrets, "CameraAgent__SiloArchive__SourceBindingId"), cancellationToken)
            .ConfigureAwait(false);
        var pem = ReadArchiveAuthority(paths);
        var uri = SiloArchiveProbe.ValidateEndpoint(endpoint, bucket);
        if (former == admin || former == reader || former == configured.AccessKeyId || admin == reader ||
            uri.GetLeftPart(UriPartial.Authority) != configured.Endpoint || bucket != configured.Bucket ||
            binding != silo.StorageBindingId || SiloArchiveProbe.AuthoritySha256(pem) != configured.AuthoritySha256 ||
            !store.StartsWith("silo-archive-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(store.AsSpan(13), "N", out var archiveId) || archiveId == Guid.Empty || store != $"silo-archive-{archiveId:N}")
            throw InstallerException.Refused("The scoped archive credentials and installed archive settings do not bind this Silo.");
        return new(store, bucket, configured.Endpoint, configured.AuthoritySha256, former);
    }

    private static string ReadArchiveAuthority(InstallationPaths paths) =>
        SiloArchiveProbe.ReadAuthorityText(Path.Combine(paths.ConfigRoot, "secrets", "CameraAgent__SiloArchive__AuthorityPem"));

    internal static async Task ProveArchiveAccessAsync(SiloCommandRequest request, InstallationPaths paths,
        SiloArchiveRetirement archive, bool revoked, CancellationToken cancellationToken)
    {
        var admin = SiloArchiveProbe.ReadCredential(request.ArchiveAdminCredentialFile!);
        var former = SiloArchiveProbe.ReadCredential(request.FormerReplicationCredentialFile!);
        var authority = SiloArchiveProbe.ParseAuthority(ReadArchiveAuthority(paths));
        var endpoint = new Uri(archive.Endpoint);
        try
        {
            var control = await SiloArchiveProbe.ProbeAsync(endpoint, archive.Bucket, authority, admin, TimeProvider.System,
                cancellationToken).ConfigureAwait(false);
            var previous = await SiloArchiveProbe.ProbeAsync(endpoint, archive.Bucket, authority, former, TimeProvider.System,
                cancellationToken).ConfigureAwait(false);
            if (former.AccessKey != archive.FormerReplicationKey || control.State != SiloArchiveState.Verified ||
                (revoked ? previous.Reason != "archive-credential-refused" : previous.State != SiloArchiveState.Verified))
                throw InstallerException.Refused("The independent archive did not prove the former replication credential's expected access.");
        }
        finally
        {
            foreach (var certificate in authority) certificate.Dispose();
        }
    }

    internal static async Task<string?> ReadBackupArchiveKeyAsync(DockerClient docker, string id, string sourceBucket,
        SiloArchiveIdentity archive, CancellationToken cancellationToken)
    {
        var rules = await docker.ExecSiloScriptAsync(id, SiloRuntimeProfile.ReadReplicationRulesScript(sourceBucket), cancellationToken)
            .ConfigureAwait(false);
        var configured = ParseArchiveControl(rules, "replication-rules", "rules");
        if (configured["config"]?["Rules"] is null or JsonArray { Count: 0 })
            return null;
        var targets = await docker.ExecSiloScriptAsync(id, SiloRuntimeProfile.ReadReplicationTargetsScript(sourceBucket), cancellationToken)
            .ConfigureAwait(false);
        if (targets.ExitCode != 0) return null;
        var targetDocument = ParseArchiveControl(targets, "replication-targets", "targets");
        var remote = targetDocument["remoteTargets"];
        var key = remote is JsonArray { Count: 1 } ? (string?)remote[0]?["credentials"]?["accessKey"] : null;
        if (!SiloBackupPoint.ValidArchiveKey(key))
            throw InstallerException.Refused("The protected backup cannot bind the former archive replication user.");
        RequireQualifiedArchiveRule(configured, targetDocument, sourceBucket,
            new(string.Empty, archive.Bucket, archive.Endpoint, archive.AuthoritySha256, key!), enabled: null);
        return key;
    }

    private static async Task<string> RequireQualifiedArchiveRuleAsync(DockerClient docker, string id, string sourceBucket,
        SiloArchiveRetirement archive, bool? enabled, CancellationToken cancellationToken)
    {
        var settings = await docker.ExecSiloScriptAsync(id, SiloRuntimeProfile.ReadReplicationRulesScript(sourceBucket), cancellationToken)
            .ConfigureAwait(false);
        var targets = await docker.ExecSiloScriptAsync(id, SiloRuntimeProfile.ReadReplicationTargetsScript(sourceBucket), cancellationToken)
            .ConfigureAwait(false);
        var ruleDocument = ParseArchiveControl(settings, "replication-rules", "rules");
        var targetDocument = ParseArchiveControl(targets, "replication-targets", "targets");
        return RequireQualifiedArchiveRule(ruleDocument, targetDocument, sourceBucket, archive, enabled);
    }

    private static string RequireQualifiedArchiveRule(JsonNode ruleDocument, JsonNode targetDocument, string sourceBucket,
        SiloArchiveRetirement archive, bool? enabled)
    {
        if (ruleDocument["config"]?["Rules"] is not JsonArray { Count: 1 } rules ||
            targetDocument["remoteTargets"] is not JsonArray { Count: 1 } remotes)
            throw InstallerException.Refused("The source must have exactly one qualified native archive rule and target.");
        var rule = rules[0]!;
        var remote = remotes[0]!;
        var status = (string?)rule["Status"];
        var key = (string?)remote["credentials"]?["accessKey"];
        var destination = (string?)rule["Destination"]?["Bucket"];
        if ((string?)rule["ID"] != NativeArchiveRule || (int?)rule["Priority"] != 1 ||
            status is not ("Enabled" or "Disabled") || enabled is { } on && status != (on ? "Enabled" : "Disabled") ||
            !JsonNode.DeepEquals(rule["DeleteMarkerReplication"], JsonNode.Parse("""{"Status":"Disabled"}""")) ||
            !JsonNode.DeepEquals(rule["DeleteReplication"], JsonNode.Parse("""{"Status":"Disabled"}""")) ||
            !JsonNode.DeepEquals(rule["ExistingObjectReplication"], JsonNode.Parse("""{"Status":"Enabled"}""")) ||
            !JsonNode.DeepEquals(rule["SourceSelectionCriteria"], JsonNode.Parse("""{"ReplicaModifications":{"Status":"Disabled"}}""")) ||
            !JsonNode.DeepEquals(rule["Filter"], JsonNode.Parse("""{"And":{},"Tag":{}}""")) ||
            rule["Destination"] is not JsonObject { Count: 1 } || string.IsNullOrWhiteSpace(destination) ||
            destination != (string?)remote["arn"] || (string?)remote["sourcebucket"] != sourceBucket ||
            (string?)remote["targetbucket"] != archive.Bucket || key != archive.FormerReplicationKey ||
            !string.Equals((string?)remote["endpoint"], new Uri(archive.Endpoint).Authority, StringComparison.OrdinalIgnoreCase) ||
            (bool?)remote["secure"] != true || (string?)remote["path"] != "on" ||
            (bool?)remote["disableProxy"] != true || (bool?)remote["replicationSync"] != false)
            throw InstallerException.Refused("The installed replication rule, route or credential differs from the qualified archive profile.");
        return status;
    }

    internal static async Task RetireArchiveRuleAsync(SiloCommandRequest request, DockerClient docker, string id,
        InstallationPaths paths, string sourceBucket, SiloArchiveRetirement archive, CancellationToken cancellationToken)
    {
        if (await RequireQualifiedArchiveRuleAsync(docker, id, sourceBucket, archive, enabled: null, cancellationToken)
                .ConfigureAwait(false) == "Enabled")
        {
            var disabled = await docker.ExecSiloScriptAsync(id, SiloRuntimeProfile.DisableArchiveRuleScript(sourceBucket), cancellationToken)
                .ConfigureAwait(false);
            _ = SiloRuntimeProfile.ParseScriptResult(disabled, "disabled", "formerly active replication rule");
        }
        await RequireQualifiedArchiveRuleAsync(docker, id, sourceBucket, archive, enabled: false, cancellationToken).ConfigureAwait(false);
        await RequireArchiveCredentialDisabledAsync(request, docker, id, archive, cancellationToken, revoke: true).ConfigureAwait(false);
        await ProveArchiveAccessAsync(request, paths, archive, revoked: true, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task RequireArchiveCredentialDisabledAsync(SiloCommandRequest request, DockerClient docker, string id,
        SiloArchiveRetirement archive, CancellationToken cancellationToken, bool revoke = false)
    {
        var (access, secret) = SiloArchiveProbe.ReadCredential(request.ArchiveAdminCredentialFile!);
        var user = await docker.ExecSiloScriptAsync(id, SiloRuntimeProfile.ProveArchiveCredentialRevokedScript(
            new Uri(archive.Endpoint), access, secret, archive.FormerReplicationKey, revoke), cancellationToken).ConfigureAwait(false);
        var proof = ParseArchiveControl(user, "archive-user", "user");
        if ((string?)proof["userStatus"] != "disabled" ||
            (string?)proof["policyName"] != $"hvo-{archive.StoreId}-replication" ||
            proof["memberOf"] is JsonArray { Count: > 0 })
            throw InstallerException.Refused("The archive did not prove retirement of its dedicated replication user.");
    }

    internal static async Task ClearFrozenArchiveRuleAsync(DockerClient docker, ComposeFiles compose, string stage,
        string siloName, string dataRoot, SiloImageIdentity image, string bucket, CancellationToken cancellationToken)
    {
        var cleared = Path.Combine(stage, "copied-rule-cleared.json");
        if (File.Exists(cleared)) return;
        var overlay = Path.Combine(stage, "isolated-silo.yml");
        SafeFileSystem.WriteTextAtomic(overlay, """
            services:
              silo:
                network_mode: none
                networks: !reset []
                restart: "no"
            """);
        var existing = await docker.InspectContainerAsync(siloName, cancellationToken).ConfigureAwait(false);
        if (existing.Exists)
            await docker.RequireIsolatedSiloAsync(siloName, image, dataRoot, cancellationToken).ConfigureAwait(false);
        await docker.ComposeAsync(compose.ComposeFile, compose.EnvironmentFile, compose.ProjectName,
            ["up", "--detach", "--no-deps", "--no-recreate", SiloRuntimeProfile.ServiceName], cancellationToken, overlay)
            .ConfigureAwait(false);
        await docker.RequireIsolatedSiloAsync(siloName, image, dataRoot, cancellationToken).ConfigureAwait(false);
        var observed = await docker.InspectContainerAsync(siloName, cancellationToken).ConfigureAwait(false);
        if (observed is not { Running: true, ContainerId: { } id, ProcessId: > 0 })
            throw InstallerException.Refused("The isolated restored Silo did not start.");
        await docker.WaitForSiloHealthyAsync(siloName, TimeSpan.FromMinutes(2), cancellationToken).ConfigureAwait(false);
        var state = await docker.ExecSiloScriptAsync(id, SiloRuntimeProfile.ReadReplicationRulesScript(bucket), cancellationToken)
            .ConfigureAwait(false);
        if (ParseArchiveControl(state, "replication-rules", "rules")["config"]?["Rules"] is JsonArray { Count: > 0 })
        {
            var result = await docker.ExecSiloScriptAsync(id, SiloRuntimeProfile.ClearArchiveRuleScript(bucket), cancellationToken)
                .ConfigureAwait(false);
            _ = SiloRuntimeProfile.ParseScriptResult(result, "cleared", "copied archive replication rule removal");
        }
        await docker.RetireContainerAsync(id, observed.ProcessId.Value, cancellationToken).ConfigureAwait(false);
        WriteRecoveryFile(cleared, new { image.ImageId, bucket });
    }

    private static async Task<JsonObject> ReadTakeoverArchiveReceiptAsync(SiloCommandRequest request, SiloBackupPoint cutoff,
        SiloArchiveRetirement archive,
        CancellationToken cancellationToken)
    {
        var receipt = await ReadRecoveryFileAsync<JsonObject>(request.ArchiveReceiptFile!, cancellationToken,
            request.ArchiveReceiptSha256).ConfigureAwait(false);
        if ((string?)receipt["storeId"] != archive.StoreId || (string?)receipt["bucket"] != archive.Bucket ||
            (long?)receipt["receiptGeneration"] is not { } generation || generation < 1 || generation > cutoff.Generation ||
            (long?)receipt["receiptSequence"] is not (>= 1 and <= 999_999_999_999) ||
            !SiloBackupPoint.Digest((string?)receipt["receiptSha256"]) || !SiloBackupPoint.ValidVersionId((string?)receipt["receiptVersionId"]))
            throw InstallerException.Refused("The authenticated archive receipt does not bind this sealed writer and archive.");
        return receipt;
    }

    private static async Task<string> StageArchiveTakeoverInputAsync(SiloCommandRequest request, InstallationPaths paths, string stage,
        string? retirementRoot, SiloRetirementProof? retired, SiloBackupPoint cutoff, JsonObject receipt,
        string? lostSourceDaemonId, CancellationToken cancellationToken)
    {
        var input = Path.Combine(stage, "archive-takeover");
        SafeFileSystem.CreateOwnerDirectory(input);
        try
        {
            ClearArchiveTakeoverSecrets(input);
            if (retired is not null)
            {
                var survivor = retired.SurvivingStores.SingleOrDefault(store => store.RelativePath == SiloPublicationDatabase);
                if (survivor?.SnapshotFile is not { } snapshot || Path.GetFileName(snapshot) != snapshot || !SiloBackupPoint.Digest(survivor.Sha256))
                    throw InstallerException.Refused("The archived journal requires the retired writer's committed operation evidence.");
                var digest = await SafeFileSystem.CopyPrivateFileAsync(Path.Combine(retirementRoot!, snapshot),
                    Path.Combine(input, "retired.db"), cancellationToken).ConfigureAwait(false);
                if (digest != survivor.Sha256)
                    throw InstallerException.Refused("The retired publication state failed its authenticated digest.");
            }
            var (admin, secret) = SiloArchiveProbe.ReadCredential(request.ArchiveAdminCredentialFile!);
            SafeFileSystem.WriteTextAtomic(Path.Combine(input, "archive-admin"), $"{admin}\n{secret}\n");
            foreach (var key in new[] { "root-user", "root-password" })
            {
                var value = await ReadSecretAsync(Path.Combine(SiloRuntimeProfile.RootSecretsDirectory(paths), key), cancellationToken)
                    .ConfigureAwait(false);
                SafeFileSystem.WriteTextAtomic(Path.Combine(input, key), value);
            }
            WriteRecoveryFile(Path.Combine(input, "input.json"), new
            {
                cutoff.Generation,
                cutoff.Sequence,
                cutoff.HeadSha256,
                cutoff.HeadVersionId,
                lostSourceDaemonId,
                Receipt = receipt
            });
            return input;
        }
        catch
        {
            ClearArchiveTakeoverSecrets(input);
            throw;
        }
    }

    private static void ClearArchiveTakeoverSecrets(string input)
    {
        foreach (var name in new[] { "archive-admin", "root-user", "root-password", "retired.db", "input.json" })
            File.Delete(Path.Combine(input, name));
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "The best-effort replication hold must preserve the original verification failure.")]
    internal static async Task ResumeVerifiedArchiveAsync(SiloCommandRequest request, DockerClient docker, string siloId,
        InstallationPaths paths, string sourceBucket, string stage, int generation, SiloArchiveRetirement archive,
        SiloActivationIntent intent, CancellationToken cancellationToken)
    {
        var endpoint = new Uri(archive.Endpoint);
        var (admin, adminSecret) = SiloArchiveProbe.ReadCredential(request.ArchiveAdminCredentialFile!);
        var (key, secret) = SiloArchiveProbe.ReadCredential(request.ReplacementReplicationCredentialFile!);
        var reader = await ReadSecretAsync(Path.Combine(paths.ConfigRoot, "secrets", "CameraAgent__SiloArchive__AccessKey"),
            cancellationToken).ConfigureAwait(false);
        if (key != intent.ReplacementReplicationKey || key == admin || key == reader || key == archive.FormerReplicationKey)
            throw InstallerException.Refused("Replacement replication requires a fresh dedicated archive user.");
        var policy = $"hvo-{archive.StoreId}-replication";
        var former = await RunAsync(SiloRuntimeProfile.ProveArchiveCredentialRevokedScript(endpoint, admin, adminSecret,
            archive.FormerReplicationKey, revoke: false)).ConfigureAwait(false);
        if ((string?)ParseArchiveControl(former, "archive-user", "user")["userStatus"] != "disabled")
            throw InstallerException.Refused("The retired archive credential is no longer disabled.");

        var role = await RunAsync(SiloRuntimeProfile.ReadArchiveRoleScript(endpoint, admin, adminSecret, key, policy, archive.Bucket))
            .ConfigureAwait(false);
        var user = ParseArchiveControl(role, "archive-role", "user");
        var configuredPolicy = ParseArchiveControl(role, "archive-role", "policy")["policyInfo"]?["Policy"];
        var outbound = ParseArchiveControl(role, "archive-role", "rules")["config"]?["Rules"];
        if ((string?)user["userStatus"] != "enabled" || (string?)user["policyName"] is { Length: > 0 } name && name != policy ||
            user["memberOf"] is JsonArray { Count: > 0 } || outbound is not (null or JsonArray { Count: 0 }) ||
            !QualifiedReplicationPolicy(configuredPolicy, archive.Bucket))
            throw InstallerException.Refused("The replacement archive user or bucket policy is outside the qualified replication scope.");

        var native = archive with { FormerReplicationKey = key };
        var verifiedPath = Path.Combine(stage, "replication-verified.json");
        if (File.Exists(verifiedPath))
        {
            if (await ReadRecoveryFileAsync<SiloActivationIntent>(verifiedPath, cancellationToken).ConfigureAwait(false) != intent)
                throw InstallerException.Refused("The recorded replication verification names a different takeover.");
            await RequireQualifiedArchiveRuleAsync(docker, siloId, sourceBucket, native, enabled: true, cancellationToken).ConfigureAwait(false);
            return;
        }
        var baselinePath = Path.Combine(stage, "archive-version-baseline.json");
        IReadOnlyList<SiloBackupVersion> baseline;
        if (File.Exists(baselinePath))
        {
            baseline = await ReadRecoveryFileAsync<SiloBackupVersion[]>(baselinePath, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var versions = await InventoryAsync().ConfigureAwait(false);
            baseline = await HashArchiveVersionsAsync(versions).ConfigureAwait(false);
            WriteRecoveryFile(baselinePath, baseline);
        }

        var rule = await RunAsync(SiloRuntimeProfile.ReadReplicationRulesScript(sourceBucket)).ConfigureAwait(false);
        var rules = ParseArchiveControl(rule, "replication-rules", "rules")["config"]?["Rules"];
        var install = rules is null or JsonArray { Count: 0 };
        if (!install)
            await RequireQualifiedArchiveRuleAsync(docker, siloId, sourceBucket, native, enabled: null, cancellationToken).ConfigureAwait(false);

        var localList = await RunAsync(SiloRuntimeProfile.BackupInventoryScript(sourceBucket)).ConfigureAwait(false);
        if (localList.ExitCode != 0) throw InstallerException.Refused("The replacement Silo version listing is unavailable.");
        var local = SiloBackupInventory.ParseVersions(localList.StandardOutput).ToHashSet();
        var firstKey = FormattableString.Invariant($"j/g{generation:D6}/000000000001.json");
        var opening = local.SingleOrDefault(version => version.Key == firstKey && !version.DeleteMarker)
            ?? throw InstallerException.Refused("The replacement has no exact new generation opening.");
        var openingHash = await RunAsync(SiloRuntimeProfile.BackupVersionHashesScript(sourceBucket, [opening])).ConfigureAwait(false);
        var sha = openingHash.StandardOutput.Trim();
        if (openingHash.ExitCode != 0 || !SiloBackupPoint.Digest(sha))
            throw InstallerException.Refused("The replacement generation opening is unreadable.");

        WriteRecoveryFile(Path.Combine(stage, "replication-intent.json"), intent);
        try
        {
            var enabled = await RunAsync(SiloRuntimeProfile.EnableArchiveRuleScript(sourceBucket, archive.Bucket, endpoint,
                admin, adminSecret, key, secret, policy, install, attachPolicy: (string?)user["policyName"] != policy)).ConfigureAwait(false);
            _ = SiloRuntimeProfile.ParseScriptResult(enabled, "enabled", "replacement replication rule");
            await RequireQualifiedArchiveRuleAsync(docker, siloId, sourceBucket, native, enabled: true, cancellationToken).ConfigureAwait(false);
            var exported = await RunAsync(SiloRuntimeProfile.ReadReplicationTargetsScript(sourceBucket)).ConfigureAwait(false);
            var arn = (string?)ParseArchiveControl(exported, "replication-targets", "targets")["remoteTargets"]?[0]?["arn"];
            if (arn is null || arn.Length > 256 || !arn.StartsWith("arn:", StringComparison.Ordinal) ||
                !arn.All(static c => char.IsAsciiLetterOrDigit(c) || c is ':' or '-' or '.'))
                throw InstallerException.Refused("The replacement replication target has an invalid ARN.");

            if (!(await InventoryAsync().ConfigureAwait(false)).Contains(opening))
            {
                var resync = await RunAsync(SiloRuntimeProfile.ArchiveResyncScript(sourceBucket, arn)).ConfigureAwait(false);
                _ = SiloRuntimeProfile.ParseScriptResult(resync, "resync", "replacement replication catch-up");
            }
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromMinutes(3));
            var expected = baseline.Select(static item => item with { Sha256 = null }).ToHashSet();
            IReadOnlyList<SiloBackupVersion> after;
            while (true)
            {
                limit.Token.ThrowIfCancellationRequested();
                after = await InventoryAsync().ConfigureAwait(false);
                if (after.Contains(opening)) break;
                await Task.Delay(TimeSpan.FromSeconds(2), limit.Token).ConfigureAwait(false);
            }
            var actual = after.ToHashSet();
            if (actual.Count != after.Count || !expected.IsSubsetOf(actual) ||
                actual.Except(expected).Any(item => item.DeleteMarker || !local.Contains(item)))
                throw InstallerException.Refused("The archive lost a retained version or exposed an unexpected duplicate after replication resumed.");
            var verified = await HashArchiveVersionsAsync([.. baseline.Select(static item => item with { Sha256 = null }), opening])
                .ConfigureAwait(false);
            if (!baseline.SequenceEqual(verified.Take(baseline.Count)) || verified[^1].Sha256 != sha)
                throw InstallerException.Refused("The resumed archive failed exact version and receipt readback.");
            await ProveArchiveAccessAsync(request, paths, archive, revoked: true, cancellationToken).ConfigureAwait(false);
            SafeFileSystem.WriteTextAtomic(Path.Combine(paths.ConfigRoot, "secrets", "CameraAgent__SiloArchive__ReplicationEnabled"), "true");
            WriteRecoveryFile(verifiedPath, intent);
        }
        catch
        {
            try
            {
                var held = await docker.ExecSiloScriptAsync(siloId, SiloRuntimeProfile.DisableArchiveRuleScript(sourceBucket), CancellationToken.None)
                    .ConfigureAwait(false);
                _ = SiloRuntimeProfile.ParseScriptResult(held, "disabled", "replacement replication hold after failed verification");
            }
            catch
            {
                // Preserve the verification failure that prevented the recovery from completing.
            }
            throw;
        }

        Task<ProcessResult> RunAsync(string script) => docker.ExecSiloScriptAsync(siloId, script, cancellationToken);

        async Task<IReadOnlyList<SiloBackupVersion>> InventoryAsync()
        {
            var result = await RunAsync(SiloRuntimeProfile.ArchiveVersionsScript(endpoint, admin, adminSecret, archive.Bucket)).ConfigureAwait(false);
            if (result.ExitCode != 0)
                throw InstallerException.Refused("The independent archive cannot provide an exact version census.");
            return SiloBackupInventory.ParseVersions(result.StandardOutput);
        }

        async Task<IReadOnlyList<SiloBackupVersion>> HashArchiveVersionsAsync(IEnumerable<SiloBackupVersion> versions)
        {
            var checkedVersions = new List<SiloBackupVersion>();
            foreach (var batch in versions.Chunk(128))
            {
                var objects = batch.Where(static version => !version.DeleteMarker).ToArray();
                if (objects.Length == 0)
                {
                    checkedVersions.AddRange(batch);
                    continue;
                }
                var result = await RunAsync(SiloRuntimeProfile.ArchiveVersionHashesScript(endpoint, admin, adminSecret, archive.Bucket, objects))
                    .ConfigureAwait(false);
                var hashes = result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (result.ExitCode != 0 || hashes.Length != objects.Length || hashes.Any(static hash => !SiloBackupPoint.Digest(hash)))
                    throw InstallerException.Refused("The archive could not reverify its retained exact versions.");
                var index = 0;
                foreach (var version in batch)
                    checkedVersions.Add(version.DeleteMarker ? version : version with { Sha256 = hashes[index++] });
            }
            return checkedVersions;
        }
    }

    private static bool QualifiedReplicationPolicy(JsonNode? policy, string bucket)
    {
        var resource = $"arn:aws:s3:::{bucket}";
        var objects = resource + "/*";
        (string Effect, string[] Actions, string[] Resources)[] expected =
        [
            ("Allow", ["s3:GetBucketVersioning", "s3:GetBucketLocation", "s3:ListBucket", "s3:GetBucketObjectLockConfiguration",
                "s3:GetReplicationConfiguration", "s3:ListBucketMultipartUploads"], [resource]),
            ("Allow", ["s3:GetObject", "s3:GetObjectVersion", "s3:PutObject", "s3:ReplicateObject", "s3:ReplicateTags",
                "s3:AbortMultipartUpload", "s3:GetObjectVersionTagging"], [objects]),
            ("Deny", ["s3:DeleteObject", "s3:DeleteObjectVersion", "s3:ReplicateDelete", "s3:PutLifecycleConfiguration",
                "s3:PutObjectRetention", "s3:PutObjectLegalHold", "s3:BypassGovernanceRetention"], [resource, objects]),
            ("Deny", ["s3:PutObject", "s3:ReplicateObject", "s3:ReplicateTags"],
                [resource + "/meta/archive.v1.json", resource + "/meta/archive-expiry/*", resource + "/meta/recovery-witness/*"])
        ];
        return (string?)policy?["Version"] == "2012-10-17" && policy?["Statement"] is JsonArray { Count: 4 } statements &&
            expected.All(row => statements.Any(statement => statement is JsonObject { Count: 3 } &&
                (string?)statement["Effect"] == row.Effect && Matches(statement["Action"], row.Actions) &&
                Matches(statement["Resource"], row.Resources)));

        static bool Matches(JsonNode? node, string[] expected) => node is JsonArray values && values.Count == expected.Length &&
            values.Select(static value => (string?)value).ToHashSet(StringComparer.Ordinal).SetEquals(expected);
    }

    private static JsonNode ParseArchiveControl(ProcessResult result, string outcome, string property)
    {
        var data = SiloRuntimeProfile.ParseScriptResult(result, outcome, outcome).GetProperty(property).GetString()!;
        return JsonNode.Parse(Convert.FromBase64String(data)) ??
            throw InstallerException.Refused("Stock Silo returned an empty archive control record.");
    }
}
