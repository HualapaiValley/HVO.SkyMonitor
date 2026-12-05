#!/usr/bin/env python3
"""Offline CLI contract tests for the standalone OpenNGC bundle."""

from contextlib import closing
import hashlib
import json
import os
from pathlib import Path
import shutil
import sqlite3
import stat
import subprocess
import sys
import tempfile
import unittest


REPO = Path(__file__).resolve().parents[2]
PACKAGER = Path("scripts/catalog/package-openngc.py")
REGISTRY = Path("src/HVO.SkyMonitor.Catalog.Sqlite/ApprovedCatalogSpecifications.json")
LICENSE = Path("docs/catalog/openngc-license.md")
ATTRIBUTION = Path("docs/catalog/openngc-attribution.md")
BUILD = "scripts/catalog/build-openngc.sh"
FETCH = "scripts/catalog/fetch-openngc-inputs.sh"
DEEP_SKY_COUNTS = {
    "objectCount": 3,
    "aliasCount": 5,
    "tombstoneCount": 1,
    "outlineObjectCount": 1,
    "outlineSetCount": 1,
    "outlineRingCount": 1,
    "outlinePointCount": 4,
}

# Schema 5 as read by SqliteCelestialCatalog. The data includes an NGC/Messier
# overlap, a non-NGC Messier object, an IC object and nullable source values.
FIXTURE_SQL = """
PRAGMA page_size = 4096;
PRAGMA journal_mode = DELETE;
PRAGMA user_version = 5;
CREATE TABLE catalog_metadata (
    key TEXT PRIMARY KEY NOT NULL, value TEXT NOT NULL
) WITHOUT ROWID;
CREATE TABLE deep_sky_objects (
    id TEXT PRIMARY KEY NOT NULL,
    designation TEXT NOT NULL,
    display_name TEXT NOT NULL,
    object_type TEXT NOT NULL,
    right_ascension_hours REAL NOT NULL,
    declination_degrees REAL NOT NULL,
    constellation TEXT NOT NULL,
    major_axis_arcminutes REAL,
    minor_axis_arcminutes REAL,
    position_angle_degrees REAL,
    b_magnitude REAL,
    v_magnitude REAL,
    surface_brightness REAL,
    hubble_type TEXT,
    messier_number INTEGER,
    caldwell_number INTEGER,
    hipparcos_id TEXT,
    common_name TEXT
) WITHOUT ROWID;
CREATE TABLE deep_sky_aliases (
    alias TEXT NOT NULL, object_id TEXT NOT NULL, kind TEXT NOT NULL,
    PRIMARY KEY (alias, object_id)
) WITHOUT ROWID;
CREATE TABLE deep_sky_tombstones (
    id TEXT PRIMARY KEY NOT NULL, designation TEXT NOT NULL, reason TEXT NOT NULL, candidates TEXT
) WITHOUT ROWID;
CREATE TABLE deep_sky_outline_points (
    object_id TEXT NOT NULL, level INTEGER NOT NULL, ring INTEGER NOT NULL, sequence INTEGER NOT NULL,
    right_ascension_degrees REAL NOT NULL, declination_degrees REAL NOT NULL,
    PRIMARY KEY (object_id, level, ring, sequence)
) WITHOUT ROWID;
INSERT INTO catalog_metadata VALUES
    ('name', 'OpenNGC v20260501'), ('catalog_version', 'v20260501'),
    ('schema_version', '5'), ('preprocessing_version', '6'),
    ('source_url', 'https://github.com/mattiaverga/OpenNGC'), ('license', 'CC BY-SA 4.0'),
    ('deep_sky_coordinate_frame', 'equatorial-j2000-icrs-aligned'),
    ('deep_sky_coordinate_epoch', 'J2000.0'), ('deep_sky_axis_unit', 'arcminute'),
    ('deep_sky_position_angle_convention', 'degrees-north-through-east-0-inclusive-to-180-exclusive'),
    ('deep_sky_outline_level_convention', '1-widest-2-standard-3-narrowest'),
    ('deep_sky_surface_brightness_unit', 'b-mag-per-square-arcsecond-within-25-mag-isophote'),
    ('deep_sky_source_name', 'OpenNGC'), ('deep_sky_source_version', 'v20260501'),
    ('deep_sky_source_commit', '36cb178a0f69dba8bfc03a99c10512831edf1c6b'),
    ('deep_sky_source_url', 'https://github.com/mattiaverga/OpenNGC'),
    ('deep_sky_license', 'CC BY-SA 4.0');
INSERT INTO deep_sky_objects (
    id, designation, display_name, object_type, right_ascension_hours, declination_degrees,
    constellation, major_axis_arcminutes, minor_axis_arcminutes, position_angle_degrees,
    v_magnitude, messier_number
) VALUES
    ('NGC0224', 'NGC 224', 'M31', 'G', 0.7, 41.2, 'And', 60.0, 24.0, 35.0, 3.4, 31),
    ('IC0434', 'IC 434', 'IC 434', 'HII', 5.7, -2.5, 'Ori', 45.0, NULL, NULL, NULL, NULL),
    ('Mel022', 'Mel022', 'M45', 'OCl', 3.8, 24.1, 'Tau', NULL, NULL, NULL, NULL, 45);
INSERT INTO deep_sky_aliases VALUES
    ('NGC 224', 'NGC0224', 'designation'), ('M31', 'NGC0224', 'messier'),
    ('IC 434', 'IC0434', 'designation'),
    ('Mel022', 'Mel022', 'designation'), ('M45', 'Mel022', 'messier');
INSERT INTO deep_sky_tombstones VALUES ('NGC0412', 'NGC 412', 'nonexistent', NULL);
INSERT INTO deep_sky_outline_points VALUES
    ('NGC0224', 1, 0, 0, 10.5, 41.1), ('NGC0224', 1, 0, 1, 10.6, 41.2),
    ('NGC0224', 1, 0, 2, 10.4, 41.3), ('NGC0224', 1, 0, 3, 10.5, 41.1);
"""


