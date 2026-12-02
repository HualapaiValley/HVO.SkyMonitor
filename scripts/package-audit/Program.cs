using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

if (args.Length != 3)
{
    Console.Error.WriteLine("Usage: package-audit <vulnerable.json> <deprecated.json> <allowlist.json>");
    return 2;
}

Finding[] vulnerabilities;
Finding[] deprecated;
AllowlistEntry[] allowlist;
try
{
    vulnerabilities = ReadInput(args[0], json => ReadFindings(json, "vulnerabilities"));
    deprecated = ReadInput(args[1], json => ReadFindings(json, "deprecationReasons"));
    allowlist = ReadInput(args[2], ReadAllowlist);
}
catch (InvalidDataException exception)
{
    Console.Error.WriteLine($"Package audit failed: {exception.Message}");
    return 2;
}

var failures = new List<string>();
var today = DateOnly.FromDateTime(DateTime.UtcNow);

foreach (var finding in vulnerabilities)
{
    failures.Add($"vulnerable {Describe(finding)}: {string.Join(", ", finding.Details)}");
}

foreach (var entry in allowlist)
{
    if (!DateOnly.TryParseExact(entry.ExpiresOn, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var expiry))
    {
        failures.Add($"allowlist entry {entry.Id} {entry.Version} has invalid expiry '{entry.ExpiresOn}'");
    }
    else if (expiry < today)
    {
        failures.Add($"allowlist entry {entry.Id} {entry.Version} expired on {entry.ExpiresOn}");
    }

    if (string.IsNullOrWhiteSpace(entry.Reason))
    {
        failures.Add($"allowlist entry {entry.Id} {entry.Version} has no review reason");
    }
}

foreach (var finding in deprecated)
{
    var matches = allowlist.Count(item => item.Matches(finding));
    if (matches == 0)
    {
        var alternative = finding.AlternativePackage is null ? "" : $"; alternative: {finding.AlternativePackage}";
        failures.Add($"deprecated {Describe(finding)}: {string.Join(", ", finding.Details)}{alternative}");
    }
    else if (matches > 1)
    {
        failures.Add($"duplicate allowlist entries for deprecated {Describe(finding)}");
    }
}

foreach (var entry in allowlist)
{
    foreach (var project in entry.Projects)
    {
        if (!deprecated.Any(finding => entry.Matches(finding) &&
                string.Equals(finding.Project, project, StringComparison.Ordinal)))
        {
            failures.Add($"stale allowlist entry {entry.Id} {entry.Version} for {project} is no longer reported");
        }
    }
}

if (failures.Count > 0)
{
    Console.Error.WriteLine("Package audit failed:");
    foreach (var failure in failures.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
    {
        Console.Error.WriteLine($"- {failure}");
    }

    return 1;
}

Console.WriteLine(
    $"Package audit passed: no vulnerabilities; {deprecated.Length} exact deprecated package occurrences reviewed.");
return 0;

static T ReadInput<T>(string path, Func<string, T> parse)
{
    try
    {
        var json = File.ReadAllText(path, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true));
        return parse(json);
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException)
    {
        throw new InvalidDataException($"'{path}': {exception.Message}", exception);
    }
}

static AllowlistEntry[] ReadAllowlist(string json)
{
    var entries = JsonSerializer.Deserialize<AllowlistEntry[]>(json, AuditJson.Options)
        ?? throw new JsonException("Allowlist must be a JSON array.");
    for (var index = 0; index < entries.Length; index++)
    {
        var context = $"allowlist entry {index + 1}";
        var entry = entries[index] ?? throw new JsonException($"{context} must be an object.");
        RequireText(entry.Id, $"{context}.id");
        RequireText(entry.Version, $"{context}.version");
        RequireText(entry.Framework, $"{context}.framework");
        if (entry.DependencyType is not ("TopLevel" or "Transitive"))
        {
            throw new JsonException($"{context}.dependencyType must be TopLevel or Transitive.");
        }

        if (entry.Projects.Length == 0 || entry.Projects.Any(string.IsNullOrWhiteSpace))
        {
            throw new JsonException($"{context}.projects must contain non-empty project paths.");
        }

        if (entry.Projects.Distinct(StringComparer.Ordinal).Count() != entry.Projects.Length)
        {
            throw new JsonException($"{context}.projects contains duplicate project paths.");
        }

        if (entry.DeprecationReasons.Length == 0 || entry.DeprecationReasons.Any(string.IsNullOrWhiteSpace))
        {
            throw new JsonException($"{context}.deprecationReasons must contain non-empty reasons.");
        }
    }

    return entries;
}

