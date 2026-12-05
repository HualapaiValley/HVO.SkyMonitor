using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

var categories = new[] { "Unit", "Integration", "Manual", "Soak", "External", "Hardware", "Performance" };
const string usage = "Usage: hvo-test-category-audit [--emit-matrix | --emit-cameraagent-discovery | --emit-unit-discovery PROJECT | --emit-project-discovery PROJECT]";
const string solutionName = "HVO.SkyMonitor.v9.slnx";
if (args is ["--help"])
{
    await Console.Out.WriteLineAsync(usage).ConfigureAwait(false);
    return 0;
}

var emitMatrix = args is ["--emit-matrix"];
var discoveryProject = args switch
{
    ["--emit-cameraagent-discovery"] => "HVO.SkyMonitor.CameraAgent.Tests",
    ["--emit-unit-discovery" or "--emit-project-discovery", var project] => project,
    _ => null
};
if (args.Length != 0 && !emitMatrix && discoveryProject is null)
{
    await Console.Error.WriteLineAsync(usage).ConfigureAwait(false);
    return 2;
}

try
{
    var root = FindRepositoryRoot();
    var projects = LoadProjects(root);
    var unitProjects = LoadUnitProjects(root, projects);
    if (discoveryProject is not null)
    {
        if (args[0] != "--emit-project-discovery" && !unitProjects.Contains(discoveryProject))
        {
            throw new InvalidDataException($"{discoveryProject} is missing from the Unit project inventory.");
        }

        if (!projects.TryGetValue(discoveryProject, out var projectPath))
        {
            throw new InvalidDataException($"{discoveryProject} is missing from the solution test projects.");
        }

        var tests = await DiscoverAsync(root, discoveryProject, projectPath).ConfigureAwait(false);
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(tests.OrderBy(static test => test.Id))).ConfigureAwait(false);
        return 0;
    }

    var failures = await CheckSourcesAsync(root, categories).ConfigureAwait(false);
    var report = new SortedDictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);

    foreach (var (project, relativePath) in projects)
    {
        var counts = categories.ToDictionary(static category => category, static _ => 0, StringComparer.Ordinal);
        foreach (var test in await DiscoverAsync(root, project, relativePath).ConfigureAwait(false))
        {
            var unknownCategories = test.Categories.Except(categories, StringComparer.Ordinal).ToArray();
            if (unknownCategories.Length > 0)
            {
                failures.Add($"{project}: unknown test category on {test.Name}: {string.Join(", ", unknownCategories)}");
            }
            else if (test.Categories.Length == 0)
            {
                failures.Add($"{project}: uncategorized test {test.Name}");
            }
            else if (test.Categories.Length > 1)
            {
                failures.Add($"{project}: multiply categorized test {test.Name}: {string.Join(", ", test.Categories)}");
            }
            else
            {
                counts[test.Categories[0]]++;
            }
        }

        if ((counts["Unit"] > 0) != unitProjects.Contains(project))
        {
            failures.Add($"{project}: Unit discovery disagrees with membership in tests/unit-test-projects.json");
        }

        report.Add(project, counts);
    }

    if (failures.Count > 0)
    {
        await Console.Error.WriteLineAsync("Test category audit failed:").ConfigureAwait(false);
        foreach (var failure in failures.Order(StringComparer.Ordinal))
        {
            await Console.Error.WriteLineAsync($"- {failure}").ConfigureAwait(false);
        }

        return 1;
    }

    if (emitMatrix)
    {
        foreach (var (project, counts) in report)
        {
            foreach (var category in categories)
            {
                await Console.Out.WriteLineAsync($"{category}\t{projects[project]}\t{counts[category]}").ConfigureAwait(false);
            }
        }
    }
    else
    {
        var table = BuildTable(report, categories);
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summaryPath)
        {
            await File.AppendAllTextAsync(summaryPath, table).ConfigureAwait(false);
        }

        await Console.Out.WriteAsync(table).ConfigureAwait(false);
    }

    return 0;
}
catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException
    or InvalidOperationException or KeyNotFoundException or JsonException or System.Xml.XmlException or Win32Exception)
{
    await Console.Error.WriteLineAsync($"Test category audit failed: {exception.Message}").ConfigureAwait(false);
    return 1;
}

