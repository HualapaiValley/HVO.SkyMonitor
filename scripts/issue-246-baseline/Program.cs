using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

const string ExpectedSourceHead = "909b8e50ad9ccfbaf6bcd0ecb9ff5773b556195c";
const string ExpectedProductionRevision = "f72da9adcace56f207f69a6aa370cecdc7dc13ad";
const string ExpectedSummarySha256 = "6C398B69A6D2DB9C0C804DFFD9965C0C39A6D36BE4174B95080159F7D74A8C96";
const string ExpectedHarnessSha256 = "91F8706553B6B178E23FF5712F17828F99C68903001FC65B954BC41B8D26BE19";
const string ExpectedEnvironmentSha256 = "A18F054C05BEC238D7B50BC88965E9D2A38C9F7FE8855A1BDEC3585FD423873A";
const string ExpectedWorkloadSha256 = "05ADB4D0C05976C4E6908252B6CA88CB8E95FA7A6B65AAF83EF407B06952ED99";
const string SummaryName = "baseline-five-trial-summary.json";
const string EvidenceName = "central-artifact-retention-evidence.json";
const int TrialCount = 5;

if (args.Length != 2 || args.Any(arg => string.IsNullOrEmpty(arg) || arg.StartsWith('-')))
{
    Console.Error.WriteLine("Usage: issue-246:validate-baseline <baseline-five-trial-summary.json> <baseline-five-trial-manifest.json>");
    return 2;
}

try
{
    var summaryPath = Path.GetFullPath(args[0]);
    var manifestPath = Path.GetFullPath(args[1]);
    foreach (var path in new[] { summaryPath, manifestPath })
    {
        RejectLinks(path);
        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"Baseline input is missing or is not a file: {path}");
            return 2;
        }
    }

    var directory = Path.GetDirectoryName(manifestPath)!;
    if (!string.Equals(summaryPath, Path.Combine(directory, SummaryName), StringComparison.Ordinal))
    {
        throw new InvalidDataException($"The supplied summary must be the manifest's {SummaryName} member.");
    }

    var summaryBytes = ReadFile(summaryPath);
    var summary = ParseObject(summaryBytes, SummaryName);
    ExpectText(summary, "Schema", "hvo-issue-246-five-trial-summary-v1");
    ExpectIssue(summary);
    ExpectText(summary, "Phase", "baseline");
    ExpectHash(summary, "SourceHead", ExpectedSourceHead);
    ExpectHash(summary, "ProductionRevision", ExpectedProductionRevision);
    ExpectHash(summary, "HarnessSha256", ExpectedHarnessSha256);
    var environmentHash = Text(summary, "EnvironmentFingerprintSha256");
    ExpectHash(summary, "WorkloadSha256", ExpectedWorkloadSha256);
    if (ReadInteger(summary, "TrialCount") != TrialCount)
    {
        throw new InvalidDataException("The reviewed summary requires TrialCount = 5.");
    }

    var manifest = ParseObject(ReadFile(manifestPath), manifestPath);
    ExpectText(manifest, "Schema", "hvo-issue-246-five-trial-manifest-v1");
    var source = Property(manifest, "Source", JsonValueKind.Object);
    ExpectHash(source, "Head", ExpectedSourceHead);
    var manifestTrial = ReadInteger(source, "Trial");
    if (manifestTrial is < 1 or > TrialCount)
    {
        throw new InvalidDataException("Manifest Source.Trial must be in the range 1 through 5.");
    }

    var files = ReadMembers(manifest, 1 + 2 * TrialCount);
    var summaryFingerprint = Fingerprint.Of(summaryBytes);
    CheckMember(GetMember(files, SummaryName), SummaryName, summaryFingerprint);
    for (var trial = 1; trial <= TrialCount; trial++)
    {
        var runId = FormattableString.Invariant($"trial-{trial}");
        JsonElement trialSource;
        try
        {
            trialSource = ValidateTrial(directory, runId, trial, files, summary);
        }
        catch (Exception exception) when (exception is InvalidDataException or OverflowException)
        {
            throw new InvalidDataException($"{runId}: {exception.Message}", exception);
        }
        if (trial == manifestTrial && !JsonElement.DeepEquals(source, trialSource))
        {
            throw new InvalidDataException($"Aggregate manifest Source differs from {runId}.");
        }
    }

    // The manifest supplies checksums for its members. Only the independently
    // reviewed digest can authenticate the summary, even in a self-consistent bundle.
    if (!string.Equals(summaryFingerprint.Sha256, ExpectedSummarySha256, StringComparison.Ordinal)
        || !string.Equals(environmentHash, ExpectedEnvironmentSha256, StringComparison.OrdinalIgnoreCase))
    {
        throw new InvalidDataException(
            $"Reviewed baseline mismatch. Summary SHA-256 expected {ExpectedSummarySha256}, observed {summaryFingerprint.Sha256}. "
            + $"EnvironmentFingerprintSha256 expected {ExpectedEnvironmentSha256}, observed {environmentHash}.");
    }
}
catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException
    or ArgumentException or JsonException or InvalidOperationException or OverflowException)
{
    Console.Error.WriteLine($"Issue #246 baseline validation failed: {exception.Message}");
    return 1;
}