static Finding[] ReadFindings(string json, string detailProperty)
{
    using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
    var root = document.RootElement;
    var outputVersion = ReadProperty(root, "version");
    if (outputVersion.ValueKind != JsonValueKind.Undefined &&
        (outputVersion.ValueKind != JsonValueKind.Number || !outputVersion.TryGetInt32(out var version) || version != 1))
    {
        throw new JsonException("Unsupported NuGet package list report version. Expected version 1.");
    }
    CheckProperties(root, "package list report", "version", "parameters", "problems", "sources", "projects");

    // NuGet can return success with a warning when an audit source has no vulnerability data.
    foreach (var problem in ReadArray(root, "problems", optional: true))
    {
        throw new JsonException($"NuGet reported {ReadString(problem, "level")}: {ReadString(problem, "text")}");
    }

    var findings = new List<Finding>();
    foreach (var project in ReadArray(root, "projects"))
    {
        var projectPath = NormalizeProjectPath(ReadString(project, "path"));
        CheckProperties(project, "project", "path", "frameworks");
        // NuGet omits empty framework and package sections in filtered reports.
        foreach (var framework in ReadArray(project, "frameworks", optional: true))
        {
            var frameworkName = ReadString(framework, "framework");
            CheckProperties(framework, "framework", "framework", "topLevelPackages", "transitivePackages");
            AddPackages(framework, frameworkName, "topLevelPackages", "TopLevel", projectPath, detailProperty, findings);
            AddPackages(framework, frameworkName, "transitivePackages", "Transitive", projectPath, detailProperty, findings);
        }
    }

    return findings.ToArray();
}

static void AddPackages(
    JsonElement framework,
    string frameworkName,
    string property,
    string dependencyType,
    string project,
    string detailProperty,
    List<Finding> findings)
{
    foreach (var package in ReadArray(framework, property, optional: true))
    {
        var id = ReadString(package, "id");
        var version = ReadString(package, "resolvedVersion");
        var details = ReadArray(package, detailProperty)
            .Select(item => detailProperty == "vulnerabilities"
                ? $"{ReadString(item, "severity")} ({ReadString(item, "advisoryurl")})"
                : ReadText(item, detailProperty))
            .Order(StringComparer.Ordinal).ToArray();
        if (details.Length == 0)
        {
            throw new JsonException($"'{detailProperty}' must contain at least one item for {id} {version}.");
        }

        var alternative = ReadProperty(package, "alternativePackage");
        var replacement = alternative.ValueKind == JsonValueKind.Undefined
            ? null
            : $"{ReadString(alternative, "id")}|{ReadString(alternative, "versionRange")}";
        findings.Add(new Finding(id, version, project, frameworkName, dependencyType, replacement, details));
    }
}

static JsonElement ReadProperty(JsonElement element, string name)
{
    if (element.ValueKind != JsonValueKind.Object)
    {
        throw new JsonException($"Expected a JSON object containing '{name}'.");
    }

    return element.TryGetProperty(name, out var property) ? property : default;
}

static void CheckProperties(JsonElement element, string context, params ReadOnlySpan<string> allowed)
{
    foreach (var property in element.EnumerateObject())
    {
        if (!allowed.Contains(property.Name))
        {
            throw new JsonException($"Unexpected property '{property.Name}' in {context}.");
        }
    }
}

static IEnumerable<JsonElement> ReadArray(JsonElement element, string name, bool optional = false)
{
    var property = ReadProperty(element, name);
    if (optional && property.ValueKind == JsonValueKind.Undefined)
    {
        return [];
    }

    return property.ValueKind == JsonValueKind.Array
        ? property.EnumerateArray()
        : throw new JsonException($"'{name}' must be a JSON array.");
}

static string ReadString(JsonElement element, string name) => ReadText(ReadProperty(element, name), name);

static string ReadText(JsonElement element, string name)
    => RequireText(element.ValueKind == JsonValueKind.String ? element.GetString() : null, name);

static string RequireText(string? value, string name)
    => !string.IsNullOrWhiteSpace(value) ? value : throw new JsonException($"'{name}' must be a non-empty string.");

static string Describe(Finding finding)
    => $"{finding.DependencyType} package {finding.Id} {finding.Version} in {finding.Project} ({finding.Framework})";

static string NormalizeProjectPath(string path)
{
    var normalized = path.Replace('\\', '/');
    if (normalized.StartsWith("src/", StringComparison.Ordinal) || normalized.StartsWith("tests/", StringComparison.Ordinal))
    {
        return normalized;
    }

    var index = Math.Max(normalized.LastIndexOf("/src/", StringComparison.Ordinal),
        normalized.LastIndexOf("/tests/", StringComparison.Ordinal));
    return index >= 0 ? normalized[(index + 1)..] : normalized;
}

sealed record Finding(
    string Id,
    string Version,
    string Project,
    string Framework,
    string DependencyType,
    string? AlternativePackage,
    IReadOnlyList<string> Details);

[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Instantiated by System.Text.Json.")]
sealed record AllowlistEntry(
    string Id,
    string Version,
    string Framework,
    string DependencyType,
    string[] Projects,
    string[] DeprecationReasons,
    string ExpiresOn,
    string Reason,
    string? AlternativePackage = null)
{
    public bool Matches(Finding finding)
        => string.Equals(Id, finding.Id, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Version, finding.Version, StringComparison.Ordinal) &&
            string.Equals(Framework, finding.Framework, StringComparison.Ordinal) &&
            string.Equals(DependencyType, finding.DependencyType, StringComparison.Ordinal) &&
            string.Equals(AlternativePackage, finding.AlternativePackage, StringComparison.Ordinal) &&
            Projects.Contains(finding.Project, StringComparer.Ordinal) &&
            DeprecationReasons.Order(StringComparer.Ordinal).SequenceEqual(finding.Details, StringComparer.Ordinal);
}

static class AuditJson
{
    internal static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
}
