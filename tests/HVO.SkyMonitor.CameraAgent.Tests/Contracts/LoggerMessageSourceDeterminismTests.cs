using HVO.SkyMonitor.CameraAgent.Tests.Deployment;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HVO.SkyMonitor.CameraAgent.Tests.Contracts;

[TestClass]
[TestCategory("Unit")]
[TestProperty("Area", CameraAgentTestAreas.TestInfrastructure)]
public sealed class LoggerMessageSourceDeterminismTests
{
    [TestMethod]
    public void ProductionLoggingMethodsUseOneSourceFilePerType()
    {
        var repository = CameraAgentStateContractLabelTests.RepositoryRoot();
        var sources = SourceFiles(Path.Combine(repository, "src")).Select(path =>
            (Path.GetRelativePath(repository, path).Replace(Path.DirectorySeparatorChar, '/'), File.ReadAllText(path)));

        var violations = FindSplitLoggingTypes(sources);

        Assert.IsEmpty(violations, "Keep each type's [LoggerMessage] methods in one source file for deterministic release builds."
            + Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    [TestMethod]
    public void SeveralLoggingMethodsInOnePartialFileAreAllowed()
    {
        Assert.IsEmpty(FindSplitLoggingTypes(
        [
            ("Both.cs", "partial class Example { [LoggerMessage] partial void LogA(); [LoggerMessageAttribute] partial void LogB(); }")
        ]));
    }

    [TestMethod]
    public void AnotherPartialFileWithoutLoggingMethodsIsAllowed()
    {
        Assert.IsEmpty(FindSplitLoggingTypes(
        [
            ("Logging.cs", "partial class Example { [LoggerMessage] partial void LogA(); }"),
            ("Other.cs", """
                partial class Example
                {
                    // [LoggerMessage] partial void NotAMethod();
                    string Text => "[LoggerMessage]";
                }
                """)
        ]));
    }

    [TestMethod]
    public void SplitLoggingMethodsReportTheFullTypeAndBothFilesInOrder()
    {
        var violations = FindSplitLoggingTypes(
        [
            ("src/Example/Second.cs", "namespace Sample.Logging; partial class Example { [Microsoft.Extensions.Logging.LoggerMessage] partial void LogB(); }"),
            ("src/Example/First.cs", "namespace Sample { namespace Logging { partial class Example { [LoggerMessageAttribute] partial void LogA(); } } }")
        ]);

        Assert.HasCount(1, violations);
        Assert.AreEqual("Sample.Logging.Example: src/Example/First.cs, src/Example/Second.cs", violations[0]);
    }

    [TestMethod]
    public void TypesWithTheSameNameInDistinctNamespacesAreAllowed()
    {
        Assert.IsEmpty(FindSplitLoggingTypes(
        [
            ("First.cs", "namespace One; partial class Example { [LoggerMessage] partial void LogA(); }"),
            ("Second.cs", "namespace Two { partial class Example { [LoggerMessage] partial void LogB(); } }")
        ]));
    }

    [TestMethod]
    public void NestedTypesIncludeTheEnclosingTypeAndBothGenericArities()
    {
        var violations = FindSplitLoggingTypes(
        [
            ("First.cs", "namespace Sample; partial class Outer<T> { partial class Inner<TItem> { [LoggerMessage] partial void LogA(); } }"),
            ("Second.cs", "namespace Sample; partial class Outer<T> { partial class Inner<TItem> { [global::Microsoft.Extensions.Logging.LoggerMessageAttribute] partial void LogB(); } }"),
            ("OtherOuter.cs", "namespace Sample; partial class Other<T> { partial class Inner<TItem> { [LoggerMessage] partial void LogA(); } }"),
            ("OtherOuterArity.cs", "namespace Sample; partial class Outer { partial class Inner<TItem> { [LoggerMessage] partial void LogA(); } }"),
            ("OtherInnerArity.cs", "namespace Sample; partial class Outer<T> { partial class Inner { [LoggerMessage] partial void LogA(); } }")
        ]);

        Assert.HasCount(1, violations);
        Assert.AreEqual("Sample.Outer`1+Inner`1: First.cs, Second.cs", violations[0]);
    }

    private static IEnumerable<string> SourceFiles(string directory)
    {
        foreach (var path in Directory.EnumerateFiles(directory, "*.cs"))
            yield return path;

        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            if (Path.GetFileName(child) is "bin" or "obj")
                continue;

            foreach (var path in SourceFiles(child))
                yield return path;
        }
    }

    private static string[] FindSplitLoggingTypes(IEnumerable<(string Path, string Text)> sources)
    {
        var filesByType = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var (path, text) in sources)
        {
            var root = CSharpSyntaxTree.ParseText(text, path: path).GetRoot();
            foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                if (method.Parent is not TypeDeclarationSyntax type || !method.AttributeLists.SelectMany(list => list.Attributes)
                        .Any(attribute => IsLoggerMessage(attribute.Name)))
                    continue;

                var enclosingTypes = type.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().Reverse().ToArray();
                if (enclosingTypes.Any(declaration => declaration.Modifiers.Any(SyntaxKind.FileKeyword)))
                    continue;

                var namespaceParts = type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse()
                    .Select(declaration => NameText(declaration.Name));
                var typeName = string.Join('+', enclosingTypes.Select(declaration => declaration.Arity == 0
                    ? declaration.Identifier.ValueText
                    : FormattableString.Invariant($"{declaration.Identifier.ValueText}`{declaration.Arity}")));
                var identity = string.Join('.', namespaceParts.Append(typeName));
                if (!filesByType.TryGetValue(identity, out var files))
                {
                    files = new SortedSet<string>(StringComparer.Ordinal);
                    filesByType.Add(identity, files);
                }
                files.Add(path);
            }
        }

        return filesByType.Where(pair => pair.Value.Count > 1)
            .Select(pair => $"{pair.Key}: {string.Join(", ", pair.Value)}").ToArray();
    }

    private static bool IsLoggerMessage(NameSyntax name) => NameText(name) is
        "LoggerMessage" or "LoggerMessageAttribute" or
        "Microsoft.Extensions.Logging.LoggerMessage" or "Microsoft.Extensions.Logging.LoggerMessageAttribute" or
        "global::Microsoft.Extensions.Logging.LoggerMessage" or "global::Microsoft.Extensions.Logging.LoggerMessageAttribute";

    private static string NameText(NameSyntax name) => string.Concat(name.DescendantTokens().Select(token => token.ValueText));
}