def execute_sql(database, sql):
    with closing(sqlite3.connect(database)) as connection:
        connection.executescript(sql)


def file_evidence(path):
    data = path.read_bytes()
    return {"length": len(data), "sha256": hashlib.sha256(data).hexdigest()}


class OpenNgcPackageTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory(prefix="openngc-package-")
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name)
        self.checkout = self.root / "checkout"
        self.database = self.root / "input database.sqlite"
        self.output = self.root / "bundle"

        for path in (PACKAGER, REGISTRY, LICENSE, ATTRIBUTION):
            target = self.checkout / path
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(REPO / path, target)

        # Exercise the real CLI and real notices. Substitute only the database
        # evidence in this disposable copy of the embedded production registry.
        execute_sql(self.database, FIXTURE_SQL)
        self.registry = json.loads((self.checkout / REGISTRY).read_text(encoding="utf-8"))
        self.spec = next(item for item in self.registry["specifications"] if item["catalogId"] == "openngc-production")
        self.spec["database"].update(file_evidence(self.database), rowCount=3, deepSky=DEEP_SKY_COUNTS)
        self.write_registry()

    def write_registry(self):
        (self.checkout / REGISTRY).write_text(json.dumps(self.registry), encoding="utf-8")

    def run_packager(self, *args, timezone="UTC0", epoch="946684800"):
        return subprocess.run(
            [sys.executable, self.checkout / PACKAGER, *args],
            cwd=self.root, env={**os.environ, "TZ": timezone, "SOURCE_DATE_EPOCH": epoch},
            umask=0o022, capture_output=True, text=True, timeout=15,
        )

    def assert_refused(self, result):
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn("OpenNGC packaging refused:", result.stderr)
        self.assertNotIn("Traceback", result.stderr)

    def assert_no_bundle(self, database=None, output=None):
        database = self.database if database is None else database
        output = self.output if output is None else output
        self.assert_refused(self.run_packager(database, output))
        self.assertFalse(os.path.lexists(output), output)

    def package(self):
        result = self.run_packager(self.database, self.output)
        self.assertEqual(result.returncode, 0, result.stderr)
        return json.loads((self.output / "manifest.json").read_text(encoding="utf-8"))

    def test_creates_only_required_read_only_files_with_pinned_bytes(self):
        manifest = self.package()
        retained = (
            ("openngc.sqlite", manifest["database"], self.database),
            ("LICENSE-OPENNGC.md", manifest["license"]["file"], REPO / LICENSE),
            ("ATTRIBUTION-OPENNGC.md", manifest["license"]["attribution"], REPO / ATTRIBUTION),
        )
        self.assertEqual(stat.S_IMODE(self.output.stat().st_mode), 0o755)
        self.assertEqual({path.name for path in self.output.iterdir()}, {"manifest.json"} | {name for name, _, _ in retained})
        for path in self.output.iterdir():
            with self.subTest(name=path.name):
                self.assertTrue(stat.S_ISREG(path.lstat().st_mode))
                self.assertEqual(stat.S_IMODE(path.stat().st_mode), 0o444)
        for name, evidence, source in retained:
            with self.subTest(name=name):
                path = self.output / name
                self.assertEqual(path.read_bytes(), source.read_bytes())
                self.assertEqual(evidence["relativePath"], name)
                self.assertEqual({key: evidence[key] for key in ("sha256", "length")}, file_evidence(path))

    def test_manifest_matches_csharp_standalone_production_contract(self):
        manifest = self.package()
        # CatalogSnapshotResolver.ReadProductionManifest and ApprovedCatalogComposition.Read.
        self.assertEqual(set(manifest), {
            "manifestVersion", "package", "catalog", "source", "schemaVersion", "preprocessingVersion",
            "serializer", "database", "license", "components", "transformations",
        })
        self.assertIs(type(manifest["manifestVersion"]), int)
        self.assertEqual(manifest["manifestVersion"], 4)
        self.assertEqual(manifest["schemaVersion"], "5")
        self.assertEqual(manifest["preprocessingVersion"], "6")
        self.assertEqual(manifest["package"], {"kind": "production", "version": "openngc-v20260501-p6-s5-r1"})
        self.assertEqual(manifest["catalog"], {
            "id": "openngc-production", "name": "OpenNGC v20260501", "version": "v20260501",
        })
        for key in ("source", "serializer", "database", "license", "components", "transformations"):
            with self.subTest(field=key):
                self.assertEqual(manifest[key], self.spec[key])
        database = manifest["database"]
        self.assertEqual(set(database), {
            "relativePath", "sha256", "length", "rowCount", "solCount", "requiredColumn", "deepSky",
        })
        self.assertEqual(database["requiredColumn"], "messier_number")
        self.assertEqual(database["rowCount"], database["deepSky"]["objectCount"])
        self.assertEqual(database["solCount"], 0)
        self.assertEqual(database["deepSky"], DEEP_SKY_COUNTS)
        self.assertEqual(set(manifest["source"]), {"projectUrl", "downloadUrl", "oid", "compressed", "decompressed"})
        for name in ("compressed", "decompressed"):
            self.assertEqual(set(manifest["source"][name]), {"sha256", "length"})
        self.assertEqual(set(manifest["serializer"]), {"name", "version"})
        self.assertEqual(set(manifest["license"]), {"identifier", "url", "file", "attribution"})
        for name in ("file", "attribution"):
            self.assertEqual(set(manifest["license"][name]), {"relativePath", "sha256", "length"})
        (component,) = manifest["components"]
        self.assertEqual(set(component), {"role", "name", "version", "commit", "projectUrl", "license", "inputs", "outlines"})
        self.assertEqual(component["role"], "deep-sky")
        self.assertEqual(set(component["outlines"]), {"relativePath", "fileCount", "listingSha256", "pointCount"})
        for evidence in component["inputs"]:
            self.assertEqual(set(evidence), {"relativePath", "sha256", "length", "rowCount"})
        for transformation in manifest["transformations"]:
            self.assertEqual(set(transformation), {"id", "count", "subjects"})

    def test_packaged_database_preserves_ngc_messier_and_ic_designations(self):
        manifest = self.package()
        database = self.output / "openngc.sqlite"
        with closing(sqlite3.connect(database.as_uri() + "?mode=ro", uri=True)) as connection:
            self.assertEqual(connection.execute("PRAGMA integrity_check").fetchall(), [("ok",)])
            self.assertEqual(connection.execute("PRAGMA user_version").fetchone(), (5,))
            tables = connection.execute("SELECT name FROM sqlite_schema WHERE type = 'table'")
            self.assertEqual({name for name, in tables}, {
                "catalog_metadata", "deep_sky_objects", "deep_sky_aliases",
                "deep_sky_tombstones", "deep_sky_outline_points",
            })
            metadata = dict(connection.execute("SELECT key, value FROM catalog_metadata"))
            self.assertEqual(metadata["schema_version"], manifest["schemaVersion"])
            self.assertEqual(metadata["preprocessing_version"], manifest["preprocessingVersion"])
            self.assertEqual(metadata["catalog_version"], manifest["catalog"]["version"])
            rows = connection.execute("""
                SELECT id, designation, display_name, messier_number, v_magnitude
                FROM deep_sky_objects ORDER BY id
            """).fetchall()
            self.assertEqual(rows, [
                ("IC0434", "IC 434", "IC 434", None, None),
                ("Mel022", "Mel022", "M45", 45, None),
                ("NGC0224", "NGC 224", "M31", 31, 3.4),
            ])
            self.assertEqual(len(rows), manifest["database"]["rowCount"])
            aliases = connection.execute("SELECT alias, object_id FROM deep_sky_aliases ORDER BY alias").fetchall()
            self.assertEqual(aliases, [
                ("IC 434", "IC0434"), ("M31", "NGC0224"), ("M45", "Mel022"),
                ("Mel022", "Mel022"), ("NGC 224", "NGC0224"),
            ])

    def test_repeated_builds_have_identical_bytes_with_different_timestamps(self):
        first_time = 946684800
        second_time = 1893456000
        os.utime(self.database, (first_time, first_time))
        self.package()
        other_database = self.root / "independently built input.sqlite"
        other_bundle = self.root / "second bundle"
        execute_sql(other_database, FIXTURE_SQL)
        for path in (other_database, *(self.checkout / path for path in (REGISTRY, LICENSE, ATTRIBUTION))):
            os.utime(path, (second_time, second_time))
        result = self.run_packager(other_database, other_bundle, timezone="PST8", epoch=str(second_time))
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual({path.name for path in self.output.iterdir()}, {path.name for path in other_bundle.iterdir()})
        for path in self.output.iterdir():
            with self.subTest(name=path.name):
                self.assertEqual((other_bundle / path.name).read_bytes(), path.read_bytes())

    def test_real_registry_refuses_the_unapproved_fixture(self):
        shutil.copyfile(REPO / REGISTRY, self.checkout / REGISTRY)
        self.assert_no_bundle()

    def test_refuses_missing_corrupt_and_symlinked_database_inputs(self):
        corrupt = self.root / "corrupt.sqlite"
        corrupt.write_bytes(b"not SQLite")
        link = self.root / "linked.sqlite"
        link.symlink_to(self.database)
        for path in (self.root / "missing.sqlite", corrupt, link, self.root):
            with self.subTest(database=path.name):
                self.assert_no_bundle(database=path)

    def test_refuses_sqlite_changes_against_the_approved_pin(self):
        # Each mutation is evaluated against the intact fixture's approval evidence.
        mutations = {
            "missing metadata": "DROP TABLE catalog_metadata;",
            "missing objects": "DROP TABLE deep_sky_objects;",
            "missing aliases": "DROP TABLE deep_sky_aliases;",
            "missing tombstones": "DROP TABLE deep_sky_tombstones;",
            "missing outlines": "DROP TABLE deep_sky_outline_points;",
            "missing Messier column": "ALTER TABLE deep_sky_objects RENAME COLUMN messier_number TO wrong_column;",
            "unexpected star schema": "CREATE TABLE celestial_objects (id TEXT PRIMARY KEY);",
            "wrong SQLite user version": "PRAGMA user_version = 4;",
            "wrong metadata schema version": "UPDATE catalog_metadata SET value='4' WHERE key='schema_version';",
            "wrong preprocessing version": "UPDATE catalog_metadata SET value='5' WHERE key='preprocessing_version';",
            "empty objects": "DELETE FROM deep_sky_objects;",
            "invalid right ascension": "UPDATE deep_sky_objects SET right_ascension_hours=24 WHERE id='NGC0224';",
            "invalid alias target": "UPDATE deep_sky_aliases SET object_id='missing' WHERE alias='M45';",
        }
        changed = self.root / "modified.sqlite"
        for name, sql in mutations.items():
            with self.subTest(mutation=name):
                shutil.copyfile(self.database, changed)
                execute_sql(changed, sql)
                self.assert_no_bundle(database=changed)

    def test_refuses_same_length_tampering_of_the_packaged_database(self):
        manifest = self.package()
        database = self.output / "openngc.sqlite"
        data = bytearray(database.read_bytes())
        data[-1] ^= 1
        database.chmod(0o644)
        database.write_bytes(data)
        observed = file_evidence(database)
        self.assertEqual(observed["length"], manifest["database"]["length"])
        self.assertNotEqual(observed["sha256"], manifest["database"]["sha256"])
        self.assert_no_bundle(database=database, output=self.root / "second bundle")

    def test_refuses_wrong_expected_length_even_when_digest_matches(self):
        self.spec["database"]["length"] += 1
        self.write_registry()
        self.assert_no_bundle()

    def test_refuses_missing_tampered_and_symlinked_notices(self):
        for notice in (LICENSE, ATTRIBUTION):
            path = self.checkout / notice
            original = path.read_bytes()
            with self.subTest(notice=notice, change="missing"):
                path.unlink()
                self.assert_no_bundle()
            with self.subTest(notice=notice, change="same-length tamper"):
                path.write_bytes(bytes([original[0] ^ 1]) + original[1:])
                self.assert_no_bundle()
            with self.subTest(notice=notice, change="symlink to approved file"):
                path.unlink()
                path.symlink_to(REPO / notice)
                self.assert_no_bundle()
            path.unlink()
            path.write_bytes(original)

    def test_refuses_existing_output_without_changing_it(self):
        self.output.mkdir()
        self.assert_refused(self.run_packager(self.database, self.output))
        self.assertEqual(list(self.output.iterdir()), [])
        sentinel = self.output / "keep"
        sentinel.write_bytes(b"leave this alone")
        self.assert_refused(self.run_packager(self.database, self.output))
        self.assertEqual(list(self.output.iterdir()), [sentinel])
        self.assertEqual(sentinel.read_bytes(), b"leave this alone")
        self.assert_refused(self.run_packager(self.database, sentinel))
        self.assertEqual(sentinel.read_bytes(), b"leave this alone")

    def test_refuses_symlinked_output_without_changing_targets(self):
        target = self.root / "real directory"
        target.mkdir()
        missing = self.root / "absent directory"
        for destination in (target, missing):
            with self.subTest(target=destination):
                self.output.symlink_to(destination, target_is_directory=True)
                self.assert_refused(self.run_packager(self.database, self.output))
                self.assertEqual(self.output.readlink(), destination)
                self.output.unlink()
        self.assertEqual(list(target.iterdir()), [])
        self.assertFalse(missing.exists())

    def test_refuses_retained_paths_that_are_not_plain_filenames(self):
        guard = self.root / "outside-bundle"
        cases = (
            (self.spec["database"], "../outside-bundle"),
            (self.spec["license"]["file"], str(guard)),
            (self.spec["license"]["attribution"], r"folder\notice.md"),
            (self.spec["database"], "subdirectory/openngc.sqlite"),
            (self.spec["database"], ".."),
            (self.spec["database"], ""),
            (self.spec["database"], None),
        )
        for index, (evidence, relative_path) in enumerate(cases):
            with self.subTest(relative_path=relative_path):
                guard.write_bytes(b"outside the bundle")
                original = evidence["relativePath"]
                evidence["relativePath"] = relative_path
                self.write_registry()
                evidence["relativePath"] = original
                self.assert_no_bundle(output=self.root / f"bundle-{index}")
                self.assertEqual(guard.read_bytes(), b"outside the bundle")

    def test_refuses_collisions_between_retained_files_and_manifest(self):
        for name in ("manifest.json", "LICENSE-OPENNGC.md"):
            with self.subTest(duplicate=name):
                self.spec["database"]["relativePath"] = name
                self.write_registry()
                self.assert_no_bundle(output=self.root / f"bundle-for-{name}")

    def test_failed_file_write_cleans_up_and_allows_retry(self):
        evidence = self.spec["license"]["attribution"]
        name = evidence["relativePath"]
        evidence["relativePath"] = "x" * (os.pathconf(self.root, "PC_NAME_MAX") + 1)
        self.write_registry()
        self.assert_no_bundle()
        evidence["relativePath"] = name
        self.write_registry()
        self.package()

    def test_refuses_bad_cli_argument_counts(self):
        for args in ((), (self.database,), (self.database, self.output, "extra")):
            with self.subTest(arguments=len(args)):
                self.assert_refused(self.run_packager(*args))
                self.assertFalse(self.output.exists())