static string BuildTable(SortedDictionary<string, Dictionary<string, int>> report, string[] categories)
{
    var lines = new List<string>
    {
        "### Discovered test cases",
        "",
        $"| Assembly | {string.Join(" | ", categories)} | Total |",
        $"| --- | {string.Join(" | ", categories.Select(static _ => "---:"))} | ---: |"
    };
    foreach (var (project, counts) in report)
    {
        lines.Add($"| {project} | {string.Join(" | ", categories.Select(category => counts[category]))} | {counts.Values.Sum()} |");
    }

    var totals = categories.Select(category => report.Values.Sum(counts => counts[category])).ToArray();
    lines.Add($"| **Total** | {string.Join(" | ", totals)} | {totals.Sum()} |");
    return string.Join('\n', lines) + "\n\n";
}

static SortedDictionary<string, string> LoadProjects(string root)
{
    var projects = new SortedDictionary<string, string>(StringComparer.Ordinal);
    foreach (var file in EnumerateTestFiles(root, ".csproj", StringComparison.Ordinal))
    {
        var project = Path.GetFileNameWithoutExtension(file);
        var path = Relative(root, file);
        if (!CategoryPatterns.ProjectName().IsMatch(project) ||
            path != $"tests/{project}/{project}.csproj" ||
            !projects.TryAdd(project, path))
        {
            throw new InvalidDataException($"Invalid or ambiguous test project path: {path}");
        }
    }

    var solutionPaths = XDocument.Load(Path.Combine(root, solutionName))
        .Descendants("Project").Select(static node => (string?)node.Attribute("Path"))
        .OfType<string>().Where(static path => path.StartsWith("tests/", StringComparison.Ordinal)).ToArray();
    if (projects.Count == 0 || !projects.Values.Order(StringComparer.Ordinal).SequenceEqual(solutionPaths.Order(StringComparer.Ordinal)))
    {
        var missing = projects.Values.Except(solutionPaths, StringComparer.Ordinal);
        var extra = solutionPaths.Except(projects.Values, StringComparer.Ordinal).Order(StringComparer.Ordinal);
        throw new InvalidDataException(
            $"Test projects and solution inventory differ (missing: {string.Join(", ", missing)}; extra: {string.Join(", ", extra)}).");
    }

    return projects;
}

static HashSet<string> LoadUnitProjects(string root, SortedDictionary<string, string> projects)
{
    const string inventory = "tests/unit-test-projects.json";
    var inventoryFile = new FileInfo(Path.Combine(root, inventory));
    RejectSymbolicLink(inventoryFile);
    var entries = JsonSerializer.Deserialize<string[]>(File.ReadAllText(inventoryFile.FullName));
    var unitProjects = new HashSet<string>(StringComparer.Ordinal);
    if (entries is not { Length: > 0 })
    {
        throw new InvalidDataException($"{inventory} must list the Unit-bearing test projects.");
    }

    foreach (var entry in entries)
    {
        if (entry is null || !projects.ContainsKey(entry) || !unitProjects.Add(entry))
        {
            throw new InvalidDataException($"Invalid, duplicate, or unknown project '{entry}' in {inventory}.");
        }
    }

    return unitProjects;
}

static async Task<List<string>> CheckSourcesAsync(string root, string[] categories)
{
    var failures = new List<string>();
    var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
    foreach (var file in EnumerateTestFiles(root, ".cs", StringComparison.OrdinalIgnoreCase))
    {
        var path = Relative(root, file);
        string text;
        try
        {
            text = await File.ReadAllTextAsync(file, utf8).ConfigureAwait(false);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException($"Invalid source encoding in {path}.", exception);
        }

        foreach (Match match in CategoryPatterns.TestCategoryExpression().Matches(text))
        {
            if (match.Groups[2].Success)
            {
                failures.Add($"test category must use a literal value in {path}: {match.Value}");
            }
            else if (!categories.Contains(match.Groups[1].Value, StringComparer.Ordinal))
            {
                failures.Add($"unknown test category '{match.Groups[1].Value}' in {path}");
            }
        }

        // Discovery expands DataRow cases. Sources that can defer expansion
        // until execution cannot provide dependable discovery totals.
        foreach (Match match in CategoryPatterns.UnexpandableTestDataExpression().Matches(text))
        {
            failures.Add($"test data source that static discovery cannot expand in {path}: {match.Value.Trim()}; use DataRow");
        }
    }

    return failures;
}