Console.WriteLine($"Issue #246 reviewed baseline validated: source={ExpectedSourceHead}, summary_sha256={ExpectedSummarySha256}");
return 0;

static JsonElement ValidateTrial(string directory, string runId, int trial, Dictionary<string, JsonElement> files, JsonElement summary)
{
    // Build paths only from the five known trial IDs and literal file names.
    var evidenceName = $"{runId}/{EvidenceName}";
    var manifestName = $"{runId}/manifest.json";
    var evidenceBytes = ReadMember(directory, files, evidenceName, out var fingerprint);
    var manifestBytes = ReadMember(directory, files, manifestName, out _);

    var evidence = ParseObject(evidenceBytes, evidenceName);
    ExpectText(evidence, "Schema", "hvo-issue-246-central-artifact-retention-evidence-v1");
    ExpectIssue(evidence);
    ExpectText(evidence, "Phase", "baseline");
    ExpectHash(evidence, "ProductionRevision", ExpectedProductionRevision);
    ExpectHash(evidence, "HarnessSha256", ExpectedHarnessSha256);
    CheckEnvironment(Property(evidence, "Environment", JsonValueKind.Object), Text(summary, "EnvironmentFingerprintSha256"));
    var workload = Property(evidence, "Workload", JsonValueKind.Object);
    // The original evidence writer hashed the exact indented JSON slice.
    if (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(workload.GetRawText()))) != ExpectedWorkloadSha256)
    {
        throw new InvalidDataException($"{evidenceName} Workload SHA-256 mismatch.");
    }

    var source = Property(evidence, "Source", JsonValueKind.Object);
    ExpectHash(source, "Head", ExpectedSourceHead);
    if (ReadInteger(source, "Trial") != trial)
    {
        throw new InvalidDataException($"{evidenceName} Source.Trial must match {runId}.");
    }
    ExpectText(source, "RunId", runId);
    ExpectText(source, "Claimability", "clean-source-attributed-review-required");
    // RequestedRevision was a Git revision expression. Head is the resolved commit.
    if (string.IsNullOrWhiteSpace(Property(source, "RequestedRevision", JsonValueKind.String).GetString()))
    {
        throw new InvalidDataException($"{evidenceName} Source.RequestedRevision is empty.");
    }
    Property(source, "Dirty", JsonValueKind.False);
    var correctness = Property(evidence, "Correctness", JsonValueKind.Object);
    Property(correctness, "ExactPreDeleteLengthAndSha256", JsonValueKind.True);
    Property(correctness, "DistinctObjectsPerOperation", JsonValueKind.True);
    ExpectText(correctness, "FinalSqlState", "Expired/retention.expired");
    ExpectText(correctness, "FinalObjectState", "absent");

    var manifest = ParseObject(manifestBytes, manifestName);
    ExpectText(manifest, "Schema", "hvo-issue-246-evidence-manifest-v1");
    if (!JsonElement.DeepEquals(Property(manifest, "Source", JsonValueKind.Object), source))
    {
        throw new InvalidDataException($"{manifestName} Source differs from its trial evidence.");
    }
    CheckMember(GetMember(ReadMembers(manifest, 1), EvidenceName), EvidenceName, fingerprint);
    TrialMeasurements.Check(summary, evidence, trial, TrialCount);
    return source;
}

static Dictionary<string, JsonElement> ReadMembers(JsonElement manifest, int count)
{
    RejectUnknownProperties(manifest, ["Schema", "Source", "Files"]);
    var entries = Property(manifest, "Files", JsonValueKind.Array);
    if (entries.GetArrayLength() != count)
    {
        throw new InvalidDataException($"The manifest must contain exactly {count} members.");
    }
    var files = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
    foreach (var entry in entries.EnumerateArray())
    {
        var name = Property(entry, "Name", JsonValueKind.String).GetString()!;
        RejectUnknownProperties(entry, ["Name", "ByteLength", "Sha256"]);
        if (!files.TryAdd(name, entry))
        {
            throw new InvalidDataException($"Duplicate manifest member: {name}");
        }
    }
    return files;
}

static JsonElement GetMember(Dictionary<string, JsonElement> files, string name)
    => files.TryGetValue(name, out var entry)
        ? entry : throw new InvalidDataException($"Missing reviewed manifest member: {name}");

