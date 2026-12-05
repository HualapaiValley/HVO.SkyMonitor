using System.Text.Json;
using HVO.SkyMonitor.LocalFiles;

namespace HVO.SkyMonitor.CameraAgent.Common.Silo;

/// <summary>The installed configuration pins the proof copied from the independent witnesses at takeover.</summary>
internal static class SiloLocalGenerationAuthority
{
    internal const string FileName = "writer-authority.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static ISiloGenerationWitness Read(
        PhysicalRoot root, SiloStorageBinding binding, long generation, string? expectedSha256)
    {
        if (generation == 1)
            return SiloNoAuthorityEvidence.Instance;
        var path = root.Resolve(FileName);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is < 1 or > SiloJson.MaximumMetadataObjectBytes)
            throw Refused();
        var bytes = new byte[checked((int)file.Length)];
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1 || SiloHash.Sha256(bytes) != expectedSha256)
            throw Refused();
        var proof = JsonSerializer.Deserialize<SiloGenerationEvidence>(bytes, Json);
        if (proof is null || proof.Highest != generation || proof.Complete is not { Count: >= 2 } ||
            proof.Complete.SingleOrDefault(record => record.Generation == generation) is not { } current ||
            !proof.Complete.Any(static record => record.Generation == 1) ||
            proof.Complete.Any(record => record.Generation > generation) ||
            proof.Complete.Select(static record => record.Generation).Distinct().Count() != proof.Complete.Count)
            throw Refused();
        foreach (var record in proof.Complete)
            record.Validate(binding.BindingId, current.SetId, record.Generation, current.Members);
        return proof;
    }

    internal static async ValueTask<string> WriteAsync(
        PhysicalRoot root, SiloGenerationEvidence evidence, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(evidence, Json);
        if (bytes.Length > SiloJson.MaximumMetadataObjectBytes)
            throw Refused();
        await AtomicPublisher.PublishAsync(root, FileName, PublishMode.Replace,
            (stream, token) => stream.WriteAsync(bytes, token).AsTask(), cancellationToken).ConfigureAwait(false);
        return SiloHash.Sha256(bytes);
    }

    private static SiloConflictException Refused() =>
        new("silo.writer-authority-refused", "The installed Silo writer has no valid pinned record of its independent generation witnesses.");
}
