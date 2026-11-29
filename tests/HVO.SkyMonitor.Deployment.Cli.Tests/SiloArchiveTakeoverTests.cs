using System.Text;
using System.Text.Json;
using HVO.SkyMonitor.Deployment;

namespace HVO.SkyMonitor.Deployment.Cli.Tests;

[TestClass]
[TestCategory("Unit")]
[OSCondition(OperatingSystems.Linux, IgnoreMessage = LinuxOnly.Reason)]
public sealed class SiloArchiveTakeoverTests
{
    private const string ArchiveBucket = "archive-bucket";
    private const string ReplacementKey = "replacementKey";

    [TestMethod]
    [DataRow("disabled")]
    [DataRow("refused")]
    [DataRow("transport-error")]
    public async Task VerificationFailureSurvivesReplicationHoldCleanup(string cleanup)
    {
        var root = Directory.CreateTempSubdirectory("silo-archive-takeover-");
        try
        {
            var instanceId = Guid.NewGuid();
            var paths = InstallationPaths.Create(root.FullName, instanceId, "catalog");
            var secrets = Directory.CreateDirectory(Path.Combine(paths.ConfigRoot, "secrets")).FullName;
            WritePrivateFile(secrets, "CameraAgent__SiloArchive__AccessKey", "reader-key");
            var request = new SiloCommandRequest(SiloCommandKind.ActivateRecovery, instanceId, root.FullName, false)
            {
                ArchiveAdminCredentialFile = WritePrivateFile(root.FullName, "admin", "adminKey\nfixture-secret-0123456789\n"),
                ReplacementReplicationCredentialFile = WritePrivateFile(root.FullName, "replacement", $"{ReplacementKey}\nfixture-secret-0123456789\n")
            };
            var stages = Directory.CreateDirectory(Path.Combine(root.FullName, "stage")).FullName;
            WritePrivateFile(stages, "archive-version-baseline.json", "[]");
            var archive = new CameraAgentLifecycleManager.SiloArchiveRetirement("fixture", ArchiveBucket, "https://archive.example",
                new string('a', 64), "retired-key");
            var intent = new CameraAgentLifecycleManager.SiloActivationIntent(new string('b', 64), null, "daemon", "witness",
                Guid.NewGuid(), DateTimeOffset.UnixEpoch, ReplacementReplicationKey: ReplacementKey);
            var enabled = false;
            var runner = new ScriptedDocker((args, script) =>
            {
                if (args is ["version", ..]) return ScriptedDocker.Ok("29.0");
                if (script is null) return null;
                if (script.Contains("replication-disable-failed", StringComparison.Ordinal))
                    return cleanup switch
                    {
                        "transport-error" => throw new IOException("fixture cleanup transport failed"),
                        "refused" => new(3, """{"outcome":"refused","reason":"replication-disable-failed"}""", ""),
                        _ => ScriptedDocker.Ok("""{"outcome":"disabled"}""")
                    };
                if (script.Contains("\"outcome\":\"archive-user\"", StringComparison.Ordinal))
                    return ScriptedDocker.Ok(JsonSerializer.Serialize(new { outcome = "archive-user", user = Encoded("""{"userStatus":"disabled"}""") }));
                if (script.Contains("\"outcome\":\"archive-role\"", StringComparison.Ordinal))
                    return ArchiveRole();
                if (script.Contains("\"outcome\":\"replication-rules\"", StringComparison.Ordinal))
                    return enabled
                        ? new(3, """{"outcome":"refused","reason":"replication-unreadable"}""", "")
                        : ScriptedDocker.Ok(JsonSerializer.Serialize(new { outcome = "replication-rules", rules = Encoded("{}") }));
                if (script.Contains("ls --versions", StringComparison.Ordinal))
                    return ScriptedDocker.Ok("""{"status":"success","type":"file","key":"j/g000002/000000000001.json","versionId":"opening","size":123}""");
                if (script.Contains("sha256sum", StringComparison.Ordinal))
                    return ScriptedDocker.Ok(new string('c', 64));
                if (!script.Contains("\"outcome\":\"enabled\"", StringComparison.Ordinal)) return null;
                enabled = true;
                return ScriptedDocker.Ok("""{"outcome":"enabled"}""");
            });

            var refused = await Assert.ThrowsExactlyAsync<InstallerException>(() =>
                CameraAgentLifecycleManager.ResumeVerifiedArchiveAsync(request, new DockerClient(runner), "silo", paths,
                    $"hvo-{instanceId:N}", stages, 2, archive, intent, CancellationToken.None));

            Assert.IsTrue(refused.IsRefusal, refused.Message);
            StringAssert.Contains(refused.Message, "replication-unreadable", StringComparison.Ordinal);
            Assert.IsTrue(enabled);
            Assert.ContainsSingle(runner.Calls.Where(call => call.Input?.Contains("replication-disable-failed", StringComparison.Ordinal) == true));
            Assert.IsFalse(File.Exists(Path.Combine(stages, "replication-verified.json")));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static ProcessResult ArchiveRole() => ScriptedDocker.Ok(JsonSerializer.Serialize(new
    {
        outcome = "archive-role",
        user = Encoded("""{"userStatus":"enabled"}"""),
        rules = Encoded("{}"),
        policy = Encoded("""
            {"policyInfo":{"Policy":{"Version":"2012-10-17","Statement":[
              {"Effect":"Allow","Action":["s3:GetBucketVersioning","s3:GetBucketLocation","s3:ListBucket","s3:GetBucketObjectLockConfiguration","s3:GetReplicationConfiguration","s3:ListBucketMultipartUploads"],"Resource":["arn:aws:s3:::archive-bucket"]},
              {"Effect":"Allow","Action":["s3:GetObject","s3:GetObjectVersion","s3:PutObject","s3:ReplicateObject","s3:ReplicateTags","s3:AbortMultipartUpload","s3:GetObjectVersionTagging"],"Resource":["arn:aws:s3:::archive-bucket/*"]},
              {"Effect":"Deny","Action":["s3:DeleteObject","s3:DeleteObjectVersion","s3:ReplicateDelete","s3:PutLifecycleConfiguration","s3:PutObjectRetention","s3:PutObjectLegalHold","s3:BypassGovernanceRetention"],"Resource":["arn:aws:s3:::archive-bucket","arn:aws:s3:::archive-bucket/*"]},
              {"Effect":"Deny","Action":["s3:PutObject","s3:ReplicateObject","s3:ReplicateTags"],"Resource":["arn:aws:s3:::archive-bucket/meta/archive.v1.json","arn:aws:s3:::archive-bucket/meta/archive-expiry/*","arn:aws:s3:::archive-bucket/meta/recovery-witness/*"]}
            ]}}}
            """)
    }));

    private static string Encoded(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

    private static string WritePrivateFile(string directory, string name, string content)
    {
        var path = Path.Combine(directory, name);
        SafeFileSystem.WriteTextAtomic(path, content);
        return path;
    }
}
