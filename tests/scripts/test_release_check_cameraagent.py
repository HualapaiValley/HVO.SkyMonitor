"""Offline contracts for the CameraAgent release image and publish checks."""
import bz2
import errno
import gzip
import hashlib
import io
import json
import os
from pathlib import Path
import runpy
import shutil
import signal
import struct
import subprocess
import sys
import tarfile
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
IMAGE = ROOT / 'scripts/release:check-cameraagent-image'
PUBLISH = ROOT / 'scripts/release:check-cameraagent-publish'
BUILD = 'build:cameraagent-image'
REVISION = '0123456789abcdef' * 2 + '01234567'
EPOCH = '1792576456'
CREATED = '2026-10-21T09:54:16Z'
LAST_MODIFIED = 'Wed, 21 Oct 2026 09:54:16 GMT'
IMAGE_FAILURE = 'CameraAgent image repeatability check failed: '
PUBLISH_FAILURE = 'CameraAgent publish check failed: '
IMAGE_USAGE = (
    'usage: release:check-cameraagent-image [-h] --platform {linux/amd64,linux/arm64} --evidence EVIDENCE '
    '[--builder BUILDER] [--ready-to-run] [--created CREATED] [--version VERSION]\n'
)


def json_bytes(value, **options):
    return json.dumps(value, **options).encode('utf-8')


def sha256(content):
    return hashlib.sha256(content).hexdigest()


def blob_path(descriptor):
    algorithm, digest = descriptor['digest'].split(':')
    return f'blobs/{algorithm}/{digest}'


class OciLayout:
    def __init__(self, config=None, layers=(b'compressed first layer', b'compressed second layer')):
        self.config = {'created': CREATED, 'architecture': 'amd64'} if config is None else config
        self.blobs = {}
        self.manifest = {'schemaVersion': 2, 'config': self.add(json_bytes(self.config)),
                         'layers': [self.add(layer) for layer in layers]}

    def add(self, content):
        descriptor = {'digest': f'sha256:{sha256(content)}', 'size': len(content)}
        self.blobs[blob_path(descriptor)] = content
        return descriptor

    def contents(self, *, nested=False, manifest_bytes=None):
        if manifest_bytes is None:
            manifest_bytes = json_bytes(self.manifest)
        self.image = self.add(manifest_bytes)
        descriptor = self.image
        if nested:
            descriptor = self.add(json_bytes({'schemaVersion': 2, 'manifests': [descriptor]}))
        index = {'schemaVersion': 2, 'manifests': [descriptor]}
        return {'index.json': json_bytes(index), **self.blobs}

    def write(self, path, *, nested=False, reverse=False, mtime=0):
        files = self.contents(nested=nested)
        directory = tarfile.TarInfo('blobs')
        directory.type = tarfile.DIRTYPE
        metadata = tarfile.TarInfo('oci-layout')
        metadata.mode, metadata.uid, metadata.gid = 0o640, 1000, 1001
        metadata.uname, metadata.gname = 'owner', 'group'
        metadata.pax_headers = {'comment': 'preserve archive metadata'}
        members = [(directory, None), (metadata, b'{"imageLayoutVersion":"1.0.0"}'), *files.items()]
        if reverse:
            members.reverse()
        entries = write_tar(path, members, mtime=mtime)
        return {'configDigest': self.manifest['config']['digest'], 'manifestDigest': self.image['digest'],
                'config': self.config, 'layers': self.manifest['layers'], 'archiveSha256': sha256(path.read_bytes()),
                'entries': entries}


def write_tar(path, members, *, mtime=0):
    entries = {}
    with tarfile.open(path, 'w') as archive:
        for name, content in members:
            member = name if isinstance(name, tarfile.TarInfo) else tarfile.TarInfo(name)
            member.mtime = mtime
            if content is not None:
                member.size = len(content)
            archive.addfile(member, None if content is None else io.BytesIO(content))
            entries[member.name] = [None if content is None else sha256(content), member.size, mtime,
                                    member.mode, member.uid, member.gid, member.uname, member.gname,
                                    member.linkname, member.pax_headers]
    return entries


# The test PATH contains only these fakes and Python. Reopening stdin before
# exec lets the fakes distinguish DEVNULL from accidentally inherited input.
OPEN_STDIN = '''
import os, sys
fd = os.open(sys.argv[1], os.O_RDONLY)
os.dup2(fd, 0)
os.close(fd)
os.execv(sys.executable, [sys.executable, *sys.argv[2:]])
'''
IMAGE_COMMAND = '''#!/usr/bin/env python3
import json, os, shutil, signal, sys
from pathlib import Path

tool = Path(sys.argv[0]).name
args = sys.argv[1:]
root = Path(os.environ['FIXTURE_ROOT'])
action = os.environ.get('FIXTURE_ACTION')
sentinel = root / 'sentinel'
log = root / 'calls.jsonl'
trial = 1 + sum(json.loads(line)['tool'] == 'build:cameraagent-image'
                for line in log.read_text(encoding='utf-8').splitlines()) if log.exists() else 1
with log.open('a', encoding='utf-8') as stream:
    stdin = os.fstat(0)
    null = os.stat(os.devnull)
    print(json.dumps({'tool': tool, 'args': args, 'cwd': os.getcwd(), 'pid': os.getpid(),
                      'devnull': (stdin.st_dev, stdin.st_ino) == (null.st_dev, null.st_ino)}), file=stream)
if tool == 'uname':
    phase = 'uname'
    print(os.environ['FIXTURE_MACHINE'])
elif tool == 'git':
    phase = args[0]
    print(os.environ['FIXTURE_REVISION' if phase == 'rev-parse' else 'FIXTURE_EPOCH'])
    if phase == 'show':
        evidence = root / 'image evidence'
        if action == 'existing-exporter-link':
            (evidence / 'image.oci.tar').symlink_to(sentinel)
        elif action == 'existing-exporter-dangling-link':
            (evidence / 'image.oci.tar').symlink_to(root / 'missing')
        elif action == 'inputs-link':
            (evidence / 'inputs.json').symlink_to(sentinel)
else:
    phase = f'build-{trial}'
    print(f'builder trial {trial}')
    option = args[args.index('--output') + 1]
    output = Path(option.removeprefix('type=oci,dest='))
    fixture = root / f'fixture-{trial}.tar'
    if action == 'archive-link':
        output.symlink_to(sentinel)
    elif action == 'archive-dangling-link':
        output.symlink_to(root / 'missing')
    elif action == 'archive-fifo':
        os.mkfifo(output)
    elif fixture.exists():
        shutil.copyfile(fixture, output)
    if action == 'trial-archive-exists':
        (output.parent / f'trial-{trial}.oci.tar').write_bytes(b'do not overwrite')
    if action == 'trial-archive-link':
        (output.parent / f'trial-{trial}.oci.tar').symlink_to(sentinel)
    if action == 'trial-report-link':
        (output.parent / f'trial-{trial}.json').symlink_to(sentinel)

status = json.loads(os.environ['FIXTURE_STATUSES']).get(phase, 0)
if status:
    print(f'{phase} stderr', file=sys.stderr, flush=True)
if status < 0:
    signals = (signal.SIGHUP, signal.SIGINT, signal.SIGTERM)
    for signum in signals:
        signal.signal(signum, signal.SIG_DFL)
    signal.pthread_sigmask(signal.SIG_UNBLOCK, signals)
    sys.stdout.flush()
    os.kill(os.getpid(), -status)
sys.exit(status)
'''