static IEnumerable<string> EnumerateTestFiles(string root, string extension, StringComparison extensionComparison)
{
    var tests = new DirectoryInfo(Path.Combine(root, "tests"));
    RejectSymbolicLink(tests);
    return EnumerateDirectory(tests, extension, extensionComparison);
}

static IEnumerable<string> EnumerateDirectory(DirectoryInfo directory, string extension, StringComparison extensionComparison)
{
    foreach (var entry in directory.EnumerateFileSystemInfos().OrderBy(static entry => entry.Name, StringComparer.Ordinal))
    {
        if (entry is DirectoryInfo child)
        {
            if (child.Name is "bin" or "obj")
            {
                continue;
            }

            RejectSymbolicLink(child);
            foreach (var file in EnumerateDirectory(child, extension, extensionComparison))
            {
                yield return file;
            }
        }
        else if (entry.Extension.Equals(extension, extensionComparison))
        {
            RejectSymbolicLink(entry);
            yield return entry.FullName;
        }
    }
}

static void RejectSymbolicLink(FileSystemInfo entry)
{
    if (entry.LinkTarget is not null)
    {
        throw new InvalidDataException($"Symbolic link in audit inputs: {entry.FullName}");
    }
}

static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

static async Task<IReadOnlyCollection<DiscoveredTest>> DiscoverAsync(string root, string project, string relativePath)
{
    var assembly = Path.Combine(root, Path.GetDirectoryName(relativePath)!);
    foreach (var component in new[] { "bin", "Release", "net10.0", $"{project}.dll" })
    {
        assembly = Path.Combine(assembly, component);
        RejectSymbolicLink(new FileInfo(assembly));
    }

    if (!File.Exists(assembly))
    {
        throw new InvalidDataException($"Release assembly missing for {project}. Build the solution in Release before discovery.");
    }

    var diagnosticDirectory = Directory.CreateTempSubdirectory("hvo-test-discovery-");
    var diagnosticPath = Path.Combine(diagnosticDirectory.FullName, "discovery.diag");
    var startInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
    {
        WorkingDirectory = root,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };
    foreach (var argument in new[]
    {
        "test", relativePath, "--no-build", "--no-restore", "--configuration", "Release", "--list-tests", "--diag", diagnosticPath
    })
    {
        startInfo.ArgumentList.Add(argument);
    }

    try
    {
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Unable to start dotnet test discovery.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);
        var output = await outputTask.ConfigureAwait(false);
        var error = await errorTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"Test discovery failed for '{project}'.\n{output}\n{error}");
        }

        return ParseDiscoveredTests(diagnosticPath, project, assembly);
    }
    finally
    {
        diagnosticDirectory.Delete(recursive: true);
    }
}

static IReadOnlyCollection<DiscoveredTest> ParseDiscoveredTests(string diagnosticPath, string project, string assembly)
{
    const string marker = "Received message: ";
    var tests = new Dictionary<Guid, DiscoveredTest>();
    int? total = null;

    foreach (var line in File.ReadLines(diagnosticPath))
    {
        var markerIndex = line.IndexOf(marker, StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            continue;
        }

        using var message = JsonDocument.Parse(line[(markerIndex + marker.Length)..]);
        var root = message.RootElement;
        switch (root.GetProperty("MessageType").GetString())
        {
            case "TestDiscovery.TestFound":
                if (total.HasValue)
                {
                    throw new InvalidDataException($"Incomplete or ambiguous VSTest discovery for '{project}'.");
                }

                AddTests(root.GetProperty("Payload"), tests, project, assembly);
                break;
            case "TestDiscovery.Completed":
                var payload = root.GetProperty("Payload");
                var sources = payload.GetProperty("FullyDiscoveredSources").EnumerateArray().Select(static source => source.GetString());
                if (total.HasValue || payload.GetProperty("IsAborted").GetBoolean() ||
                    !sources.SequenceEqual(new[] { assembly }, StringComparer.Ordinal) ||
                    payload.GetProperty("PartiallyDiscoveredSources").GetArrayLength() != 0 ||
                    payload.GetProperty("NotDiscoveredSources").GetArrayLength() != 0 ||
                    payload.GetProperty("SkippedDiscoverySources").GetArrayLength() != 0)
                {
                    throw new InvalidDataException($"Incomplete or ambiguous VSTest discovery for '{project}'.");
                }

                var reportedTotal = payload.GetProperty("TotalTests");
                if (reportedTotal.ValueKind != JsonValueKind.Number || !reportedTotal.TryGetInt32(out var count))
                {
                    throw new InvalidDataException($"VSTest discovery for '{project}' reported an invalid test count.");
                }

                total = count;
                if (payload.GetProperty("LastDiscoveredTests") is { ValueKind: not JsonValueKind.Null } lastTests)
                {
                    AddTests(lastTests, tests, project, assembly);
                }

                break;
        }
    }

    if (total is null || total <= 0 || total != tests.Count)
    {
        var reported = total?.ToString(CultureInfo.InvariantCulture) ?? "no total";
        throw new InvalidDataException($"VSTest discovery for '{project}' reported {reported} and yielded {tests.Count} unique cases.");
    }

    return tests.Values;
}