static void CheckEnvironment(JsonElement environment, string summaryHash)
{
    ExpectHash(environment, "EnvironmentFingerprintSha256", summaryHash);
    ExpectText(environment, "Configuration", "Release");
    var memory = ReadInteger(environment, "TotalMemoryBytes");
    var processors = ReadInteger(environment, "ProcessorCount");
    if (memory <= 0 || memory % 1024 != 0 || processors <= 0)
    {
        throw new InvalidDataException("Invalid environment TotalMemoryBytes or ProcessorCount.");
    }
    if (!environment.TryGetProperty("ServerGc", out var gc) || gc.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
    {
        throw new InvalidDataException("Environment ServerGc must be a boolean.");
    }
    // CaptureEnvironmentAsync used the original /proc/meminfo KiB count.
    var identity = string.Join('|', Text(environment, "OperatingSystem"), Text(environment, "Framework"),
        Text(environment, "Architecture"), processors.ToString(CultureInfo.InvariantCulture), gc.GetBoolean().ToString(),
        "Release", Text(environment, "CpuModel"), (memory / 1024).ToString(CultureInfo.InvariantCulture),
        Text(environment, "PinnedSdkVersion"), Text(environment, "ExecutingSdkVersion"),
        Text(environment, "DockerServerVersion"), Text(environment, "SqlServerImage"), Text(environment, "MinioImage"));
    ExpectHash(environment, "EnvironmentFingerprintSha256", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))));
}

static byte[] ReadMember(string directory, Dictionary<string, JsonElement> files, string name, out Fingerprint actual)
{
    var entry = GetMember(files, name);
    var bytes = ReadFile(Path.Combine(directory, name), ReadInteger(entry, "ByteLength"));
    actual = Fingerprint.Of(bytes);
    CheckMember(entry, name, actual);
    return bytes;
}

static void CheckMember(JsonElement entry, string name, Fingerprint actual)
{
    if (ReadInteger(entry, "ByteLength") != actual.Length)
    {
        throw new InvalidDataException($"ByteLength mismatch for {name}.");
    }
    if (!string.Equals(Property(entry, "Sha256", JsonValueKind.String).GetString(), actual.Sha256, StringComparison.OrdinalIgnoreCase))
    {
        throw new InvalidDataException($"Sha256 mismatch for {name}.");
    }
}

static void RejectLinks(string path)
{
    for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
    {
        if (new FileInfo(current).LinkTarget is not null)
        {
            throw new InvalidDataException($"Symbolic link in baseline path: {current}");
        }
    }
}

static byte[] ReadFile(string path, long? expectedLength = null)
{
    RejectLinks(path);
    var info = new FileInfo(path);
    if (!info.Exists || info.Length == 0)
    {
        throw new InvalidDataException($"Missing or empty evidence file: {path}");
    }
    if (expectedLength.HasValue && info.Length != expectedLength)
    {
        throw new InvalidDataException($"ByteLength mismatch for {path}.");
    }
    return File.ReadAllBytes(path);
}

static JsonElement ParseObject(byte[] bytes, string name)
{
    try
    {
        // JsonElement otherwise defers UTF-8 decoding until a string is accessed.
        new UTF8Encoding(false, true).GetCharCount(bytes);
        var root = JsonElement.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException($"Expected a JSON object in {name}.");
        }
        return root;
    }
    catch (Exception exception) when (exception is JsonException or DecoderFallbackException)
    {
        throw new InvalidDataException($"Invalid JSON in {name}: {exception.Message}", exception);
    }
}

static void RejectUnknownProperties(JsonElement element, ReadOnlySpan<string> allowed)
{
    foreach (var field in element.EnumerateObject())
    {
        if (!allowed.Contains(field.Name))
        {
            throw new InvalidDataException($"Unexpected manifest property '{field.Name}'.");
        }
    }
}

static JsonElement Property(JsonElement element, string name, JsonValueKind kind)
{
    if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value) || value.ValueKind != kind)
    {
        throw new InvalidDataException($"Missing or invalid baseline property '{name}' (expected {kind}).");
    }
    return value;
}

static long ReadInteger(JsonElement element, string name)
{
    if (!Property(element, name, JsonValueKind.Number).TryGetInt64(out var number))
    {
        throw new InvalidDataException($"Baseline property '{name}' must be an Int64 integer.");
    }
    return number;
}

static void ExpectIssue(JsonElement element)
{
    if (ReadInteger(element, "Issue") != 246)
    {
        throw new InvalidDataException("Baseline Issue must equal 246.");
    }
}

static void ExpectText(JsonElement element, string name, string expected)
{
    if (!string.Equals(Text(element, name), expected, StringComparison.Ordinal))
    {
        throw new InvalidDataException($"Baseline property '{name}' must equal '{expected}'.");
    }
}

static void ExpectHash(JsonElement element, string name, string expected)
{
    if (!string.Equals(Text(element, name), expected, StringComparison.OrdinalIgnoreCase))
    {
        throw new InvalidDataException($"Baseline {name} mismatch. Expected {expected}.");
    }
}

static string Text(JsonElement element, string name) => Property(element, name, JsonValueKind.String).GetString()!;

internal readonly record struct Fingerprint(long Length, string Sha256)
{
    internal static Fingerprint Of(byte[] bytes) => new(bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes)));
}