class ScratchTest(unittest.TestCase):
    maxDiff = None

    def setUp(self):
        self.scratch = Path(tempfile.mkdtemp(prefix='camera agent '))
        self.canonical_scratch = self.scratch.resolve()
        self.addCleanup(self.remove_scratch)

    def remove_scratch(self):
        shutil.rmtree(self.scratch)
        self.assertFalse(os.path.lexists(self.scratch))

    def run_cli(self, args, **kwargs):
        return subprocess.run([sys.executable, *args], cwd=self.scratch, stdin=subprocess.DEVNULL,
                              encoding='utf-8', capture_output=True, timeout=5, **kwargs)

    def assert_result(self, result, code, stdout='', stderr=''):
        self.assertEqual((result.returncode, result.stdout, result.stderr), (code, stdout, stderr))

    def assert_invalid(self, message, function, *args):
        with self.assertRaises(ValueError) as error:
            function(*args)
        self.assertEqual(str(error.exception), message)

    def assert_json_file(self, path, expected):
        self.assertEqual(path.read_bytes(), json_bytes(expected, indent=2) + b'\n')


class ImageContracts(ScratchTest):
    def setUp(self):
        super().setUp()
        self.checkout = self.scratch / 'stub checkout'
        scripts = self.checkout / 'scripts'
        scripts.mkdir(parents=True)
        self.checker = scripts / IMAGE.name
        shutil.copy2(IMAGE, self.checker)
        self.builder = self.canonical_scratch / self.checkout.name / 'scripts' / BUILD
        fake_bin = self.scratch / 'bin'
        fake_bin.mkdir()
        (fake_bin / 'python3').symlink_to(sys.executable)
        for tool in (fake_bin / 'uname', fake_bin / 'git', self.builder):
            tool.write_text(IMAGE_COMMAND, encoding='utf-8')
            tool.chmod(0o755)
        self.env = dict(os.environ, PATH=str(fake_bin), COLUMNS='240', FIXTURE_ROOT=str(self.scratch),
                        FIXTURE_MACHINE='x86_64', FIXTURE_REVISION=REVISION, FIXTURE_EPOCH=EPOCH)
        self.evidence = self.scratch / 'image evidence'
        self.input = self.scratch / 'input'
        self.input.write_text('unexpected inherited input\n', encoding='utf-8')
        self.calls = self.scratch / 'calls.jsonl'
        self.fixture = self.scratch / 'fixture-1.tar'
        self.second = self.scratch / 'fixture-2.tar'
        self.inspect = runpy.run_path(str(IMAGE))['inspect']
        self.addCleanup(self.assert_children_reaped)

    def child_calls(self):
        if self.calls.is_file():
            return [json.loads(line) for line in self.calls.read_text(encoding='utf-8').splitlines()]
        return []

    def assert_children_reaped(self):
        for call in self.child_calls():
            pid = call['pid']
            message = f'{call["tool"]} process {pid} still exists'
            if sys.platform == 'linux' and Path('/proc/self').is_dir():
                self.assertFalse(Path(f'/proc/{pid}').exists(), message)
            else:
                with self.assertRaises(ProcessLookupError, msg=message):
                    os.kill(pid, 0)

    def reset_build(self):
        self.assert_children_reaped()
        self.calls.unlink(missing_ok=True)
        if self.evidence.exists():
            shutil.rmtree(self.evidence)

    def run_image(self, *flags, platform='linux/amd64', evidence=None, statuses=None, **env):
        return self.run_cli(['-c', OPEN_STDIN, str(self.input), str(self.checker), '--platform', platform,
                             '--evidence', str(evidence if evidence is not None else self.evidence), *flags],
                            env=dict(self.env, FIXTURE_STATUSES=json.dumps(statuses or {}), **env))

    def expected_command(self, platform='linux/amd64', *flags):
        return [str(self.builder), '--commit', REVISION, '--platform', platform, '--no-cache',
                '--tag', 'hvo-cameraagent:reproducibility', '--output',
                f'type=oci,dest={self.evidence.resolve() / "image.oci.tar"}', *flags]

    def trial_line(self, trial, report):
        return (f'Trial {trial}: config {report["configDigest"]}, manifest {report["manifestDigest"]}, '
                f'OCI SHA-256 {report["archiveSha256"]}\n')

    def assert_inputs_and_trials(self, command, fixtures):
        self.assert_json_file(self.evidence / 'inputs.json',
                              {'commit': REVISION, 'sourceDateEpoch': EPOCH, 'command': command})
        expected_files = {'inputs.json'}
        for trial, (fixture, report) in enumerate(fixtures, 1):
            name = f'trial-{trial}'
            self.assertEqual((self.evidence / f'{name}.oci.tar').read_bytes(), fixture.read_bytes())
            self.assert_json_file(self.evidence / f'{name}.json', report)
            expected_files.update({f'{name}.oci.tar', f'{name}.json'})
        self.assertEqual({p.name for p in self.evidence.iterdir()}, expected_files)

    def test_builds_twice_with_exact_argv_stdin_and_reports(self):
        expected = OciLayout().write(self.fixture, nested=True)
        shutil.copyfile(self.fixture, self.second)
        result = self.run_image('--builder', 'builder with spaces', '--ready-to-run', '--created', CREATED,
                                '--version', '1.2.3-rc.1', evidence=Path('image evidence'))
        stdout = ('builder trial 1\n' + self.trial_line(1, expected) + 'builder trial 2\n' + self.trial_line(2, expected)
                  + 'PASS: both clean builds have identical image config/manifest digests and OCI archive bytes\n')
        self.assert_result(result, 0, stdout)
        command = self.expected_command('linux/amd64', '--builder', 'builder with spaces', '--build-arg',
                                        'HVO_READY_TO_RUN=true', '--build-arg', f'HVO_CREATED={CREATED}',
                                        '--build-arg', 'HVO_VERSION=1.2.3-rc.1')
        expected_calls = [('uname', ['-m'], self.scratch), ('git', ['rev-parse', 'HEAD'], self.checkout),
                          ('git', ['show', '-s', '--format=%ct', REVISION], self.checkout),
                          (BUILD, command[1:], self.checkout), (BUILD, command[1:], self.checkout)]
        self.assertEqual([(c['tool'], c['args'], c['cwd'], c['devnull']) for c in self.child_calls()],
                         [(name, args, str(cwd.resolve()), True) for name, args, cwd in expected_calls])
        self.assert_inputs_and_trials(command, [(self.fixture, expected), (self.second, expected)])

    def test_accepts_new_evidence_below_a_symlinked_tmpdir(self):
        linked_tmpdir = self.scratch / 'linked tmpdir'
        linked_tmpdir.symlink_to(self.scratch, target_is_directory=True)
        self.evidence = self.scratch / 'new parent' / 'image evidence'
        expected = OciLayout().write(self.fixture)
        shutil.copyfile(self.fixture, self.second)
        result = self.run_image(evidence=linked_tmpdir / self.evidence.relative_to(self.scratch),
                                TMPDIR=str(linked_tmpdir))
        stdout = ('builder trial 1\n' + self.trial_line(1, expected) + 'builder trial 2\n' + self.trial_line(2, expected)
                  + 'PASS: both clean builds have identical image config/manifest digests and OCI archive bytes\n')
        self.assert_result(result, 0, stdout)
        self.assert_inputs_and_trials(self.expected_command(), [(self.fixture, expected), (self.second, expected)])

    def test_accepts_both_native_arm64_uname_spellings_and_empty_layers(self):
        expected = OciLayout(config={'architecture': 'arm64'}, layers=()).write(self.fixture)
        shutil.copyfile(self.fixture, self.second)
        for native in ('aarch64', 'arm64'):
            with self.subTest(native=native):
                result = self.run_image(platform='linux/arm64', FIXTURE_MACHINE=native)
                stdout = ('builder trial 1\n' + self.trial_line(1, expected)
                          + 'builder trial 2\n' + self.trial_line(2, expected)
                          + 'PASS: both clean builds have identical image config/manifest digests and OCI archive bytes\n')
                self.assert_result(result, 0, stdout)
                self.assert_inputs_and_trials(self.expected_command('linux/arm64'),
                                              [(self.fixture, expected), (self.second, expected)])
            self.reset_build()

    def test_refuses_emulation_before_creating_evidence(self):
        result = self.run_image(platform='linux/arm64')
        self.assert_result(result, 2, stderr=IMAGE_USAGE + IMAGE.name
                           + ': error: Run on the native platform; this check does not qualify emulation\n')
        self.assertFalse(self.evidence.exists())
        self.assertEqual([call['tool'] for call in self.child_calls()], ['uname'])

    def test_compares_config_manifest_layers_and_archive_independently(self):
        original = OciLayout(config={'created': 'original'})
        first = original.write(self.fixture)
        layer_change = OciLayout(config=original.config, layers=(b'different',))
        manifest_change = OciLayout(config=original.config)
        manifest_change.manifest['annotations'] = {'test': 'different manifest'}
        config_change = OciLayout(config={'created': 'new', 'nullable': None})
        cases = [
            ('config values', config_change, {}, ['image config differs: created, nullable',
                                                  'image manifest digest differs']),
            ('manifest metadata', manifest_change, {}, ['image manifest digest differs']),
            ('layer bytes', layer_change, {}, ['image manifest digest differs',
                                              'layers differ: inspect package state and published bytes as well as COPY mtimes']),
            ('tar metadata', original, {'mtime': 2}, []),
            ('tar ordering', original, {'reverse': True}, []),
            ('tar padding', original, {}, []),
        ]
        for label, layout, options, messages in cases:
            with self.subTest(label=label):
                second = layout.write(self.second, **options)
                if label == 'tar padding':
                    with self.second.open('ab') as stream:
                        stream.write(b'\0' * tarfile.BLOCKSIZE)
                    second['archiveSha256'] = sha256(self.second.read_bytes())
                entries = sorted(first['entries'].keys() ^ second['entries'].keys())
                if label == 'tar metadata':
                    entries = sorted(first['entries'])
                elif messages:
                    entries.append('index.json')
                    entries.sort()
                archive_message = 'OCI archive bytes/layout differ: ' + (
                    ', '.join(entries) if entries else 'tar ordering/padding/header encoding')
                result = self.run_image()
                stdout = 'builder trial 1\n' + self.trial_line(1, first) + 'builder trial 2\n' + self.trial_line(2, second)
                self.assert_result(result, 1, stdout, '\n'.join([*messages, archive_message])
                                   + f'\nEvidence retained in {self.evidence}\n')
                self.assert_inputs_and_trials(self.expected_command(), [(self.fixture, first), (self.second, second)])
            self.reset_build()

    def test_propagates_query_and_builder_statuses_and_preserves_partial_evidence(self):
        first = OciLayout().write(self.fixture)
        self.second.write_bytes(b'partially written archive')
        for phase, status in [('uname', 19), ('rev-parse', 23), ('show', 31), ('build-2', 64),
                              ('build-2', -signal.SIGHUP), ('build-2', -signal.SIGINT), ('build-2', -signal.SIGTERM)]:
            with self.subTest(phase=phase, status=status):
                command = self.expected_command()
                argv = {'uname': ['uname', '-m'], 'rev-parse': ['git', 'rev-parse', 'HEAD'],
                        'show': ['git', 'show', '-s', '--format=%ct', REVISION], 'build-2': command}[phase]
                error = subprocess.CalledProcessError(status, argv)
                result = self.run_image(statuses={phase: status})
                stdout = ''
                if phase == 'build-2':
                    stdout = 'builder trial 1\n' + self.trial_line(1, first) + 'builder trial 2\n'
                    partial = self.evidence / 'image.oci.tar'
                    self.assertEqual(partial.read_bytes(), self.second.read_bytes())
                    partial.unlink()
                    self.assert_inputs_and_trials(command, [(self.fixture, first)])
                else:
                    self.assertEqual(self.evidence.exists(), phase != 'uname')
                    if self.evidence.exists():
                        self.assertEqual(list(self.evidence.iterdir()), [])
                self.assert_result(result, status if status > 0 else 128 - status, stdout,
                                   f'{phase} stderr\n{IMAGE_FAILURE}{error}\n')
            self.reset_build()

    def test_missing_executable_and_missing_or_corrupt_builder_output(self):
        with self.subTest(case='missing archive'):
            self.assert_result(self.run_image(), 1, 'builder trial 1\n',
                               IMAGE_FAILURE + f'OCI archive is missing: {self.evidence.resolve() / "image.oci.tar"}\n')
            self.assertEqual({p.name for p in self.evidence.iterdir()}, {'inputs.json'})
        self.reset_build()
        self.fixture.write_bytes(b'not a tar file')
        with self.subTest(case='corrupt archive'):
            self.assert_result(self.run_image(), 1, 'builder trial 1\n',
                               IMAGE_FAILURE + 'trial-1.oci.tar: corrupt OCI tar archive\n')
            self.assertEqual({p.name for p in self.evidence.iterdir()}, {'inputs.json', 'trial-1.oci.tar'})
            self.assertEqual((self.evidence / 'trial-1.oci.tar').read_bytes(), self.fixture.read_bytes())
        self.reset_build()
        self.builder.unlink()
        self.assert_result(self.run_image(), 1, stderr=IMAGE_FAILURE
                           + f"[Errno {errno.ENOENT}] No such file or directory: {str(self.builder)!r}\n")
        self.assertEqual({p.name for p in self.evidence.iterdir()}, {'inputs.json'})

    def test_rejects_unsafe_or_existing_evidence_paths(self):
        decoy = self.scratch / 'real parent'
        decoy.mkdir()
        linked = self.scratch / 'linked leaf'
        linked.symlink_to(decoy, target_is_directory=True)
        dangling = self.scratch / 'dangling leaf'
        dangling.symlink_to(self.scratch / 'uncreated')
        traversals = (linked / '..' / 'escaped', self.scratch / 'ghost' / '..' / 'target')
        cases = [(path, f'Evidence path must not contain "..": {path}') for path in traversals]
        cases.extend([(path, f'Unexpected evidence symlink: {self.canonical_scratch / path.name}')
                      for path in (linked, dangling)])
        cases.append((decoy, f"[Errno {errno.EEXIST}] File exists: {str(decoy.resolve())!r}"))
        cases.extend((self.scratch / f'bad{character}export',
                      'Evidence path contains a character unsafe for the OCI exporter') for character in ',"\r\n')
        for path, message in cases:
            with self.subTest(path=path):
                self.assert_result(self.run_image(evidence=path), 1, stderr=IMAGE_FAILURE + message + '\n')
        self.assertEqual(list(decoy.iterdir()), [])
        for name in ('uncreated', 'escaped', 'ghost', 'target'):
            self.assertFalse((self.scratch / name).exists(), name)
        self.assertEqual([call['tool'] for call in self.child_calls()], ['uname'] * len(cases))

    def test_refuses_linked_or_conflicting_builder_outputs(self):
        OciLayout().write(self.fixture)
        sentinel = self.scratch / 'sentinel'
        sentinel.write_bytes(b'untouched')
        evidence = self.evidence.resolve()
        output = evidence / 'image.oci.tar'
        archive = evidence / 'trial-1.oci.tar'
        report = evidence / 'trial-1.json'
        for action, message, names in [
                ('archive-link', f'OCI archive is not a regular file: {output}', {output.name}),
                ('archive-dangling-link', f'OCI archive is not a regular file: {output}', {output.name}),
                ('archive-fifo', f'OCI archive is not a regular file: {output}', {output.name}),
                ('trial-archive-exists', f'OCI trial archive already exists: {archive}', {output.name, archive.name}),
                ('trial-archive-link', f'OCI trial archive already exists: {archive}', {output.name, archive.name}),
                ('trial-report-link', f'OCI report already exists: {report}', {archive.name, report.name})]:
            with self.subTest(action=action):
                self.assert_result(self.run_image(FIXTURE_ACTION=action), 1, 'builder trial 1\n',
                                   IMAGE_FAILURE + message + '\n')
                self.assertEqual({p.name for p in self.evidence.iterdir()}, {'inputs.json', *names})
                self.assertEqual(sentinel.read_bytes(), b'untouched')
                if action == 'trial-archive-exists':
                    self.assertEqual(archive.read_bytes(), b'do not overwrite')
            self.reset_build()
        for action in ('existing-exporter-link', 'existing-exporter-dangling-link'):
            with self.subTest(action=action):
                self.assert_result(self.run_image(FIXTURE_ACTION=action), 1,
                                   stderr=IMAGE_FAILURE + f'OCI build output already exists: {output}\n')
                self.assertEqual([call['tool'] for call in self.child_calls()], ['uname', 'git', 'git'])
                self.assertEqual({p.name for p in self.evidence.iterdir()}, {'inputs.json', output.name})
                self.assertTrue(output.is_symlink())
                self.assertEqual(sentinel.read_bytes(), b'untouched')
                self.assertFalse((self.scratch / 'missing').exists())
            self.reset_build()

        inputs = evidence / 'inputs.json'
        self.assert_result(self.run_image(FIXTURE_ACTION='inputs-link'), 1,
                           stderr=IMAGE_FAILURE + f'OCI report already exists: {inputs}\n')
        self.assertEqual([call['tool'] for call in self.child_calls()], ['uname', 'git', 'git'])
        self.assertEqual(list(evidence.iterdir()), [inputs])
        self.assertTrue(inputs.is_symlink())
        self.assertEqual(sentinel.read_bytes(), b'untouched')

    def test_tar_members_must_be_unique_safe_and_readable(self):
        files = OciLayout().contents()
        cases = [
            ([], 'Missing OCI archive member: index.json'),
            ([('index.json', files['index.json'])], 'Duplicate OCI archive member: index.json'),
            ([('./index.json', files['index.json'])], 'Duplicate OCI archive member: index.json'),
        ]
        for name in ('/index.json', 'blobs/../index.json', 'blobs\\outside'):
            cases.append(([(name, b'bad path')], f'Unsafe OCI archive member name: {name!r}'))
        nul_path = tarfile.TarInfo('placeholder')
        nul_path.pax_headers = {'path': 'file\0name'}
        cases.append(([(nul_path, b'invalid name')], "Unsafe OCI archive member name: 'file\\x00name'"))
        bad_time = tarfile.TarInfo('bad-time')
        bad_time.pax_headers = {'mtime': 'NaN'}
        cases.append(([(bad_time, b'invalid timestamp')], 'Invalid OCI archive member timestamp: bad-time'))
        for kind in (tarfile.SYMTYPE, tarfile.LNKTYPE, tarfile.FIFOTYPE):
            info = tarfile.TarInfo('unreferenced')
            info.type = kind
            info.linkname = 'index.json'
            cases.append(([(info, None)], 'Invalid OCI archive member: unreferenced'))
        for extras, message in cases:
            with self.subTest(message=message, extras=extras):
                members = [*(files.items() if extras else []), *extras]
                write_tar(self.fixture, members)
                self.assert_invalid(message, self.inspect, self.fixture)
        directory = tarfile.TarInfo('index.json')
        directory.type = tarfile.DIRTYPE
        write_tar(self.fixture, [(directory, None)])
        self.assert_invalid('OCI archive member is not a regular file: index.json', self.inspect, self.fixture)
        write_tar(self.fixture, files.items())
        with patch.object(tarfile.TarFile, 'extractfile', return_value=None):
            self.assert_invalid('Cannot read OCI archive member: index.json', self.inspect, self.fixture)
        negative_size = tarfile.TarInfo('negative-size')
        negative_size.size = -1
        with patch.object(tarfile.TarFile, '__iter__', return_value=iter([negative_size])):
            self.assert_invalid('Invalid OCI archive member: negative-size', self.inspect, self.fixture)

    def test_missing_or_corrupt_tar_end_and_compressed_tar(self):
        expected = OciLayout().write(self.fixture)
        data = self.fixture.read_bytes()
        with tarfile.open(self.fixture) as archive:
            archive.getmembers()
            end = archive.offset
        for tail in (b'', b'\0' * 512, b'bad header' + b'\0' * 1014):
            with self.subTest(tail=tail[:12], length=len(tail)):
                self.fixture.write_bytes(data[:end] + tail)
                self.assert_invalid('Missing OCI tar end markers', self.inspect, self.fixture)
        compressed = gzip.compress(data, mtime=0)
        self.fixture.write_bytes(compressed)
        self.assertEqual(self.inspect(self.fixture), dict(expected, archiveSha256=sha256(compressed)))
        bad_gzip_crc = bytearray(compressed)
        bad_gzip_crc[-8] ^= 1
        bad_bzip2_crc = bytearray(bz2.compress(data + b'\0' * tarfile.RECORDSIZE))
        bad_bzip2_crc[-3] ^= 1
        for case, corrupt in [('truncated gzip data', compressed[:len(compressed) // 2]),
                              ('truncated gzip trailer', compressed[:-4]), ('gzip trailer CRC', bad_gzip_crc),
                              ('bzip2 trailer CRC', bad_bzip2_crc)]:
            with self.subTest(case=case):
                self.fixture.write_bytes(corrupt)
                self.assert_invalid('fixture-1.tar: corrupt OCI tar archive', self.inspect, self.fixture)

    def test_corrupt_zstd_archive_reports_a_clean_error(self):
        try:
            from compression import zstd
        except ImportError:
            self.skipTest('compression.zstd is unavailable')

        OciLayout().write(self.fixture)
        compressed = zstd.compress(self.fixture.read_bytes())
        # Put the bad checksum after a valid tar so the error occurs while reading the archive.
        trailer = bytearray(zstd.compress(b'\0' * tarfile.BLOCKSIZE,
                                         options={zstd.CompressionParameter.checksum_flag: 1}))
        trailer[-1] ^= 1
        self.fixture.write_bytes(compressed + trailer)
        self.assert_result(self.run_image(), 1, 'builder trial 1\n',
                           IMAGE_FAILURE + 'trial-1.oci.tar: corrupt OCI tar archive\n')

    def test_oci_json_and_index_shapes(self):
        for data, message in [
                (b'{', 'index.json: invalid OCI JSON'),
                (b'{"x":"\xff"}', 'index.json: invalid OCI JSON'),
                ('{"manifests":[]}'.encode('utf-16'), 'index.json: invalid OCI JSON'),
                (b'{"manifests":[],"manifests":[]}', 'index.json: invalid OCI JSON'),
                (b'{"manifests":[],"number":NaN}', 'index.json: invalid OCI JSON'),
                (b'{"manifests":[],"number":1e999}', 'index.json: invalid OCI JSON'),
                (b'[]', 'index.json: expected an OCI JSON object'),
                (b'{"config":{}}', 'OCI index is missing manifests'),
                (b'{"manifests":{"digest":"sha256:x"}}', 'OCI manifests must be a list'),
                (b'{"manifests":[]}', 'Expected one platform and no attestations'),
                (b'{"manifests":[{},{}]}', 'Expected one platform and no attestations'),
                (b'{"manifests":[null]}', 'Invalid OCI blob digest'),
        ]:
            with self.subTest(data=data):
                write_tar(self.fixture, [('index.json', data)])
                self.assert_invalid(message, self.inspect, self.fixture)
        write_tar(self.fixture, OciLayout().contents().items())
        with patch.object(json, 'loads', side_effect=RecursionError):
            self.assert_invalid('index.json: invalid OCI JSON', self.inspect, self.fixture)
        for data, message in [(b'{}', 'OCI image manifest is missing config'),
                              (b'{"config":{}}', 'OCI image manifest layers must be a list'),
                              (b'{"config":{},"layers":{}}', 'OCI image manifest layers must be a list'),
                              (b'{"config":null,"layers":[]}', 'Invalid OCI blob digest'),
                              (b'[]', 'expected an OCI JSON object'), (b'{', 'invalid OCI JSON')]:
            with self.subTest(manifest=data):
                layout = OciLayout()
                files = layout.contents(manifest_bytes=data)
                if data in (b'[]', b'{'):
                    message = f'{blob_path(layout.image)}: {message}'
                write_tar(self.fixture, files.items())
                self.assert_invalid(message, self.inspect, self.fixture)
        for data, diagnostic in [(b'\xff', 'invalid OCI JSON'), (b'null', 'expected an OCI JSON object')]:
            layout = OciLayout()
            layout.manifest['config'] = layout.add(data)
            write_tar(self.fixture, layout.contents().items())
            self.assert_invalid(f'{blob_path(layout.manifest["config"])}: {diagnostic}', self.inspect, self.fixture)

    def test_rejects_unserializable_depth_before_creating_a_report(self):
        report = self.scratch / 'deep.json'
        write_report = runpy.run_path(str(IMAGE))['write_report']
        with patch.object(json, 'dumps', side_effect=RecursionError):
            self.assert_invalid('deep.json: OCI report JSON is too deeply nested', write_report, report, {})
        self.assertFalse(report.exists())

    def test_every_manifest_config_and_layer_blob_is_present_and_verified(self):
        layout = OciLayout()
        files = layout.contents(nested=True)
        index_blob = json.loads(files['index.json'])['manifests'][0]
        for descriptor in (index_blob, layout.image, layout.manifest['config'], *layout.manifest['layers']):
            path = blob_path(descriptor)
            for remove in (True, False):
                with self.subTest(path=path, remove=remove):
                    broken = files.copy()
                    if remove:
                        del broken[path]
                    else:
                        broken[path] = b'wrong bytes'
                    write_tar(self.fixture, broken.items())
                    self.assert_invalid(f'Missing OCI archive member: {path}' if remove else 'OCI blob digest mismatch',
                                        self.inspect, self.fixture)
        for bad_digest in (None, [], '', f'sha512:{"0" * 64}', f'sha256:{"." * 64}', f'sha256:{"A" * 64}'):
            with self.subTest(digest=bad_digest):
                layout = OciLayout()
                layout.manifest['layers'][0]['digest'] = bad_digest
                write_tar(self.fixture, layout.contents().items())
                self.assert_invalid('Invalid OCI blob digest', self.inspect, self.fixture)
        for size in (0, -1, '1', True):
            with self.subTest(size=size):
                layout = OciLayout(layers=(b'x',))
                descriptor = layout.manifest['layers'][0]
                descriptor['size'] = size
                write_tar(self.fixture, layout.contents().items())
                self.assert_invalid(f'OCI blob size mismatch: {descriptor["digest"]}', self.inspect, self.fixture)


APP = 'HVO.SkyMonitor.CameraAgent'
ASSEMBLY = f'{APP}.dll'
CONFIG = f'{APP}.runtimeconfig.json'
DEPS = f'{APP}.deps.json'
ENDPOINTS = f'{APP}.staticwebassets.endpoints.json'
BLAZOR = 'wwwroot/_framework/blazor.web.js'
NATIVE = 'libSkiaSharp.so'
PROVENANCE = 'time-data/provenance.json'
EOP = 'time-data/finals2000A.daily.extended'
LEAP = 'time-data/leap-seconds.list'
PE = 0x80
OPTIONAL = PE + 24
SECTION_TABLE = OPTIONAL + 240
CLI_DIRECTORY = OPTIONAL + 112 + 14 * 8
CLI = 512
R2R = 640
R2R_SECTIONS = R2R + 16
FUNCTIONS = 768


def ready_to_run(rid):
    data = bytearray(1024)
    data[:2] = b'MZ'
    struct.pack_into('<I', data, 0x3c, PE)
    data[PE:PE + 4] = b'PE\0\0'
    struct.pack_into('<HH', data, PE + 4, 0xFD1D if rid == 'linux-x64' else 0xD11D, 1)
    struct.pack_into('<H', data, PE + 20, 240)
    struct.pack_into('<H', data, OPTIONAL, 0x20b)
    struct.pack_into('<I', data, OPTIONAL + 108, 16)
    struct.pack_into('<II', data, CLI_DIRECTORY, 0x2000, 72)
    struct.pack_into('<IIII', data, SECTION_TABLE + 8, 512, 0x2000, 512, CLI)
    struct.pack_into('<I', data, CLI, 72)
    struct.pack_into('<I', data, CLI + 16, 4)
    struct.pack_into('<II', data, CLI + 64, 0x2080, 40)
    struct.pack_into('<IHHII', data, R2R, 0x00525452, 16, 0, 0x4b, 2)
    struct.pack_into('<III', data, R2R_SECTIONS + 12, 118, 0x21a0, 0)
    if rid == 'linux-x64':
        struct.pack_into('<III', data, R2R_SECTIONS, 102, 0x2100, 24)
        struct.pack_into('<IIIIII', data, FUNCTIONS, 0x2140, 0x214c, 0x2180, 0x2150, 0x2160, 0x2190)
    else:
        struct.pack_into('<III', data, R2R_SECTIONS, 102, 0x2100, 16)
        struct.pack_into('<IIII', data, FUNCTIONS, 0x2140, 0x2180, 0x2150, 0x2190)
    return data


def elf(rid):
    native = bytearray(20)
    native[:6] = b'\x7fELF\x02\x01'
    struct.pack_into('<H', native, 18, 62 if rid == 'linux-x64' else 183)
    return native


class PublishContracts(ScratchTest):
    def setUp(self):
        super().setUp()
        self.publish = self.scratch / 'publish dir'
        self.manifest = self.scratch / 'files.json'
        self.report = self.scratch / 'report.json'
        self.functions = runpy.run_path(str(PUBLISH))

    def layout(self, rid='linux-x64'):
        data = {ASSEMBLY: ready_to_run(rid), NATIVE: elf(rid),
                CONFIG: json_bytes({'runtimeOptions': {'frameworks': [{'name': 'Microsoft.NETCore.App'}, {
                    'name': 'Microsoft.AspNetCore.App'}]}}),
                DEPS: json_bytes({'runtimeTarget': {'name': f'.NETCoreApp,Version=v10.0/{rid}'}, 'libraries': {}}),
                ENDPOINTS: json_bytes({'Endpoints': [
                    {'Route': 'index.css', 'ResponseHeaders': [{'Name': 'Last-Modified', 'Value': LAST_MODIFIED},
                                                               {'Name': 'ETag', 'Value': 'unchanged'}]},
                    {'Route': 'index.css.gz', 'ResponseHeaders': [{'Name': 'Last-Modified', 'Value': LAST_MODIFIED}]},
                ]}),
                EOP: b'Earth orientation\n', LEAP: b'Leap seconds\n',
                BLAZOR: b'window.Blazor' + b' ' * 10001, 'wwwroot/index.css': b'a {color: red}'}
        data[PROVENANCE] = json_bytes({'schema': 'hvo-bundled-time-data-v1',
                                      'earthOrientation': {'file': Path(EOP).name, 'sha256': sha256(data[EOP]).upper()},
                                      'leapSeconds': {'file': Path(LEAP).name, 'sha256': sha256(data[LEAP])}})
        for name, content in data.items():
            self.write_file(name, content)
        return data

    def write_file(self, name, content):
        path = self.publish / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(content)
        return path

    def expected_report(self, data, rid='linux-x64'):
        records = [{'path': name, 'bytes': len(data[name]), 'sha256': sha256(data[name])}
                   for name in sorted(data, key=Path)]
        assemblies = [dict(assembly=name, rid=rid, machine='0xfd1d' if rid == 'linux-x64' else '0xd11d',
                           r2rVersion='16.0', flags=75)
                      for name in sorted(data) if name.startswith('HVO.') and name.endswith('.dll') and '/' not in name]
        report = {'rid': rid, 'files': len(data), 'bytes': sum(map(len, data.values())),
                  'nativeFiles': 1, 'staticEndpoints': 2, 'timeDataFiles': [Path(EOP).name, Path(LEAP).name],
                  'assemblies': assemblies}
        return records, report

    def run_publish(self, *, rid='linux-x64', created=CREATED, root=None, manifest=None, report=None):
        return self.run_cli([str(PUBLISH), str(root or self.publish), '--rid', rid, '--created', created,
                             '--manifest', str(manifest or self.manifest), '--report', str(report or self.report)])

    def assert_publish_failure(self, message, **kwargs):
        self.assert_result(self.run_publish(**kwargs), 1, stderr=PUBLISH_FAILURE + message + '\n')

    def assert_publish_success(self, data, rid='linux-x64', **kwargs):
        records, report = self.expected_report(data, rid)
        result = self.run_publish(rid=rid, **kwargs)
        self.assert_result(result, 0, json.dumps(report) + '\n')
        self.assert_json_file(self.manifest, records)
        self.assert_json_file(self.report, report)

    def test_fdd_reports_exact_records_for_both_rids(self):
        for rid in ('linux-x64', 'linux-arm64'):
            with self.subTest(rid=rid):
                data = self.layout(rid)
                name = 'HVO.SkyMonitor.CameraAgent.Common.dll'
                data[name] = data[ASSEMBLY]
                self.write_file(name, data[name])
                self.assert_publish_success(data, rid, root=Path('publish dir'),
                                            manifest=Path('files.json'), report=Path('report.json'))

    def test_accepts_publish_and_evidence_below_a_symlinked_tmpdir(self):
        linked_tmpdir = self.scratch / 'linked tmpdir'
        linked_tmpdir.symlink_to(self.scratch, target_is_directory=True)
        self.assert_publish_success(self.layout(), root=linked_tmpdir / self.publish.name,
                                    manifest=linked_tmpdir / self.manifest.name, report=linked_tmpdir / self.report.name)

    def test_inventories_nested_satellite_assemblies(self):
        data = self.layout()
        name = 'fr/HVO.SkyMonitor.CameraAgent.resources.dll'
        data[name] = b'satellite resources'
        self.write_file(name, data[name])
        self.assert_publish_success(data)

    def test_hashes_same_size_content_changes_and_tracks_added_or_removed_files(self):
        data = self.layout()
        self.assert_publish_success(data)
        path = 'wwwroot/index.css'
        self.assertEqual(len(data[path]), len(b'a {color: tan}'))
        data[path] = b'a {color: tan}'
        self.write_file(path, data[path])
        self.assert_publish_success(data)
        data['wwwroot/nested/extra asset.txt'] = b'another artifact'
        self.write_file('wwwroot/nested/extra asset.txt', data['wwwroot/nested/extra asset.txt'])
        self.assert_publish_success(data)
        (self.publish / path).unlink()
        del data[path]
        self.assert_publish_success(data)

    def test_detects_missing_or_unexpected_artifacts(self):
        self.assert_publish_failure(f'Publish directory is missing or not a directory: {self.publish.resolve()}')
        self.publish.mkdir()
        self.assert_publish_failure('The published-file inventory is empty')
        data = self.layout()
        for name, message in [
                (BLAZOR, 'blazor.web.js is missing or incomplete'),
                (CONFIG, f'{CONFIG} is missing'), (DEPS, f'{DEPS} is missing'), (ENDPOINTS, f'{ENDPOINTS} is missing'),
                (PROVENANCE, f'{PROVENANCE} is missing'), (LEAP, f'{LEAP} is missing'),
                (NATIVE, 'CameraAgent assemblies or native dependencies are missing'),
                (ASSEMBLY, 'CameraAgent assemblies or native dependencies are missing'),
        ]:
            with self.subTest(name=name):
                (self.publish / name).unlink()
                self.assert_publish_failure(message)
            self.write_file(name, data[name])
        for name in ('HVO.SkyMonitor.LogicHost.dll', 'elsewhere/Microsoft.TestPlatform.dll', 'libcoreclr.so',
                     'nested/libhostfxr.so', 'libhostpolicy.so', 'System.Private.CoreLib.dll'):
            with self.subTest(name=name):
                extra = self.write_file(name, data[NATIVE])
                self.assert_publish_failure(f'Forbidden published artifact: {name}')
            extra.unlink()
        name = 'HVO.SkyMonitor.CameraAgent.Tests/1.2.3'
        self.write_file(DEPS, json_bytes(dict(json.loads(data[DEPS]), libraries={name: {}})))
        self.assert_publish_failure(f'Forbidden published artifact: {name}')
        self.assertFalse(self.manifest.exists())
        self.assertFalse(self.report.exists())

    def test_rejects_invalid_fdd_json_and_shapes(self):
        self.layout()
        for name in (CONFIG, DEPS, ENDPOINTS, PROVENANCE):
            path = self.publish / name
            original = path.read_bytes()
            for content, problem in [(b'{"x":"\xff"}', 'is not valid JSON'), (b'{', 'is not valid JSON'),
                                     (b'{"x":1,"x":2}', 'is not valid JSON'), (b'{"x":NaN}', 'is not valid JSON'),
                                     ('{}'.encode('utf-16'), 'is not valid JSON'), (b'[]', 'must contain a JSON object')]:
                with self.subTest(name=name, content=content):
                    path.write_bytes(content)
                    self.assert_invalid(f'{name} {problem}', self.functions['check'], self.publish, 'linux-x64', CREATED)
            path.write_bytes(original)
        with patch.object(json, 'loads', side_effect=RecursionError):
            self.assert_invalid(f'{CONFIG} is not valid JSON', self.functions['check'],
                                self.publish, 'linux-x64', CREATED)
        for options in (None, [], {'frameworks': 'fake'}, {'frameworks': [None]}, {'frameworks': [{}]},
                        {'frameworks': [{'name': ''}]}, {'frameworks': [{'name': 1}]},
                        {'frameworks': [{'name': 'Microsoft.NETCore.App'}], 'includedFrameworks': [{}]},
                        {'frameworks': [{'name': 'Microsoft.NETCore.App'}], 'includedFrameworks': False}):
            with self.subTest(options=options):
                self.write_file(CONFIG, json_bytes({'runtimeOptions': options}))
                self.assert_invalid('CameraAgent must be framework-dependent', self.functions['check'],
                                    self.publish, 'linux-x64', CREATED)
        self.write_file(CONFIG, json_bytes({'runtimeOptions': {'frameworks': [{'name': 'Microsoft.NETCore.App'}]}}))
        for target in (None, [], {'name': []}, {'name': '.NETCoreApp,Version=v10.0/linux-arm64'}):
            with self.subTest(target=target):
                self.write_file(DEPS, json_bytes({'runtimeTarget': target, 'libraries': {}}))
                self.assert_publish_failure('CameraAgent dependency manifest has the wrong RID')
        self.write_file(DEPS, json_bytes({'runtimeTarget': {'name': 'target/linux-x64'}, 'libraries': []}))
        self.assert_publish_failure('CameraAgent dependency manifest libraries must be an object')

    def test_requires_immutable_endpoint_dates_and_a_real_blazor_script(self):
        data = self.layout()
        for content in (b'window.Blazor', b' ' * 10001):
            self.write_file(BLAZOR, content)
            self.assert_publish_failure('blazor.web.js is missing or incomplete')
        self.write_file(BLAZOR, data[BLAZOR])
        for created in ('2026-02-30T09:54:16Z', '2026-10-21', '2026-10-21T09:54:16+01:00'):
            self.assert_publish_failure('--created must be a valid UTC ISO 8601 timestamp', created=created)
        self.assert_publish_failure('index.css: Last-Modified is not the immutable release time',
                                    created='2026-10-21T09:54:17Z')
        self.assert_publish_success(data, created='2026-10-21T09:54:16+00:00')
        valid_header = {'Name': 'Last-Modified', 'Value': LAST_MODIFIED}
        for endpoints, message in [
                ([], 'CameraAgent static endpoints are missing'), ({}, 'CameraAgent static endpoints are missing'),
                ([None], 'Invalid CameraAgent static endpoint'),
                ([{'ResponseHeaders': [valid_header]}], 'Invalid CameraAgent static endpoint'),
                ([{'Route': 'app.css', 'ResponseHeaders': None}], 'app.css: invalid static endpoint response headers'),
                ([{'Route': 'app.css', 'ResponseHeaders': [{}]}], 'app.css: invalid static endpoint response headers'),
                ([{'Route': 'app.css', 'ResponseHeaders': []}], 'app.css: Last-Modified is not the immutable release time'),
                ([{'Route': 'app.css', 'ResponseHeaders': [valid_header, valid_header]}],
                 'app.css: Last-Modified is not the immutable release time')]:
            with self.subTest(endpoints=endpoints):
                self.write_file(ENDPOINTS, json_bytes({'Endpoints': endpoints}))
                self.assert_invalid(message, self.functions['check'], self.publish, 'linux-x64', CREATED)

    def test_time_data_requires_two_safe_distinct_names_and_matching_hashes(self):
        data = self.layout()
        self.write_file(LEAP, b'changed bytes')
        self.assert_publish_failure(f'{LEAP} does not match its provenance SHA-256')
        self.write_file(LEAP, data[LEAP])
        for name in ('../outside', '/etc/name', 'sub\\file', '.', '..', 'name\0tail', ''):
            with self.subTest(name=name):
                provenance = json.loads(data[PROVENANCE])
                provenance['earthOrientation']['file'] = name
                self.write_file(PROVENANCE, json_bytes(provenance))
                self.assert_publish_failure(f'{PROVENANCE} does not name a file for earthOrientation')
        for digest in ('x' * 64, '1', None):
            with self.subTest(digest=digest):
                provenance = json.loads(data[PROVENANCE])
                provenance['earthOrientation']['sha256'] = digest
                self.write_file(PROVENANCE, json_bytes(provenance))
                self.assert_publish_failure(f'{PROVENANCE} does not give a SHA-256 for earthOrientation')
        provenance = json.loads(data[PROVENANCE])
        self.write_file(PROVENANCE, json_bytes(dict(provenance, schema='other')))
        self.assert_publish_failure(f'{PROVENANCE} is not hvo-bundled-time-data-v1')
        self.write_file(PROVENANCE, json_bytes(dict(provenance, leapSeconds=provenance['earthOrientation'])))
        self.assert_publish_failure(f'{PROVENANCE} must name two distinct files')

    def test_rejects_corrupt_or_wrong_architecture_native_files(self):
        self.layout()
        extra = 'nested/libextra.so.2'
        for data in (elf('linux-arm64'), elf('linux-x64')[:19], b'\x7fE', b'not ELF',
                     b'\x7fELF\x02\x02' + elf('linux-x64')[6:]):
            with self.subTest(data=data):
                self.write_file(extra, data)
                self.assert_publish_failure(f'{extra}: native-library architecture mismatch for linux-x64')

    def test_rejects_unsafe_publish_files_before_opening_them(self):
        data = self.layout()
        linked_root = self.scratch / 'linked publish'
        linked_root.symlink_to(self.publish, target_is_directory=True)
        self.assert_publish_failure(f'Unexpected publish path symlink: {self.canonical_scratch / linked_root.name}',
                                    root=linked_root)
        traversal = linked_root / '..' / self.publish.name
        self.assert_publish_failure(f'Unexpected ".." in publish path: {traversal}', root=traversal)
        external = self.scratch / 'external'
        external.write_bytes(data[BLAZOR])
        blazor = self.publish / BLAZOR
        blazor.unlink()
        blazor.symlink_to(external)
        self.assert_publish_failure(f'Unexpected published symlink: {BLAZOR}')
        blazor.unlink()
        os.mkfifo(blazor)
        self.assert_publish_failure(f'Unexpected non-regular published file: {BLAZOR}')
        blazor.unlink()
        blazor.write_bytes(data[BLAZOR])
        time_data = self.publish / 'time-data'
        moved = self.scratch / 'time-data'
        time_data.rename(moved)
        time_data.symlink_to(moved, target_is_directory=True)
        self.assert_publish_failure('Unexpected published symlink: time-data')
        time_data.unlink()
        moved.rename(time_data)
        (time_data / 'broken').symlink_to(time_data / 'missing')
        self.assert_publish_failure('Unexpected published symlink: time-data/broken')

    def test_bounds_pe_and_managed_native_headers(self):
        data = ready_to_run('linux-x64')
        path = self.write_file(ASSEMBLY, data)
        inspect = self.functions['inspect_r2r']
        truncated = 'truncated PE/R2R header'
        outside = 'CLI/R2R RVA outside file sections'
        for cut, message in [(0, 'missing PE header'), (2, truncated), (0x3f, truncated), (PE + 2, 'missing PE signature'),
                             (PE + 22, truncated), (SECTION_TABLE - 1, truncated), (SECTION_TABLE + 24, truncated),
                             (len(data) - 1, outside)]:
            with self.subTest(cut=cut):
                path.write_bytes(data[:cut])
                self.assert_invalid(f'{ASSEMBLY}: {message}', inspect, path, 'linux-x64')
        for offset, fmt, value, message in [
                (0x3c, '<I', 0x7fffffff, 'missing PE signature'),
                (PE + 4, '<H', 0x8664, 'machine 0x8664 is not linux-x64 R2R'),
                (PE + 20, '<H', 112, 'expected PE32+ header'),
                (OPTIONAL, '<H', 0x10b, 'expected PE32+ header'),
                (OPTIONAL + 108, '<I', 14, 'no CLI directory'),
                (OPTIONAL + 108, '<I', 17, 'invalid PE data directory count'),
                (CLI_DIRECTORY, '<I', 0, 'missing CLI header'),
                (CLI_DIRECTORY + 4, '<I', 71, 'missing CLI header'),
                (CLI_DIRECTORY + 4, '<I', 513, outside),
                (SECTION_TABLE + 8, '<I', 71, outside),
                (SECTION_TABLE + 20, '<I', 0, outside),
                (CLI, '<I', 0, 'missing CLI header'), (CLI, '<I', 73, 'missing CLI header'),
                (CLI + 16, '<I', 0, 'not ReadyToRun (missing managed-native header)'),
                (CLI + 64, '<I', 0, 'not ReadyToRun (missing managed-native header)'),
                (CLI + 68, '<I', 15, 'not ReadyToRun (missing managed-native header)'),
                (CLI + 68, '<I', 0x7fffffff, outside),
        ]:
            with self.subTest(offset=offset, value=value):
                changed = bytearray(data)
                struct.pack_into(fmt, changed, offset, value)
                path.write_bytes(changed)
                self.assert_invalid(f'{ASSEMBLY}: {message}', inspect, path, 'linux-x64')

    def test_rejects_corrupt_r2r_sections_and_runtime_functions_on_both_rids(self):
        inspect = self.functions['inspect_r2r']
        path = self.write_file(ASSEMBLY, b'')
        outside = 'CLI/R2R RVA outside file sections'
        for rid, size, other_size in (('linux-x64', 12, 8), ('linux-arm64', 8, 12)):
            data = ready_to_run(rid)
            invalid_function = f'invalid ReadyToRun runtime function for {rid}'
            invalid_size = f'invalid ReadyToRun runtime functions size for {rid}'
            unwind = FUNCTIONS + size - 4
            cases = [
                (R2R, '<I', 0, 'missing or composite ReadyToRun header'),
                (R2R + 4, '<H', 15, 'missing or composite ReadyToRun header'),
                (R2R + 8, '<I', 0x10, 'missing or composite ReadyToRun header'),
                (R2R + 8, '<I', 0x20, 'missing or composite ReadyToRun header'),
                (R2R + 12, '<I', 0, 'invalid ReadyToRun section table'),
                (R2R + 12, '<I', 3, 'invalid ReadyToRun section table'),
                (R2R_SECTIONS, '<I', 103, 'no ReadyToRun runtime functions'),
                (R2R_SECTIONS + 12, '<I', 115, 'composite ReadyToRun section'),
                (R2R_SECTIONS + 12, '<I', 116, 'composite ReadyToRun section'),
                (R2R_SECTIONS + 12, '<I', 102, 'invalid ReadyToRun section order'),
                (R2R_SECTIONS + 12, '<I', 101, 'invalid ReadyToRun section order'),
                (R2R_SECTIONS + 4, '<I', 0x2200, outside),
                (R2R_SECTIONS + 16, '<I', 0x2201, outside),
                (R2R_SECTIONS + 8, '<I', 0, invalid_size),
                (R2R_SECTIONS + 8, '<I', size + 1, invalid_size),
                (R2R_SECTIONS + 8, '<I', other_size, invalid_size),
                (FUNCTIONS, '<I', 0, invalid_function),
                (FUNCTIONS + size, '<I', 0x2140, invalid_function),
                (unwind, '<I', 0, invalid_function), (unwind, '<I', 0x2181, invalid_function),
                (unwind, '<I', 0x2200, outside),
            ]
            if rid == 'linux-x64':
                cases.append((FUNCTIONS + 4, '<I', 0x2140, invalid_function))
                cases.append((FUNCTIONS + 4, '<I', 0x2201, outside))
            else:
                cases.append((FUNCTIONS, '<I', 0x2141, invalid_function))
                cases.append((FUNCTIONS + size, '<I', 0x2200, outside))
            for offset, fmt, value, message in cases:
                with self.subTest(rid=rid, offset=offset, value=value):
                    changed = bytearray(data)
                    struct.pack_into(fmt, changed, offset, value)
                    path.write_bytes(changed)
                    self.assert_invalid(f'{ASSEMBLY}: {message}', inspect, path, rid)

    def test_publish_parser_failures_produce_no_success_or_evidence(self):
        data = self.layout()
        for name, content, message in [
                (ASSEMBLY, b'MZ', f'{ASSEMBLY}: truncated PE/R2R header'),
                (CONFIG, b'{"runtimeOptions":null}', 'CameraAgent must be framework-dependent'),
                (PROVENANCE, b'{"schema":"\xff"}', f'{PROVENANCE} is not valid JSON'),
                (ENDPOINTS, b'{"Endpoints":[4]}', 'Invalid CameraAgent static endpoint'),
        ]:
            with self.subTest(name=name):
                self.write_file(name, content)
                self.assert_publish_failure(message)
                self.assertEqual({p.name for p in self.scratch.iterdir()}, {self.publish.name})
            self.write_file(name, data[name])

    def test_preflights_both_output_paths_before_writing(self):
        self.layout()
        self.manifest.write_bytes(b'old manifest')
        target = self.scratch / 'other file'
        target.write_bytes(b'untouched')
        self.report.symlink_to(target)
        fifo = self.scratch / 'fifo'
        os.mkfifo(fifo)
        linked = self.scratch / 'linked evidence'
        linked.symlink_to(self.publish, target_is_directory=True)
        missing = self.scratch / 'absent'
        traversal = linked / '..' / 'output.json'
        leaf_message = f'Unexpected evidence symlink: {self.canonical_scratch / self.report.name}'
        traversal_message = f'Unexpected ".." in evidence: {traversal}'
        self.assert_publish_failure(leaf_message, manifest=self.report)
        self.assert_publish_failure(traversal_message, manifest=traversal)
        for path, message in [
                (self.report, leaf_message),
                (linked / 'report.json', f'Evidence path is inside the publish directory: {self.publish.resolve() / "report.json"}'),
                (traversal, traversal_message),
                (fifo, f'Evidence path is not a regular file: {fifo.resolve()}'),
                (missing / 'report.json', f'Evidence parent is missing or not a directory: {missing.resolve()}'),
                (self.manifest, '--manifest and --report must name different files'),
        ]:
            with self.subTest(path=path):
                self.assert_publish_failure(message, report=path)
                self.assertEqual(self.manifest.read_bytes(), b'old manifest')
                self.assertEqual(target.read_bytes(), b'untouched')
                self.assertEqual({p.name for p in self.scratch.iterdir()},
                                 {self.publish.name, self.manifest.name, target.name, self.report.name,
                                  fifo.name, linked.name})

    def test_rejects_evidence_inside_a_relative_publish_directory(self):
        data = self.layout()
        relative_root = Path(self.publish.name)
        for kind in ('manifest', 'report'):
            with self.subTest(kind=kind):
                self.assert_publish_failure(
                    f'Evidence path is inside the publish directory: {self.publish.resolve() / CONFIG}',
                    root=relative_root, **{kind: relative_root / CONFIG})
                self.assertEqual((self.publish / CONFIG).read_bytes(), data[CONFIG])
                self.assertFalse(self.manifest.exists())
                self.assertFalse(self.report.exists())

    def test_replaces_existing_output_without_rewriting_its_other_hardlinks(self):
        data = self.layout()
        os.link(self.publish / CONFIG, self.manifest)
        self.report.write_text('old report', encoding='utf-8')
        self.assert_publish_success(data)
        self.assertEqual((self.publish / CONFIG).read_bytes(), data[CONFIG])
        self.assertEqual({p.name for p in self.scratch.iterdir()},
                         {self.publish.name, self.manifest.name, self.report.name})

    def test_cleans_staged_outputs_on_write_error_without_replacing_either_file(self):
        self.layout()
        self.manifest.write_bytes(b'old manifest')
        self.report.write_bytes(b'old report')
        make_temp = tempfile.NamedTemporaryFile
        failure = OSError('cannot stage report')

        def open_stage(*args, **kwargs):
            if len(list(self.scratch.iterdir())) > 3:
                raise failure
            return make_temp(*args, **kwargs)

        with patch.object(tempfile, 'NamedTemporaryFile', side_effect=open_stage):
            with self.assertRaises(OSError) as error:
                self.functions['write_evidence'](self.publish, self.manifest, self.report, [], {})
        self.assertIs(error.exception, failure)
        self.assertEqual(self.manifest.read_bytes(), b'old manifest')
        self.assertEqual(self.report.read_bytes(), b'old report')
        self.assertEqual({p.name for p in self.scratch.iterdir()},
                         {self.publish.name, self.manifest.name, self.report.name})


if __name__ == '__main__':
    unittest.main()