static void AddTests(JsonElement payload, Dictionary<Guid, DiscoveredTest> tests, string project, string assembly)
{
    foreach (var test in payload.EnumerateArray())
    {
        if (!test.TryGetProperty("Id", out var idElement) ||
            !Guid.TryParse(idElement.GetString(), out var id) || id == Guid.Empty ||
            !test.TryGetProperty("FullyQualifiedName", out var nameElement) ||
            string.IsNullOrWhiteSpace(nameElement.GetString()) ||
            !test.GetProperty("Source").ValueEquals(assembly))
        {
            throw new InvalidDataException($"VSTest discovery returned a case without a stable identity or with an unexpected assembly for '{project}'.");
        }

        var categories = test.GetProperty("Properties").EnumerateArray()
            .Where(static property => property.GetProperty("Key").GetProperty("Id").ValueEquals("MSTestDiscoverer.TestCategory"))
            .SelectMany(static property => property.GetProperty("Value").EnumerateArray())
            .Select(static category => category.GetString() ?? throw new InvalidDataException("VSTest discovery returned a null test category."))
            .Distinct(StringComparer.Ordinal).ToArray();
        var areas = test.GetProperty("Properties").EnumerateArray()
            .Where(static property => property.GetProperty("Key").GetProperty("Id").ValueEquals("TestObject.Traits"))
            .SelectMany(static property => property.GetProperty("Value").EnumerateArray())
            .Where(static trait => trait.GetProperty("Key").ValueEquals("Area"))
            .Select(static trait => trait.GetProperty("Value").GetString() ??
                throw new InvalidDataException("VSTest discovery returned a null Area trait."))
            .ToArray();
        var name = nameElement.GetString()!;
        if (!tests.TryAdd(id, new DiscoveredTest(id, name, categories, areas)))
        {
            throw new InvalidDataException($"VSTest discovery reused case ID '{id}' for '{name}' in '{project}'.");
        }
    }
}

static string FindRepositoryRoot()
{
    var directory = new DirectoryInfo(Environment.CurrentDirectory);
    while (directory is not null)
    {
        var solution = new FileInfo(Path.Combine(directory.FullName, solutionName));
        RejectSymbolicLink(solution);
        if (solution.Exists)
        {
            return directory.FullName;
        }

        if (Directory.Exists(solution.FullName))
        {
            throw new InvalidDataException($"Solution path is not a file: {solution.FullName}");
        }

        directory = directory.Parent;
    }

    throw new DirectoryNotFoundException("Unable to locate the repository root.");
}

internal sealed record DiscoveredTest(Guid Id, string Name, string[] Categories, string[] Areas);

internal static partial class CategoryPatterns
{
    [GeneratedRegex(@"\A[A-Za-z0-9]+(\.[A-Za-z0-9]+)+\z", RegexOptions.CultureInvariant)]
    internal static partial Regex ProjectName();

    [GeneratedRegex("(?:Microsoft\\.VisualStudio\\.TestTools\\.UnitTesting\\.)?TestCategory(?:Attribute)?\\s*\\((?>\\s*)(?:\"([^\"]+)\"\\s*|([^)]*))\\)", RegexOptions.CultureInvariant)]
    internal static partial Regex TestCategoryExpression();

    [GeneratedRegex("(?:\\[|,)\\s*(?:Microsoft\\.VisualStudio\\.TestTools\\.UnitTesting\\.)?DynamicData(?:Attribute)?\\s*\\(|[:,]\\s*(?:ITestDataSource|DynamicDataAttribute)\\b", RegexOptions.CultureInvariant)]
    internal static partial Regex UnexpandableTestDataExpression();
}
