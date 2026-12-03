"""Offline CLI contracts for the metadata reader used by the #535 assembler."""

import json
import os
from pathlib import Path
import shutil
import struct
import subprocess
import tempfile
import unittest
import uuid


ROOT = Path(__file__).resolve().parents[2]
READER = ROOT / "scripts/lib/assembly-identity.fsx"
FIXTURE_MVID = "a692e93e-7f16-4075-8c3b-35c6edb146cb"

RELEASE_SOURCE = """
using System.Reflection;
using System.Runtime.CompilerServices;

[assembly: AssemblyConfiguration("Release")]
[assembly: AssemblyInformationalVersion("1.2.3+abc")]

internal sealed class Probe : UnavailableBase { }

internal static class Tripwire
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        File.WriteAllText(Environment.GetEnvironmentVariable("IDENTITY_INIT_MARKER")!, "ran");
        throw new InvalidOperationException("The identity reader executed the fixture");
    }
}
"""

# Emit custom-attribute rows directly so C# cannot reject or normalize the
# duplicate constructors and malformed blobs before they reach the reader.
WRITER_SOURCE = r"""
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

var output = args[0];
var mvid = Guid.Parse(args[1]);
var config = typeof(AssemblyConfigurationAttribute);
var info = typeof(AssemblyInformationalVersionAttribute);

byte[] Value(string? value)
{
    var blob = new BlobBuilder();
    blob.WriteUInt16(1);
    blob.WriteSerializedString(value);
    blob.WriteUInt16(0);
    return blob.ToArray();
}

void WriteImage(string name, Guid moduleId, bool manifest, params Row[] rows)
{
    var md = new MetadataBuilder();
    var il = new BlobBuilder();
    var bodies = new MethodBodyStreamEncoder(il);
    StringHandle Str(string s) => md.GetOrAddString(s);
    var module = md.AddModule(0, Str(name + ".dll"), md.GetOrAddGuid(moduleId), default, default);
    var owner = manifest ? md.AddAssembly(Str(name), new Version(1, 0, 0, 0), default, default, 0, 0) : default;
    var fieldList = MetadataTokens.FieldDefinitionHandle(1);
    md.AddTypeDefinition(TypeAttributes.NotPublic, default, Str("<Module>"), default,
        fieldList, MetadataTokens.MethodDefinitionHandle(1));

    foreach (var scope in rows.GroupBy(r => r.Type.Assembly))
    {
        var assembly = scope.Key.GetName();
        var reference = md.AddAssemblyReference(Str(assembly.Name!), assembly.Version!, default,
            md.GetOrAddBlob(assembly.GetPublicKeyToken()!), 0, default);
        TypeReferenceHandle attributeBase = default;
        MemberReferenceHandle baseCtor = default;
        foreach (var group in scope.GroupBy(r => (r.Type, r.Method, r.Signature, r.Kind, r.Namespace)))
        {
            var (type, method, signature, kind, ns) = group.Key;
            var typeNamespace = Str(ns ?? type.Namespace!);
            var typeName = Str(type.Name);
            var ctorName = Str(method);
            var ctorSignature = md.GetOrAddBlob(signature ?? [0x20, 1, 1, 0x0e]);
            EntityHandle ctor;
            if (kind is ConstructorKind.Definition or ConstructorKind.NestedDefinition)
            {
                if (attributeBase.IsNil)
                {
                    attributeBase = md.AddTypeReference(reference, Str("System"), Str("Attribute"));
                    baseCtor = md.AddMemberReference(attributeBase, Str(".ctor"),
                        md.GetOrAddBlob(new byte[] { 0x20, 0, 1 }));
                }
                var methodList = MetadataTokens.MethodDefinitionHandle(md.GetRowCount(TableIndex.MethodDef) + 1);
                var nested = kind == ConstructorKind.NestedDefinition;
                TypeDefinitionHandle enclosing = default;
                if (nested)
                {
                    var objectType = md.AddTypeReference(reference, Str("System"), Str("Object"));
                    enclosing = md.AddTypeDefinition(TypeAttributes.Public, typeNamespace, Str("Enclosing"),
                        objectType, fieldList, methodList);
                }
                // Give nested types the target namespace to exercise the nesting check.
                var declaringType = md.AddTypeDefinition(nested ? TypeAttributes.NestedPublic : TypeAttributes.Public,
                    typeNamespace, typeName, attributeBase, fieldList, methodList);
                if (nested) md.AddNestedType(declaringType, enclosing);

                var instructions = new InstructionEncoder(new BlobBuilder());
                instructions.LoadArgument(0);
                instructions.Call(baseCtor);
                instructions.OpCode(ILOpCode.Ret);
                ctor = md.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.SpecialName |
                    MethodAttributes.RTSpecialName, MethodImplAttributes.IL, ctorName, ctorSignature,
                    bodies.AddMethodBody(instructions), MetadataTokens.ParameterHandle(1));
            }
            else
            {
                EntityHandle resolutionScope = kind switch
                {
                    ConstructorKind.AssemblyReference => reference,
                    ConstructorKind.NestedReference => md.AddTypeReference(reference, typeNamespace, Str("Enclosing")),
                    ConstructorKind.CurrentModuleReference => module,
                    ConstructorKind.OtherModuleReference => md.AddModuleReference(Str("other.netmodule")),
                    _ => throw new ArgumentOutOfRangeException(nameof(kind)),
                };
                var parent = md.AddTypeReference(resolutionScope, typeNamespace, typeName);
                ctor = md.AddMemberReference(parent, ctorName, ctorSignature);
            }
            foreach (var row in group)
                md.AddCustomAttribute(owner, ctor, md.GetOrAddBlob(row.Value));
        }
    }

    var pe = new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(md),
        il, deterministicIdProvider: _ => new BlobContentId(mvid, 0));
    var image = new BlobBuilder();
    pe.Serialize(image);
    using var file = File.Create(Path.Combine(output, name + ".dll"));
    image.WriteContentTo(file);
}

void Emit(string name, params Row[] rows) => WriteImage(name, mvid, manifest: true, rows);

WriteImage("netmodule", mvid, manifest: false);
WriteImage("no-mvid", Guid.Empty, manifest: true);
Emit("missing");
Emit("config-only", new Row(config, Value("Debug")));
Emit("info-only", new Row(info, Value("info")));
Emit("nulls", new Row(config, Value(null)), new Row(info, Value(null)));
Emit("escaped", new Row(info, Value(new string('x', 130) + "+\"quoted\"\\path\n\t\u2603\0")));
Emit("spoof", new Row(typeof(Evil.AssemblyConfigurationAttribute), Value("Release")),
    new Row(typeof(Evil.AssemblyInformationalVersionAttribute), Value("forged")));
Emit("mixed", new Row(config, Value("Release")), new Row(info, Value("real")),
    new Row(typeof(Evil.AssemblyConfigurationAttribute), Value("Debug")),
    new Row(typeof(Evil.AssemblyInformationalVersionAttribute), Value("forged")));
Emit("lowercase-namespace", new Row(config, Value("Release"), Namespace: "system.reflection"));
Emit("prefixed-namespace", new Row(config, Value("Release"), Namespace: "System.Reflection.More"));
Emit("nested-reference", new Row(config, Value("Release"), Kind: ConstructorKind.NestedReference));
Emit("current-module-reference", new Row(config, Value("Release"), Kind: ConstructorKind.CurrentModuleReference));
Emit("other-module-reference", new Row(config, Value("Release"), Kind: ConstructorKind.OtherModuleReference));
Emit("definition", new Row(config, Value("Local"), Kind: ConstructorKind.Definition),
    new Row(info, Value("1.2.3+local"), Kind: ConstructorKind.Definition));
Emit("nested-definition", new Row(config, Value("Release"), Kind: ConstructorKind.NestedDefinition));
Emit("definition-other-namespace", new Row(config, Value("Release"), Kind: ConstructorKind.Definition,
    Namespace: "Evil"));
Emit("definition-bad-prolog", new Row(config, [2, 0, 1, 65, 0, 0], Kind: ConstructorKind.Definition));
Emit("definition-duplicate", new Row(config, Value("")), new Row(config, Value("Release"), Kind: ConstructorKind.Definition));
Emit("dup-config", new Row(config, Value("")), new Row(config, Value("Release")));
Emit("dup-info", new Row(info, Value(null)), new Row(info, Value(null)));
Emit("wrong-method", new Row(config, Value("Release"), Method: "Other"));
Emit("wrong-signature", new Row(info, Value("1.0"), Signature: [0x20, 1, 1, 0x08])); // int32
Emit("static-ctor", new Row(config, Value("Release"), Signature: [0, 1, 1, 0x0e]));
// Only the declared parameter count differs from the accepted signature.
Emit("wrong-param-count", new Row(config, Value("Release"), Signature: [0x20, 2, 1, 0x0e]));
Emit("non-void-ctor", new Row(config, Value("Release"), Signature: [0x20, 1, 0x08, 0x0e]));
Emit("trailing-signature", new Row(config, Value("Release"), Signature: [0x20, 1, 1, 0x0e, 0]));
Emit("bad-prolog", new Row(config, [2, 0, 1, 65, 0, 0]));
Emit("short-string", new Row(info, [1, 0, 4, 65]));
Emit("bad-length", new Row(info, [1, 0, 0xfe, 0, 0]));
Emit("bad-utf8", new Row(info, [1, 0, 1, 0x80, 0, 0]));
Emit("no-named-count", new Row(config, [1, 0, 1, 65]));
Emit("named-argument", new Row(config, [1, 0, 1, 65, 1, 0]));
Emit("trailing-byte", new Row(info, [1, 0, 1, 65, 0, 0, 0]));

// Obtain the compiler's MVID independently, without loading the Release fixture.
using var stream = File.OpenRead(args[2]);
using var reader = new PEReader(stream);
var metadata = reader.GetMetadataReader();
Console.WriteLine(metadata.GetGuid(metadata.GetModuleDefinition().Mvid));

enum ConstructorKind
{
    AssemblyReference, NestedReference, CurrentModuleReference, OtherModuleReference, Definition, NestedDefinition
}
record Row(Type Type, byte[] Value, string Method = ".ctor", byte[]? Signature = null,
    ConstructorKind Kind = ConstructorKind.AssemblyReference, string? Namespace = null);
public class UnavailableBase { }
namespace Evil
{
    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class AssemblyConfigurationAttribute(string s) : Attribute { public string Value => s; }
    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class AssemblyInformationalVersionAttribute(string s) : Attribute { public string Value => s; }
}
"""


class AssemblyIdentityTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.root = Path(tempfile.mkdtemp(prefix="assembly-identity-")).resolve()
        cls.addClassCleanup(shutil.rmtree, cls.root)
        cls.fixtures = cls.root / "assembly fixtures"
        cls.fixtures.mkdir()
        cls.marker = cls.root / "initializer-ran"
        tmp = cls.root / "tmp"
        xdg = cls.root / "xdg"
        xdg_data = xdg / "data"
        xdg_config = xdg / "config"
        xdg_cache = xdg / "cache"
        for directory in (tmp, xdg, xdg_data, xdg_config, xdg_cache):
            directory.mkdir(mode=0o700)
        cls.env = {
            **os.environ,
            "DOTNET_CLI_HOME": str(cls.root / "cli"),
            "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
            "DOTNET_CLI_USE_MSBUILD_SERVER": "0",
            "DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE": "true",
            "DOTNET_NOLOGO": "1",
            "DOTNET_SKIP_FIRST_TIME_EXPERIENCE": "1",
            "MSBUILDDISABLENODEREUSE": "1",
            "NUGET_PACKAGES": str(cls.root / "packages"),
            "IDENTITY_INIT_MARKER": str(cls.marker),
            "TMPDIR": str(tmp),
            "TEMP": str(tmp),
            "TMP": str(tmp),
            "XDG_DATA_HOME": str(xdg_data),
            "XDG_CONFIG_HOME": str(xdg_config),
            "XDG_CACHE_HOME": str(xdg_cache),
        }
        shutil.copyfile(ROOT / "global.json", cls.root / "global.json")
        (cls.root / "NuGet.Config").write_text(
            "<configuration><packageSources><clear/></packageSources>"
            "<auditSources><clear/></auditSources></configuration>",
            encoding="utf-8",
        )
        (cls.root / "Directory.Build.props").write_text("""
<Project><PropertyGroup>
  <TargetFramework>net10.0</TargetFramework>
  <ImplicitUsings>enable</ImplicitUsings>
  <Nullable>enable</Nullable>
  <UseAppHost>false</UseAppHost>
  <PathMap>$(MSBuildThisFileDirectory)=/fixtures/</PathMap>
</PropertyGroup></Project>
""", encoding="utf-8")
        writer = cls.root / "Writer"
        writer.mkdir()
        (writer / "Writer.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType>'
            '</PropertyGroup></Project>',
            encoding="utf-8",
        )
        (writer / "Program.cs").write_text(WRITER_SOURCE, encoding="utf-8")
        project = cls.root / "ReleaseFixture"
        project.mkdir()
        (project / "ReleaseFixture.csproj").write_text("""
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><GenerateAssemblyInfo>false</GenerateAssemblyInfo></PropertyGroup>
  <ItemGroup><ProjectReference Include="../Writer/Writer.csproj"/></ItemGroup>
</Project>
""", encoding="utf-8")
        (project / "Probe.cs").write_text(RELEASE_SOURCE, encoding="utf-8")
        cls.setup_command("dotnet", "build", project / "ReleaseFixture.csproj", "-c", "Release",
                          "-m:4", "-p:UseSharedCompilation=false", "--configfile", cls.root / "NuGet.Config")
        release = cls.fixtures / "ReleaseFixture.dll"
        shutil.copyfile(project / "bin/Release/net10.0/ReleaseFixture.dll", release)
        cls.release_mvid = cls.setup_command(
            "dotnet", writer / "bin/Release/net10.0/Writer.dll", cls.fixtures, FIXTURE_MVID, release
        ).strip()
        # The fixture's base type and the Evil attributes live in Writer.dll.
        # Remove even the build outputs so that dependency cannot be resolved.
        shutil.rmtree(writer)
        shutil.rmtree(project)

        managed = release.read_bytes()
        native = bytearray(managed)
        pe_offset, = struct.unpack_from("<I", native, 0x3C)
        optional_header = pe_offset + 24
        magic, = struct.unpack_from("<H", native, optional_header)
        directories = optional_header + {0x10B: 96, 0x20B: 112}[magic]
        # PE/COFF data directory 14 is the CLR header. Preserve the native PE headers.
        struct.pack_into("<II", native, directories + 14 * 8, 0, 0)
        (cls.fixtures / "native.dll").write_bytes(native)
        (cls.fixtures / "truncated.dll").write_bytes(managed[:pe_offset + 4])
        (cls.fixtures / "corrupt.dll").write_bytes(b"not a portable executable")
        (cls.fixtures / "empty.dll").touch()

    @classmethod
    def setup_command(cls, *args):
        result = subprocess.run(args, cwd=cls.root, env=cls.env, stdin=subprocess.DEVNULL,
                                capture_output=True, encoding="utf-8", timeout=120)
        if result.returncode:
            raise RuntimeError(f"{args!r}\n{result.stdout}{result.stderr}")
        return result.stdout

    def read(self, *args):
        return subprocess.run(
            ["dotnet", "fsi", "--quiet", "--exec", READER, "--", *args], cwd=self.root,
            env=self.env, stdin=subprocess.DEVNULL, capture_output=True, encoding="utf-8", timeout=30,
        )

    def assert_identity(self, path, config, version, mvid=FIXTURE_MVID):
        result = self.read(path)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stderr, "")
        self.assertEqual(len(result.stdout.splitlines()), 1, result.stdout)
        self.assertCountEqual(json.loads(result.stdout, object_pairs_hook=list), [
            ("mvid", mvid), ("configuration", config), ("informationalVersion", version),
        ])

    def assert_refusal(self, result, diagnostic, *, exit_code=1):
        self.assertEqual(result.returncode, exit_code, result.stdout + result.stderr)
        self.assertEqual(result.stdout, "")
        self.assertEqual(len(result.stderr.splitlines()), 1, result.stderr)
        self.assertIn(diagnostic, result.stderr)

    def test_release_mvid_and_metadata_only(self):
        self.assertEqual(self.release_mvid, str(uuid.UUID(self.release_mvid)))
        self.assertFalse((self.fixtures / "Writer.dll").exists())
        self.assert_identity(self.fixtures / "ReleaseFixture.dll", "Release", "1.2.3+abc", self.release_mvid)
        self.assertFalse(self.marker.exists(), "the target's module initializer ran")

    def test_missing_attributes(self):
        for fixture, config, version in (("missing", "", ""), ("config-only", "Debug", ""),
                                         ("info-only", "", "info")):
            with self.subTest(fixture=fixture):
                self.assert_identity(self.fixtures / (fixture + ".dll"), config, version)

    def test_null_strings(self):
        self.assert_identity(self.fixtures / "nulls.dll", "", "")

    def test_json_escaping(self):
        self.assert_identity(self.fixtures / "escaped.dll", "", "x" * 130 + '+"quoted"\\path\n\t\u2603\0')

    def test_other_namespace(self):
        for fixture in ("spoof", "lowercase-namespace", "prefixed-namespace"):
            with self.subTest(fixture=fixture):
                self.assert_identity(self.fixtures / (fixture + ".dll"), "", "")

    def test_other_namespace_beside_real_attributes(self):
        self.assert_identity(self.fixtures / "mixed.dll", "Release", "real")

    def test_unqualified_type_references(self):
        for fixture in ("nested-reference", "current-module-reference", "other-module-reference"):
            with self.subTest(fixture=fixture):
                self.assert_identity(self.fixtures / (fixture + ".dll"), "", "")

    def test_method_definition_attributes(self):
        self.assert_identity(self.fixtures / "definition.dll", "Local", "1.2.3+local")

    def test_unqualified_method_definitions(self):
        for fixture in ("nested-definition", "definition-other-namespace"):
            with self.subTest(fixture=fixture):
                self.assert_identity(self.fixtures / (fixture + ".dll"), "", "")

    def test_duplicate_attributes(self):
        for fixture, attribute in (("dup-config", "AssemblyConfigurationAttribute"),
                                   ("dup-info", "AssemblyInformationalVersionAttribute"),
                                   ("definition-duplicate", "AssemblyConfigurationAttribute")):
            with self.subTest(fixture=fixture):
                self.assert_refusal(self.read(self.fixtures / (fixture + ".dll")), "Duplicate " + attribute)

    def test_invalid_constructors_and_blobs(self):
        cases = (
            ("wrong-method", "Invalid AssemblyConfigurationAttribute constructor."),
            ("wrong-signature", "Invalid AssemblyInformationalVersionAttribute constructor."),
            ("static-ctor", "Invalid AssemblyConfigurationAttribute constructor."),
            ("wrong-param-count", "Invalid AssemblyConfigurationAttribute constructor."),
            ("non-void-ctor", "Invalid AssemblyConfigurationAttribute constructor."),
            ("trailing-signature", "Invalid AssemblyConfigurationAttribute constructor."),
            ("bad-prolog", "Invalid AssemblyConfigurationAttribute prolog."),
            ("definition-bad-prolog", "Invalid AssemblyConfigurationAttribute prolog."),
            ("short-string", "Truncated AssemblyInformationalVersionAttribute string."),
            ("bad-length", "Invalid AssemblyInformationalVersionAttribute string length."),
            ("bad-utf8", "Unable to translate bytes"),
            ("no-named-count", "Read out of bounds."),
            ("named-argument", "Invalid AssemblyConfigurationAttribute named arguments."),
            ("trailing-byte", "Invalid AssemblyInformationalVersionAttribute named arguments."),
        )
        for fixture, diagnostic in cases:
            with self.subTest(fixture=fixture):
                path = self.fixtures / (fixture + ".dll")
                self.assertTrue(path.is_file(), path)
                result = self.read(path)
                self.assert_refusal(result, diagnostic)
                self.assertTrue(result.stderr.startswith(f"assembly-identity: {path}: "), result.stderr)

    def test_invalid_files(self):
        for name in ("corrupt.dll", "empty.dll", "truncated.dll", "absent.dll", "."):
            with self.subTest(name=name):
                path = self.fixtures / name
                self.assert_refusal(self.read(path), str(path))

    def test_missing_metadata_manifest_or_mvid(self):
        for fixture, reason in (("native", "no managed metadata"), ("netmodule", "no assembly manifest"),
                                ("no-mvid", "MVID")):
            with self.subTest(fixture=fixture):
                path = self.fixtures / (fixture + ".dll")
                result = self.read(path)
                self.assert_refusal(result, str(path))
                self.assertIn(reason, result.stderr)

    def test_argument_count(self):
        path = self.fixtures / "ReleaseFixture.dll"
        for args in ((), ("",), (path, path)):
            with self.subTest(count=len(args)):
                self.assert_refusal(self.read(*args), "Usage:", exit_code=2)

    def test_literal_option_like_paths(self):
        for name in ("-dash.dll", "--help", "@resp.rsp"):
            with self.subTest(path=name):
                shutil.copyfile(self.fixtures / "config-only.dll", self.root / name)
                self.assert_identity(name, "Debug", "")