class OpenNgcShellTests(unittest.TestCase):
    def test_fetch_rejects_bad_arguments_and_existing_output_offline(self):
        with tempfile.TemporaryDirectory(prefix="openngc-fetch-") as scratch:
            root = Path(scratch)
            output = root / "existing"
            output.mkdir()
            marker = output / "keep"
            marker.write_bytes(b"leave this alone")
            cases = (
                ((), 2, "Usage:"),
                (("--wrong",), 2, "Usage:"),
                ((output, "extra"), 2, "Usage:"),
                ((output,), 1, "output must be a new directory"),
            )
            for args, code, message in cases:
                with self.subTest(args=args):
                    result = subprocess.run(
                        ["bash", REPO / FETCH, *args], cwd=root, env={**os.environ, "GIT_ALLOW_PROTOCOL": ""},
                        capture_output=True, text=True, timeout=15,
                    )
                    self.assertEqual(result.returncode, code, result.stdout + result.stderr)
                    self.assertIn(message, result.stderr)
                    self.assertEqual(list(root.iterdir()), [output])
                    self.assertEqual(list(output.iterdir()), [marker])
                    self.assertEqual(marker.read_bytes(), b"leave this alone")

    def test_shell_syntax(self):
        for script in (BUILD, FETCH):
            with self.subTest(script=script):
                result = subprocess.run(["bash", "-n", script], cwd=REPO, capture_output=True, text=True, timeout=15)
                self.assertEqual(result.returncode, 0, result.stderr)

    @unittest.skipUnless(shutil.which("shellcheck"), "ShellCheck is unavailable")
    def test_shellcheck(self):
        result = subprocess.run(["shellcheck", "-x", BUILD, FETCH], cwd=REPO, capture_output=True, text=True, timeout=15)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main(verbosity=2)
