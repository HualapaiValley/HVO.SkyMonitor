# CameraAgent Deployment Installer

The `hvo-sky-install` self-contained Linux CLI installs one local, standalone
VirtualSky CameraAgent without a repository checkout or a target-host .NET
runtime. Docker Engine and the Compose plugin are the only application-runtime
prerequisites; the host must also pass the [host prerequisites](#host-prerequisites)
that install and `install --dry-run` evaluate. The CameraAgent image comes from a
published release's files ([Release Install](#release-install)) or from an image
the operator names, and the catalog from a verified local bundle.

**Running it.** A release-based install puts `hvo-sky-install` in `/usr/local/sbin` for the machine and
`~/.local/bin` for the runtime user, both mode `0755`. Include `~/.local/bin` in PATH when your shell does not already.
The first invocation uses the release's `hvo-sky-install-linux-arm64` or `hvo-sky-install-linux-x64`, or
[`install.sh`](#installsh). Later runs use the installed command:

```bash
hvo-sky-install status
hvo-sky-install cameraagent upgrade --instance-id <uuid> --release /path/to/release
```

Both installed copies come from the release, verified against `release.json` and `SHA256SUMS`. Upgrade keeps the
replaced copies beside them as `hvo-sky-install.previous`. Once an executable durable copy exists, usage, resume
and reinstall hints name its path. Before one exists, hints name
the running release installer; a failed initial bootstrap can be repeated with `install.sh` and the same arguments.
The installer finishes the current operation itself; it does not hand execution to the newly published binary.

Before publishing, the installer requires each destination folder and ancestor to be owned by the installing user or
root, with no world write permission. Group write is allowed only for the installing user's private group: the folder's
gid must equal the user's primary gid, its group name must equal the account name, no other supplementary member may
belong to it, and no other account may use that primary gid. This requires a verified complete source: `/etc/nsswitch.conf`
must contain exactly one `passwd: files` and one `group: files` entry, with `initgroups` absent or exactly `initgroups: files`.
Configuration tokens must be ASCII. ASCII whitespace and full-line comments are allowed; comment text after an
ASCII whitespace prefix and `#` may contain Unicode. Physical LF separates entries (CRLF is accepted); a bare CR
does not start another entry. Inline `#` suffixes on account-provider entries are refused, because
[glibc 2.41 scans those suffixes as source tokens](https://github.com/bminor/glibc/blob/glibc-2.41/nss/nss_action_parse.c)
without first stripping them as comments. The installer reads the complete `/etc/group` and `/etc/passwd` files directly;
unreadable, malformed or ambiguous configuration or account data refuses group-writable destinations. Additional or
unknown providers (including `sss`, `systemd` and `compat`), action clauses and duplicate entries are conservatively
refused: successful `getent` output does not prove that another account was not omitted. In particular,
[SSSD disables enumeration by default](https://github.com/SSSD/sssd/blob/master/src/man/sssd.conf.5.xml), and
[systemd can supply additional accounts and memberships](https://www.freedesktop.org/software/systemd/man/257/nss-systemd.html).
The glibc configuration templates in [Debian 13](https://deb.debian.org/debian/pool/main/g/glibc/glibc_2.41-12+deb13u4.debian.tar.xz)
and [Raspbian trixie](https://archive.raspbian.org/raspbian/pool/main/g/glibc/glibc_2.41-12%2Brpi1%2Bdeb13u2.debian.tar.xz)
use files-only account sources, but [installing `libnss-systemd` adds a provider](https://packages.debian.org/trixie/libnss-systemd).
Neither cited packaging archive patches the relevant glibc token/comment parsing; this does not assume every
downstream build behaves identically. Inline comments and non-ASCII active configuration therefore remain refused
even where another parser might accept them.
Every group-writable folder or ancestor under such a mixed-provider configuration remains refused; this does not
claim all Debian/Pi images are supported. The owner can deliberately remove group write (`chmod g-w <folder>`) from
each reported folder/ancestor, or use an already trusted destination without group write. Do not disable account
providers to satisfy this check. Folders without group write do not require account enumeration.
Each group-writable destination folder and ancestor must also have no extended
access ACL: present ACL metadata or an inability to confirm its absence is a refusal. Shared groups remain refused.
Newly created program folders, including `~/.local/bin`, receive explicit mode `0755` regardless of umask; existing safe
private-group folders keep their modes.
This also checks destinations retained by an earlier install. Unsafe
folders are refused before changes; fix their ownership/permissions and retry. Both the current command and
`.previous` must match publication records before replacement. An unowned or externally changed recovery file is
preserved and reported; move it aside deliberately before retrying. Publication retains an open verified stage and
checks its device/inode after rename, with recorded old/new intent making interruption recovery repeatable.

Release installs also publish the matching `hvo-sky` runtime client ([hvo-sky.md](hvo-sky.md)). Each instance retains
verified command files by image ID in `state/deployment/programs/`, with its authoritative `path-programs.json` and
image-bound program records. The replaced version is kept as `.previous`. `--image-ref` installs without release
metadata do not install commands. The install record summarizes each program's path, release, and SHA-256 for
both copies. Where instances share a command path, the last install, upgrade, or recovery settlement publishes
that path's version.

A preserved-instance uninstall removes the runtime client when no other installed instance uses it, and keeps the
installer for `reinstall`. Reinstall republishes the retained client. Purge removes the last owner's installer copies
and `.previous` files after deleting its instance tree, settling the install record and durably recording completion.
An interrupted program cleanup resumes from the retained purge evidence with `--resume`.
Shared paths stay while another instance needs them;
files whose contents no longer match the recorded checksum are preserved with an actionable failure.
Admitted test roots map every program destination below `<product-root>/programs/` and never publish to the host's
real PATH folders. Their admitted product root is the virtual filesystem root for destination trust checks; production
checks continue through `/`. Each newly created program directory gets an explicit safe mode, independent of umask.
[Re-running an install](#re-running-an-install) describes how to verify a completed Silo installation.

`hvo-sky-install --version` prints the installer's version and the commit it was built from, as
`<version>+<40-character commit>`, and exits 0. Like `--help`, it needs no Docker and does not read the
[host policy](#production-product-root-on-another-filesystem), so it works even where that policy is refused. A build
given no version is the product version's development build, `X.Y.Z-dev` (`VersionPrefix` in `Directory.Build.props`,
[releases.md](releases.md#the-product-version)), and a build without a checkout or a supplied commit prints
`X.Y.Z-dev+unknown`.
[Build Evidence](#build-evidence) describes how a publish is stamped.

## HVO Install Contract

The shared [HVO product installation and release contract](../hvo-install-contract.md)
is the install experience this installer is being brought to under epic
[#1318](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1318). This
runbook describes the installer as it behaves today.

**Current differences:**

| Contract | Today | Issue |
| --- | --- | --- |
| Installer `hvo-sky-install`, runtime client `hvo-sky` with a terminal UI, and an installer wizard | The `hvo-sky-install` CLI, configured by flags or an [answers file](#answers-file), with the [installer wizard](#installer-wizard) on a terminal. The runtime client [`hvo-sky`](hvo-sky.md), with its terminal UI (`hvo-sky ui`), ships with each release and is installed by hand | [#1317](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1317) |
| `install.sh` entry point with `--check`, `--from DIR`, and `--install-docker` and the like | [`install.sh`](#installsh) checks the host, then verifies the release's installer and small files and starts it, online or with `--from DIR`; it gives `cameraagent install` and `upgrade` the release and the catalog. With no arguments it runs `cameraagent install`. It installs no Docker and changes no boot setting; it names the remedy. The installer itself still needs a command | [#1311](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1311) |
| Command words `install`, `upgrade`, `rollback`, `uninstall`, `status` | Instance commands are grouped under `cameraagent` (`cameraagent install`, `cameraagent upgrade`, ...), because one host holds several instances and the catalogs beside them; `status` is top level | Recorded for contract draft 4 |
| Settings catalogue served by the API | CameraAgent serves the [operator settings catalogue and group writes](../contracts/cameraagent-operator-settings-v1.md) through its operations API; the owner creates API keys for non-browser clients | [#1316](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1316) |
| Baseline image rollback on live state, checkpoint recovery, and durable CameraAgent protected/unprotected disposition (contract section 6) | The installer checkpoints selected SQLite stores at declared boundaries. Manual rollback starts the retained compatible image on the live state. Full instance protection and writer fencing remain separate qualification work. See [CameraAgent lifecycle](#cameraagent-lifecycle) for the commands. | [#1606](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1606) contract; [#1607](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1607) CameraAgent qualification; #1318 is prior delivery history |

## install.sh

Each release carries `install.sh`, the contract's one-line entry point (section 5). The release tool writes the
release's version into it when it builds the release's files; the repository's own copy names no release and refuses
to run. It checks the machine, gets that release's `hvo-sky-install` and the release's small files, verifies them,
and starts the installer with the remaining arguments:

```bash
# Check this machine for the release, changing nothing:
curl -fsSL https://github.com/HualapaiValley/HVO.SkyMonitor/releases/download/v<version>/install.sh | bash -s -- --check

# Install the release, asking on the terminal for what the installer needs (no arguments is cameraagent install):
curl -fsSL https://github.com/HualapaiValley/HVO.SkyMonitor/releases/download/v<version>/install.sh | bash

# Install the release with its settings given; CameraAgent's image is pulled from ghcr.io by its digest:
curl -fsSL https://github.com/HualapaiValley/HVO.SkyMonitor/releases/download/v<version>/install.sh \
  | bash -s -- cameraagent install --friendly-name "North All-Sky Camera" --bind-address 127.0.0.1 --port 5130 ...

# Install from a downloaded release folder, offline:
bash "$release/install.sh" --from "$release" cameraagent install --friendly-name "North All-Sky Camera" ...
```

An integration pre-release is never `latest`, so name its tag as above. Run it as the Docker-capable runtime user, not
as root: the installer refuses root and asks `sudo` itself for the steps that need it. Its own options come before the
installer's arguments, which start at the first argument that is not one of them, or after `--`:

| Option | Meaning |
| --- | --- |
| `--check` | Run the checks below, then stop. Nothing is downloaded or changed |
| `--from DIR` | Take everything from `DIR`, a folder holding the release's files, instead of GitHub and ghcr.io: the installer, `SHA256SUMS`, the catalog and the offline image archive. ghcr.io is never contacted. `DIR`, and every folder above it, must be one that only you and root can change; `DIR` itself must be writable by no one but its owner, even when it is sticky; and the release's files in it must be yours or root's, writable by no one else and not links: the installer reads `release.json`, `SHA256SUMS` and the archive there after `install.sh` has checked them. `DIR` is resolved to its physical path once, when the command line is read, and everything uses that path |
| `-h`, `--help` | Its usage. `--help` after the installer's arguments is the installer's |

A fresh offline install also needs the pinned Silo image for the target Docker daemon. While the target is
connected, pre-pull the image by digest. For an ARM64 daemon, run the command below. For an amd64 daemon, use
`--platform linux/amd64`.

```bash
docker pull --platform linux/arm64 docker.io/pgsty/silo@sha256:c20d112390b9a9ce8c11b8af95ad35bcaa62f4759663c09c936cd8d2b511f329
```

For a disconnected target, save the pinned platform image on a connected machine with Docker's containerd image
store, transfer the tar file, and pass `--silo-image-archive /path/to/silo.tar` to `cameraagent install`. The installer
verifies the archive before loading it. Docker Hub supplies the Silo image under the upstream distribution contract.
See [staging the Silo image](cameraagent-silo-runtime.md#install) for the save command and archive requirements.

**What the installer is given.** `install.sh` adds to the installer's arguments only what the installer is not
already given:

| Command | Online | With `--from DIR` |
| --- | --- | --- |
| `cameraagent install` | `--release <private folder> --image-source registry --catalog-bundle <catalog>` | `--release DIR --no-download --catalog-bundle <catalog>` |
| `cameraagent upgrade` | `--release <private folder> --image-source registry` | `--release DIR --no-download` |
| no arguments | `cameraagent install`, then as above | `cameraagent install`, then as above |
| any other command, or options with no command | nothing | nothing |

- Online, the private folder holds the release's `release.json` and `SHA256SUMS`. Docker pulls CameraAgent's image by
  the digest `release.json` names, after the installer's [pre-import checks](#release-install); the offline image
  archive is never downloaded. While the `skymonitor-cameraagent` package is private, sign in to `ghcr.io` first.
- The bootstrap verifies the release's `<catalog version>.bundle.tar.gz` and unpacks it under
  `hvo-sky/catalogs` in an absolute `XDG_CACHE_HOME`, or in `$HOME/.cache` by default. If that cache is unwritable,
  it prints one warning to stderr and uses the private `$HOME/.local/state/hvo-sky/catalog-cache/catalogs` directory
  (mode `0700`). The installer binds an install to the catalog bundle's path, so keep the cache settings and access
  the same across retries or pass the original path with `--catalog-bundle`. The archive must hold only files in
  its one bundle folder. `--check` evaluates cache access and space without creating directories.
- With no installer arguments, `install.sh` runs `cameraagent install`, as the install contract has it, with an
  install's checks, downloads and hand-over; the installer asks on the terminal for what it needs. `--check` alone
  still stops after the checks.
- `--release`, `--image-ref` or `--image-archive` given by you means no `--release` is added; `--catalog-bundle`
  means no catalog is added; `--image-source` is not added twice; `--config`, which names the whole request, gets
  nothing but `--from`'s `--no-download`. Online, `--image-source archive` is refused, because the archive is not
  downloaded: use `--from DIR`.

**Checks.** All of them run, and every failure is reported, before anything is downloaded or changed:

- Linux on 64-bit ARM or x86-64, with a 64-bit system and glibc, run by someone other than root;
- `curl`, `tar` and `sha256sum`;
- 300 MB free in `TMPDIR` for the download; for an install, 50 MB where the catalog is unpacked, a folder that only you
  and root can change;
- github.com answers, and this machine's clock is within five minutes of its `Date`. With `--from`, github.com not
  answering is only noted. An unsynchronised clock (`timedatectl`) is noted;
- with `--from`, the folder is one only you and root can change and holds, each yours or root's and writable by no one
  else, the installer for this machine, `SHA256SUMS`, `release.json` and, for an install or
  an upgrade, the offline image archive for this machine and, for an install, the star catalog archive: the one
  `<catalog version>.bundle.tar.gz` that `SHA256SUMS` lists other than the standalone `openngc-*` deep-sky archive,
  which is selected separately after installation. Otherwise, for an install or an upgrade, ghcr.io answers;
- for an install (`cameraagent install`, or no command) or an upgrade: Docker answers you and is 20.10 or later with
  Compose v2; `docker info` reports `MemoryLimit`, `CPUCfsQuota` and `PidsLimit` as `true` and at least 2 CPUs; and
  Docker's `DockerRootDir` has 3 GB free. Online, `docker buildx` is 0.8 or later, which the installer uses to read the
  image from the registry before it pulls it. On a Raspberry Pi whose Docker cannot limit memory it names the remedy
  in [Host Prerequisites](#host-prerequisites): append a space and `cgroup_enable=memory` to the single line in
  `/boot/firmware/cmdline.txt`, then reboot. Less memory than the 4 GiB limit is only noted, as the installer notes it.

Other commands, such as `status` and `cameraagent uninstall`, check what they need themselves.
A host that has lost Docker's limits can still be inspected or cleaned up. The installer's
own [host prerequisites](#host-prerequisites) still run, with exact sizes.

**Verification.** The installer for this machine (`hvo-sky-install-linux-arm64` or `hvo-sky-install-linux-x64`),
`SHA256SUMS` and, as the table above needs them, `release.json` and the catalog archive are downloaded, or copied
from `--from`, into a new folder of mode `0700` under `TMPDIR`. `TMPDIR` must be a folder that only you and root can
change. Then:

1. each file's SHA-256 must be the one `SHA256SUMS` lists for it, once;
2. when `gh` is installed and signed in, the build-provenance attestations of `SHA256SUMS` and of the installer must
   name `.github/workflows/prerelease.yml` (for a `-dev.<n>` pre-release; `release.yml` otherwise) at the release's
   tag, built on a GitHub-hosted runner. Without `gh` this is noted and skipped. `SHA256SUMS` is what every other file,
   and the installer's own checks of `release.json` and the image, are checked against;
3. the installer's `--version` must succeed and print `<version>+<40-character commit>`.

The installer is never started before all of this, not even for its `--help` or `--version`, and never as root.

It then runs as you, with your umask, reading the terminal when there is one (never the download), and the folder is
removed afterwards. `install.sh` prints its own messages on standard error, so standard output is the installer's alone:
`--json` output can be redirected to a file. Only `--help` prints on standard output.

**Exit codes**, the install contract's: the installer's when it ran; otherwise `0` when `--check` passed, `1` when a
download failed (running it again continues), `2` for an invalid command line, `3` when a check or the verification
refused and nothing was changed, and `130` when it was interrupted.

`scripts/test:install-sh` tests it with fake commands, as `curl ... | bash` runs it; `scripts/test:release-scripts`
runs those tests ([ci-pipeline.md](ci-pipeline.md#release-script-tests)). For tests only,
`HVO_SKY_INSTALL_TEST_RELEASE_URL` names another address to download the release's files from, so a locally
built release can be served; nothing else should set it. It must be an absolute `https://` URL with a host (anything
else is a usage error), it is handed to curl as `--url`, never as an option, and still fetched over HTTPS alone, and
`install.sh` announces it on standard error whenever it is set.

## Command Surface

The command surface follows section 5 of the install contract (#1315). Instance
commands are grouped under `cameraagent`; every command takes `--json` and
`-h`/`--help`, and `--version` stands alone. A command's `--help` says what it does and lists only the options it takes,
each with what it does; an option it does not list is a usage error (exit `2`). A group's `--help`
(`cameraagent --help`, `catalog --help`, `host --help`), or a group named without a command, lists that group's commands
with what each does.

### Exit codes

Every command ends with one of these codes:

| Code | Meaning | Examples |
| --- | --- | --- |
| `0` | Done. With `--plan`, planning succeeded | An install, a re-run with nothing to change, `status`, `--help` |
| `1` | A step failed. Re-running the same command continues, with `--resume` where the message says so | Docker or CameraAgent did not respond, a verification failed, an install record that could not be written |
| `2` | The command line or the answers file is invalid, or a question had no one to answer it | An unknown option, an answers file with an unknown member, a missing `--friendly-name` without a terminal |
| `3` | Refused, and nothing was changed | Unmet [host prerequisites](#host-prerequisites), including an upgrade on a host that cannot enforce the container limits, a host policy that cannot be trusted, running as root, a re-run that describes a different instance, an incompatible preflight, a [release](#release-install) the installer will not use or whose image is not the release's, an upgrade to the image already active or to an older release, a rollback with no retained previous image |
| `130` | Interrupted by Ctrl+C or SIGTERM | |

With `--json`, a failure or refusal writes one JSON object to standard error:
`{"schemaVersion": 1, "errorCode": "...", "message": "..."}`. A refusal's
`errorCode` is `refused`, except `host-prerequisites` and `state-incompatible`,
which keep their own codes. Without `--json` a refusal reads
`Installation refused: <reason> Nothing was changed.`

Every refusal under [Release Install](#release-install) exits `3`, including a registry the
installer cannot read before it pulls: each is decided before anything is imported, or after an import that is then
removed. When Docker does not remove that import, or its image listing cannot show that it did, the refusal becomes a
failed step instead and exits `1`, naming the images. A load or pull that Docker itself rejects is a failed step and
exits `1`. An upgrade loads an offline
archive after its journal entry, so a loaded image that is not the release's is refused there: the journal settles
it as refused, so it blocks no later operation, and it exits `1` (see below).

Every command makes each check that can refuse before its first write, and a refusal
there is never journaled:

- An install decides the host, the release, the answers against the installed
  instance, the catalog bundle and the persisted state before it prepares anything.
- A lifecycle command decides, before it takes a lock or writes its journal, the
  instance's condition, the availability of a rollback target, an older release, an
  unfinished operation that demands `--resume`, the purge gates, for an upgrade, a
  rollback or a backup that starts the instance the [container limits the host can enforce](#upgrade-rollback-and-the-hosts-limits),
  and for an upgrade whose candidate is known without importing it (the image Docker
  holds, or a release's image read from its archive or registry), the already-active
  and state-contract checks and the state preflight. A registry release image is
  pulled at that point, before any lock, and removed again if it is refused.

Once a command has written, it cannot say nothing changed: a check that stops it
after that point is a failure (exit `1`), journaled so that a re-run or `--resume`
continues. Examples are the state preflight a fresh install repeats once its
configuration is written, and an upgrade candidate that is only known once it is
pulled after the journal entry.

### Plan

`--plan` reports what the command would create, change, leave unchanged or remove,
and writes nothing of the product's: no file, folder, lock or Compose file. It renders
the Compose files in memory, admits the catalog bundle where it lies, and takes only
the locks that already exist. One read needs scratch space: the state preflight reads
a database it catches with an uncommitted transaction (a hot rollback journal)
through a private temporary copy in `TMPDIR`, because SQLite cannot read such a
database safely in place, and removes the copy when it is done. `--dry-run` is its older name and does the
same. Install, its re-run, `cameraagent upgrade`, `reinstall`, `uninstall`
and `purge` report a plan; `reset-state` and the catalog commands report their
existing dry-run output.

A plan checks applicable prerequisites such as the host policy, the release, the
answers against the installed instance, an unfinished lifecycle operation that
demands `--resume`, and whether the instance's persisted state suits its image.
If a check refuses the command, it exits `3` without printing a plan. A fresh
install's plan reports `composeModelSha256` as empty because Docker renders a
Compose model only from files. A release image Docker does not hold
yet, such as the registry image `install.sh` hands an install or an upgrade, is
planned from the image read and checked from the release's archive or registry,
since a plan imports nothing.

A completed Silo re-run plan evaluates the full host prerequisites, including
storage for the product and Docker data roots. It checks that the immutable
inputs match the retained records and that the manifest describes an installed
Silo instance. Runtime verification takes place during the actual re-run, which
can refuse with exit `3` if, for example, CameraAgent is stopped.
[Host prerequisites](#host-prerequisites)

Use the original answers for a completed Silo installation from a local image.
This example uses the default product root and an archive store. Run
`hvo-sky-install cameraagent install --answers silo-camera.json --plan` to see the
plan.

```console
...
Plan:
  unchanged  cameraagent  hvo-skymonitor-8f6a1d0e6c1b4e579a3e2d4b5c6e7f80 (the run verifies it is running, healthy and on the recorded image)
  unchanged  container  hvo-skymonitor-8f6a1d0e6c1b4e579a3e2d4b5c6e7f80-silo (the run verifies the pinned Silo RELEASE.2026-11-12T00-00-00Z image and its runtime shape)
  unchanged  network    hvo-skymonitor-8f6a1d0e6c1b4e579a3e2d4b5c6e7f80_silo (the run verifies it is internal)
  unchanged  silo-store  hvo-8f6a1d0e6c1b4e579a3e2d4b5c6e7f80 (the run verifies the binding from CameraAgent's network)
  unchanged  silo-data-root  /var/lib/hvo-sky/cameraagents/8f6a1d0e-6c1b-4e57-9a3e-2d4b5c6e7f80/silo (the run verifies its filesystem and headroom)
  unchanged  silo-archive  https://archive.example.org (the run verifies it read-only)
Nothing to change: the run verifies the Silo-layout instance.
```

With `--json` the plan is the result's `plan` member: `items`, each with `action`
(`Create`, `Change`, `Unchanged` or `Remove`), `kind`, `target` and `detail`, and the
`summary`. A completed install also reports the plan of what it did, under
`Changes:`. Neither is retained in `installation-result.json`.

### Answers file

`cameraagent install --answers FILE` reads the install from strict JSON with a
schema version. The members are those `--config` reads, under the same names:

```json
{
  "schemaVersion": 1,
  "instanceId": "8f6a1d0e-6c1b-4e57-9a3e-2d4b5c6e7f80",
  "friendlyName": "North All-Sky Camera",
  "ownerEmail": "owner@example.org",
  "bindAddress": "127.0.0.1",
  "port": 5130,
  "catalogBundle": "/path/to/hyg-v4.4-p4-s3-r1.bundle",
  "imageReference": "sha256:<loaded-image-id>",
  "latitudeDegrees": 35.2,
  "longitudeDegrees": -114.1,
  "elevationMeters": 800,
  "timeZoneId": "America/Phoenix",
  "cpus": 2,
  "memory": "4g"
}
```

- `schemaVersion` is required and must be `1`. A member the installer does not
  read, a member given twice, or a file that cannot be read is a usage error (exit
  `2`) naming the file.
- `instanceId` and `friendlyName` are required, so running the file again addresses
  the same instance. Every other member defaults as the command-line option does.
- The other members are `productRoot`, `release` and `imageSource` (`Archive` or
  `Registry`, as `--release` and `--image-source`; see [Release Install](#release-install)),
  `imageArchive`, `imageArchiveSha256`, `passwordFile`, `acknowledgePlaintextHttp`,
  `generatePassword`, `noDownload` and `replayProfile` (`InProcess` for new installs).
  The Silo members are `storageLayout`, `siloImageArchive`, `siloArchiveEndpoint`,
  `siloArchiveBucket`, `siloArchiveCaFile` and `siloArchiveCredentialFile`.
  For a release install, set `release` and omit `imageReference`. The installer
  also refuses `imageArchive` or `imageArchiveSha256` whenever `release` is set.
  Give the run flags `--plan`, `--resume` and `--json` on the command line.
- No secret is ever an answer. A password is given in its own owner-only file
  (`passwordFile`) or generated (`generatePassword`).
- `illuminationMode` optionally selects `LegacyScalarSolar`, `SolarDriven` or
  `ControlledNight` for the VirtualSky module. The direct CLI equivalent is
  `--illumination-mode ControlledNight`. Put the member in the answers file when
  using `--answers`; it is not a command-line override beside that file.
- Only `--cpus`, `--memory`, `--release`, `--image-source`, `--catalog-bundle` and
  `--no-download` may accompany `--answers`. Each overrides the corresponding
  member. For a fresh installation, `--cpus` and `--memory` are optional. The
  release and catalog overrides let [`install.sh`](#installsh) supply its verified
  assets alongside an answers file. Leave `imageReference`, `imageArchive` and
  `imageArchiveSha256` out of an answers file used with `--release`.

`--config FILE` is deprecated. It installs exactly as before and warns: on standard
error, or with `--json` as an `option-deprecated` entry in the result's `warnings`.
To convert a configuration file, add `"schemaVersion": 1` and remove `dryRun`,
`resume` and `json`.

### Installer wizard

On a terminal, an install whose command line leaves a question it cannot go without opens a wizard (install contract
section 5, #1317): the camera's name (`--friendly-name`), its software (`--release`, or `--image-ref`), or the catalog
(`--catalog-bundle`). `install.sh` with no arguments, and `hvo-sky-install` alone on a terminal, are such installs.
Anywhere else nothing is asked, and nothing is read from the input: without a terminal (its input or output is not
one, or `TERM=dumb`), with `--answers`, `--config`, `--plan`, `--dry-run`, `--json` or `--resume`, or with all three
given, a missing value is a usage error (exit `2`) that names it, such as `--friendly-name is required.`

![The wizard's first page at 80 x 24: the installer's name and STEP 1 OF 7 on the top bar, the Camera panel with the camera's name and the new instance ID, Back and Next, the steps and the keys](../images/terminal/install-80x24-1-camera.svg)

The wizard asks only what the command line left. A page whose every question the command line answered is passed
over, and a question it answered shows the answer and the option that gave it:

| Page | Asks | Passed over when the command line gave |
| --- | --- | --- |
| Camera | The camera's name; it shows the instance ID, new or from the saved answers | `--friendly-name` |
| Software | The release folder and where its image comes from, and the catalog bundle | `--release` (or `--image-ref`) and `--catalog-bundle`, as `install.sh` does |
| Network | The address and port CameraAgent's pages listen on, and, for an address other computers reach, that they reach it over plain HTTP | `--bind-address` and `--port`, with `--acknowledge-plaintext-http` for such an address |
| Location | Latitude, longitude, elevation and time zone | All four |
| Limits | CPUs and memory (empty for the [default](#container-resources)) and where archived replays run | `--cpus`, `--memory` and `--replay-profile` |
| Owner | The owner's email, and how the first password is set: the documented one, changed at the first sign-in; generated into a file only the owner can read; or read from a file | `--owner-email`, and `--password-file` or `--generate-password` |
| Review | The plan, and where the answers are saved | Never |

The wizard never asks for a password, and never shows or saves one. Each page refuses an answer the install would
refuse, saying why in a band at the top, and the answers start from those saved by the last run of the wizard
(`~/.config/hvo-sky/install-answers.json`, under `$XDG_CONFIG_HOME` when it is set), so running it again addresses the
same instance and, with nothing different, changes nothing.

The Review page checks the answers exactly as `hvo-sky-install cameraagent install --answers FILE --plan` does, through
the same parser and installer, with a private copy of the answers that it removes; the check changes nothing. A plan
the installer refuses says why and that nothing was changed, and Back changes the answers:

![The Review page at 80 x 24: an OK band, the plan item by item, the save path, and Install](../images/terminal/install-80x24-7-review.svg)

![The Review page when the plan is refused: a REFUSED band naming the port in use, and that nothing was changed](../images/terminal/install-80x24-7-review-refused.svg)

**Install** saves the answers there (`0600`, the default folder `0700`) and closes the wizard. The installer then runs
`hvo-sky-install cameraagent install --answers FILE`, with the release, its image source, the catalog and
`--no-download` beside it when the command line handed them over (they are `install.sh`'s own paths, so they are not
saved). That is the same install, with the same output and [exit codes](#exit-codes), as the command typed. It runs on
the terminal rather than inside the wizard because the installer asks `sudo` for the steps that need root, and `sudo`
may need the terminal for a password. A panel before it says what runs; one after it says the install finished, or why
it stopped and that running the same command again carries on, with the command whole on the line under it:

![What the terminal shows around the install: the Installing panel, the command, the installer's own result, an OK band and the Done panel](../images/terminal/install-80x24-8-done.svg)

Keys: Enter is Next (on the Review page, Install), or presses the button that has the focus; Alt+N and Alt+B are Next
and Back; Tab moves; Up and Down choose an option and scroll the plan; Space ticks a box. **Esc** or **Ctrl+C**, on any
page, closes the wizard: it exits `130` and nothing was changed. A signal does the same.

The wizard is drawn in HVO Dark, CameraAgent's own palette, as RoofController's terminal prototype draws it (#158), and
uses only whole character cells: it is usable at 80 x 24, and from 110 columns it shows every answer so far beside the
page. It never depends on colour alone. A terminal without true colour gets the 16 ANSI colours, `NO_COLOR` gets the
terminal's own colours with bold, underline and reverse video, and a locale that is not UTF-8 gets ASCII frames; see
[`src/HVO.SkyMonitor.TerminalUi`](../../src/HVO.SkyMonitor.TerminalUi/README.md), which also gives the colour tokens:

![The Review page at 120 x 32, with every answer so far in a panel beside it](../images/terminal/install-120x32-7-review.svg)

![The Review page with NO_COLOR: the terminal's own colours, the current step and Install in reverse video](../images/terminal/install-80x24-7-review-nocolor.svg)

Every page's screenshot, at both sizes and in each fallback, is in [`docs/images/terminal`](../images/terminal). The
wizard's tests draw them on Terminal.Gui's in-memory driver, Development v1 CI draws them as SVG in Build and Unit and
keeps them with its evidence, and `scripts/docs:terminal-screenshots` refreshes the folder.

### VirtualSky illumination baseline and active rig

For a fresh virtual-camera installation, add `"illuminationMode": "ControlledNight"`
to the answers file, or pass `--illumination-mode ControlledNight` to a direct
`cameraagent install` invocation. The generated `camera-module.json` then explicitly
sets `module.options.illuminationMode`; its canonical hash is recorded in the
installation manifest and result. The VirtualAsi174Mm rig, processing graph and
sunset-to-sunrise schedule keep their existing semantics. `ControlledNight`
selects simulated night lighting, while celestial time still advances normally.

Omitting the setting preserves the historical `LegacyScalarSolar` default and the
existing generated configuration and request identities. All three named modes
can be explicit; values are case-sensitive and misspellings are usage errors.
Omission and explicit `LegacyScalarSolar` select the same lighting but have
different configuration and request identities. Keep the setting omitted when
resuming or re-running an installation begun without it. A completed Silo
install re-run with a different lighting choice is refused with exit `3`.

The installer baseline is separate from the active named-rig revision. The
supported `camera.skyLighting` setting stages a rig revision for the next start;
it does not rewrite the manifest-bound baseline. Installation verification
continues to hash that baseline file. Upgrade and reinstall preserve it and its
canonical identity. Canonical JSON hashing ignores whitespace and property order.
Use the active-rig setting to change lighting on an existing installation.

### Centered registered stacking

A rolling mean averages detector pixels while stars move. To align the sky to
the middle exposure, choose `centered-registered-stack`. The preset requires
a compatible CameraAgent image, the installed stellar catalog complete through
magnitude 5, and a characterized 16-bit readout up to 6,500,000 delivered pixels.
Leaving out the option keeps the existing choice on upgrade. New VirtualSky
installs without it keep the historical rolling mean.

For a new site, add `--stack-preset centered-registered-stack` to the usual
`cameraagent install` command, or set `"stackPreset": "centered-registered-stack"`
in the install answers. For example, with a verified release and catalog bundle
and an interactive terminal for the remaining site settings, run

```bash
hvo-sky-install cameraagent install --friendly-name "North All-Sky Camera" \
  --release "$release" --catalog-bundle "$catalog" --stack-preset centered-registered-stack
```

For an installed Silo site such as `cameraagent01`, use the instance UUID
from `hvo-sky-install status`. Keep the installed catalog available, finish or
discard pending schedule and rig edits, and clear temporary overrides. Use
configured-basic or the unmodified Reference astrometry preset. For a custom
named graph, save the revision ID and select configured-basic first. After the
switch, **Operations → Health & diagnostics** reports an incompatible selection
under **Registered stack** and points to **Operations → Pipeline** for recovery. Record the
active graph revision and take a [backup](#backup-and-restore) before starting.

1. Upgrade the runtime normally to a release supporting this preset (beta.9
   or later). Verify the instance is healthy before changing its pipeline.
   Skip this image upgrade if already on that release.
2. Use the **currently running immutable image ID** for the separate switch.
   This keeps both sides of rollback readable by the same runtime. Set `id` to
   the instance UUID and `container` to its running CameraAgent container name.

```bash
image=$(docker inspect --format '{{.Image}}' "$container")
hvo-sky-install cameraagent upgrade --instance-id "$id" --image-ref "$image" \
  --stack-preset centered-registered-stack --plan
hvo-sky-install cameraagent upgrade --instance-id "$id" --image-ref "$image" \
  --stack-preset centered-registered-stack
```

Check the plan for the `camera-module.json` change. The switch requires the
recorded installer pipeline and refuses changes to the recorded file. Resolve
drift before retrying. Never remove the journal or reinitialize Silo to fix a
graph conflict. The installer drains capture, keeps the previous configuration,
and verifies the replacement. An interrupted switch uses the same arguments
with `--resume`. Repeating the completed switch on that image leaves the
installation and rollback point unchanged. Use ordinary image upgrades
without the flag thereafter. A new image must support the preset.

The active rig, setpoints, schedule, raw evidence and old graph revisions stay
available. The new configured-basic graph replaces the trailing mean and its
presentation chain. An active Reference astrometry selection is identified by
its creation record. Its old revision is retained. New captures use fixed
exposure measurements and an independent catalog prediction. Do not add a
second Reference astrometry preset.

Allow five captures for the first complete window. At 25 s spacing the center
is two acquisitions behind the latest frame, plus processing time. Check the
reference number and contributor count on Current Sky, then open the matching
Gallery card to inspect its archived view. Low signal, missing neighbors or
unverified registration can leave a single exposure. Check the window reasons
and processing backlog before changing cadence. A successful installation
alone cannot establish alignment for a particular field.

To undo the most recent switch, inspect and then run

```bash
hvo-sky-install cameraagent rollback --instance-id "$id" --plan
hvo-sky-install cameraagent rollback --instance-id "$id"
```

Verify the plan restores the prior configuration. Rollback keeps the capture
history and returns to the configured rolling pipeline. Reselect the retained
Reference astrometry revision if desired. A later upgrade replaces this
one-step rollback point. Keep the backup for longer-term recovery and avoid
running older images against retained centered profiles.

For a separately provisioned physical module, follow the
[ZwoAsi configuration steps](zwo-asi-sdk.md#registered-stack-preset).
The installer creates VirtualSky instances and does not provision USB devices.

### Nightly products and time-lapses

Fresh installs enable `NightlyProducts` and `TimeLapses`. At startup, CameraAgent
binds the still-product preset to the durable fixed-transfer `NightlyPreview`
in the active graph and pins both producers to the active rig. The CameraAgent
image includes FFmpeg and ffprobe for video generation.

Open **Operations → Automations → Definitions** to edit or disable the four
enabled defaults, **Keogram**, **Star trail**, **Daily summary**, and **Time-lapse**.
They run when the local sunrise-to-sunrise reporting period closes, after a
15-minute publication allowance. The star trail selects captures at or below
−18° geometric solar altitude. The other definitions select all actual
sources in the period.

After an upgrade, CameraAgent derives defaults from the active rig and graph
and respects explicit producer settings. It checks still and time-lapse
definitions independently. A saved definition, including a disabled one, or
retained revision history prevents seeding defaults of that task kind.
Restarting preserves definition versions and disabled states. New schedules
start with the next eligible close. Use **Backfill** for earlier reporting
periods within the supported lookback. A rig or fixed-transfer recipe change
can require rebinding an older definition to the new preset in Automations.
See the [local automation runbook](cameraagent-local-automation.md#installer-defaults).

An image upgrade from `v0.10.0-beta.3` keeps the generation 4 graph. Its
`CombinedPreview` uses an adaptive transfer, so the upgrade enables time-lapses
and seeds **Time-lapse**. To adopt the generation 6 graph on the existing Silo
installation, open **Operations → Pipeline → Named graphs → New draft graph**.
This starts with the current installer template. Review it, choose **Save as
draft**, then **Validate** and **Activate** the new revision in **Named graphs**.
For a customized graph, keep your settings by adding the
[durable fixed-transfer preview](cameraagent-still-products.md#source-configuration-and-preset-identity)
to a draft of the active revision and activating that revision instead.
With the new graph active, choose **Operations → Control → Restart
CameraAgent** or run `hvo-sky restart`. CameraAgent binds `NightlyPreview` and
seeds the three still schedules if the still task kind has no saved definitions
or retained history.

Fresh installs write the `CameraAgent__InstallerNightlyDefaults` setting in
`config/secrets`. On the prior filesystem layout, the first installer re-run
after upgrade writes the new secret file and redeploys once. On Silo, completed
installer re-runs verify the retained deployment. The upgraded image uses the
retained installer location setting to enable defaults.

### Re-running an install

For a completed Silo installation, supply its recorded instance ID (`--instance-id`,
or `instanceId` in the answers file) and the original install inputs. Combining
`--instance-id` with `--answers` exits `2`. The re-run verifies the running
CameraAgent and its Silo binding read-only. It checks the recorded image, the
pinned Silo runtime, data-root headroom and the optional archive store. `--plan`
lists the verification items as unchanged. Different install inputs cause a
refusal with exit `3`. To inspect the installed instance, run
`hvo-sky-install cameraagent silo-verify --instance-id UUID`.

For an unfinished install, use `--resume` with the original inputs.

#### When the installer's configuration defaults changed

A fresh install generates `camera-module.json` from the current installer
defaults and the supplied answers. For the procedure to adopt new defaults on
the prior filesystem layout, see the
[pre-baseline deployment runbook](https://github.com/HualapaiValley/HVO.SkyMonitor/blob/7719263037a631fad37b4edcbf6aaffb3d7aa2a5/docs/runbooks/deployment-installer.md#when-the-installers-configuration-defaults-changed).

### Install record

The installer keeps a machine install record at `/etc/hvo-sky/install.json`
(contract section 5), beside the host policy and checked as the policy is: the file
and every directory above it root-owned and not writable by group or other users,
no symbolic or hard link. It holds no secret: one entry per instance under the
production product root.

```json
{
  "schemaVersion": 1,
  "product": "HVO.SkyMonitor",
  "productRoot": "/var/lib/hvo-sky",
  "installerVersion": "0.10.0-beta.1+<commit>",
  "updatedUtc": "2026-10-18T03:00:00+00:00",
  "instances": [
    {
      "component": "CameraAgent",
      "instanceId": "8f6a1d0e-6c1b-4e57-9a3e-2d4b5c6e7f80",
      "friendlyName": "North All-Sky Camera",
      "condition": "Installed",
      "version": null,
      "previousVersion": null,
      "rolledBackFrom": null,
      "imageId": "sha256:...",
      "previousImageId": null,
      "url": "http://127.0.0.1:5130/",
      "resources": { "cpus": 2, "memoryBytes": 4294967296, "pidsLimit": 256, "cpusSetByOperator": false, "memorySetByOperator": false },
      "updatedUtc": "2026-10-18T03:00:00+00:00",
      "lastImageChange": null
    }
  ]
}
```

- PATH program metadata is in the separate `/etc/hvo-sky/install-programs.json` sidecar, with one instance ID and
  `programs` list per release install: name, path, release version, SHA-256 and previous SHA-256. Admitted test roots keep
  it beside their own `operations/install.json`. The instance's retained program sets and shared publication registry
  own those facts; this sidecar projects them and uses the same atomic, fsynced file/directory writes and host-policy
  trust checks as the machine record. Image-only instances have no program entry.
- Schema-1 `install.json` retains exactly the released members shown above. Released installers use a strict reader,
  so adding even an empty `programs` field there would break recovery with an older or `.previous` installer. Older
  installers can still read and maintain `install.json`; they leave PATH programs and the sidecar untouched. Use the
  current durable installer when commands must follow an upgrade or removal.
- The instance's release records (`image-distribution.json` and
  `image-distribution.records.json` in its deployment state, see
  [Release Install](#release-install)) own its installed version. The install
  record keeps no version of its own: whenever it settles an entry it reads
  `version` (the release the running image came from), `previousVersion` and
  `rolledBackFrom` from those records, by image ID. A version is `null` for an image
  given by `--image-ref`, which no release names.
- `lastImageChange` (`Upgrade`, `Rollback` or `null`) is the only fact the record
  adds: which way the image last changed. After an upgrade, `previousVersion` is the
  release before it; after a rollback, `rolledBackFrom` is the release the rollback
  left and `previousVersion` is `null`.
- The instance's own records stay authoritative. Install, upgrade, rollback,
  reinstall and uninstall settle the instance's entry from those records before
  recording completion. A write happens only when the entry changes. `purge`
  removes the entry. A completed Silo install re-run performs read-only
  verification.
- The installer runs as the runtime user, so it changes the root-owned record
  through one narrow `sudo` helper (`internal-record-instance`). The helper accepts
  only the product root and one entry, re-reads the host policy itself, writes only
  for the product root the policy resolves, and holds the host-policy lock. The
  record is read back as the runtime user before the change counts.
- A record that cannot be written, or one the installer did not write and cannot
  read, fails the operation at that point with exit `1`, after its other changes
  are complete; the record is never silently overwritten. Remove a damaged record,
  then re-run the install or rerun a lifecycle command with `--resume` to finish:
  the operation stays resumable until the record is settled. An upgrade settles the
  record after capture has resumed, so a record failure never holds capture paused.
- An admitted test product root (`HVO_INSTALLER_ALLOW_TEST_ROOT=1`) keeps its own
  record, owner-only, at `<product root>/operations/install.json`, so a test never
  writes the machine record.

## Inputs

Supply a downloaded release ([Release Install](#release-install)), or an immutable
CameraAgent repository digest or an already loaded image ID, plus the verified
production catalog bundle. An offline image archive named directly additionally
requires its independently trusted lowercase SHA-256. Never use a mutable image
tag or pass a password on the command line.

The compatibility form below consumes the internally verified local catalog
directory produced by the deterministic catalog tooling:

```bash
hvo-sky-install cameraagent install \
  --friendly-name "North All-Sky Camera" \
  --bind-address 127.0.0.1 \
  --port 5130 \
  --catalog-bundle /path/to/hyg-v4.4-p4-s3-r1.bundle \
  --image-ref sha256:<loaded-image-id> \
  --latitude 35.2 \
  --longitude -114.1 \
  --elevation 800 \
  --time-zone America/Phoenix
```

`--catalog-bundle` is required by an install and by `catalog install`, and names
the bundle directory itself. A release carries its approved bundle as its own
versioned asset, `<catalog version>.bundle.tar.gz`: extract it and pass the
bundle directory. The installer does not take the catalog from a release folder.

`--no-download` performs no Docker registry pull, so the image must come from an
offline archive or already be on the host. With `--release --image-source
registry` that means the host already holds the release's image by its digest;
otherwise the install fails naming that digest reference.

Use `--image-archive /path/to/cameraagent.tar` together with
`--image-archive-sha256 <sha256>` for an offline image load.

A new CameraAgent's first sign-in is the documented default, user name `admin`
and password `skymonitor`, and CameraAgent requires that password to be
replaced at first sign-in (see [Bootstrap And Recovery](#bootstrap-and-recovery)).
`--owner-email` is optional: it sets the owner's durable email, which is also
accepted as a sign-in name, and defaults to the non-routable
`owner@cameraagent.local`. Instead of the default password, use
`--password-file <owner-only-path>` for an operator-chosen temporary password of
8 to 256 characters without control characters, or `--generate-password` for a
random one written to the owner-only `config/owner-bootstrap/temporary-password`.
A password file is read as UTF-8 with only its trailing line ending removed, by
the installer and CameraAgent alike, so leading, trailing, and inner spaces are
part of the password.
`--json` selects the versioned structured result. Its `warnings` array lists each
[advisory host finding](#host-prerequisites) as a `code` and a `message`, and is
empty when there is none; the retained `state/deployment/installation-result.json`
does not carry it, nor the plan.

For a fresh install, `--plan` (also `--dry-run`) checks the host prerequisites,
catalog bundle and candidate image, then renders the configuration and Compose
files in memory. A completed Silo re-run plan checks admission and the retained
installation records, and lists the live checks an actual re-run would perform.
[Plan](#plan)

Missing required values are prompted only on an interactive terminal; without one,
a missing value is a usage error (exit `2`). The install can instead be read from an
[answers file](#answers-file) with `--answers FILE`. `--config FILE`, its deprecated
predecessor, still works and warns: it reads the same members without a schema
version and with the run flags, and cannot be mixed with value options. A
configuration that does not name `productRoot` installs into the production product
root, as the command-line form does; one that names a root keeps it and is validated
like `--product-root`.

To serve the camera on a LAN address, bind it there and acknowledge plaintext
HTTP:

```bash
hvo-sky-install cameraagent install ... \
  --bind-address <host-lan-address> --port 5130 --acknowledge-plaintext-http
```

After `compose up`, the installer waits for health and bootstraps the owner at
the instance's public URL, the same `url` the result reports and every lifecycle
probe uses: the bind address itself, or `localhost` for `0.0.0.0`/`::`. It never
probes `127.0.0.1` for an instance bound elsewhere, because that instance is not
listening there.

## Host Prerequisites

`cameraagent install` and `cameraagent install --dry-run` evaluate every host
prerequisite before the product root is prepared or anything else is created,
and report every finding together so the host can be fixed in one pass:

| Code | Requires |
| --- | --- |
| `docker-memory-limit-unsupported` | `docker info` reports `MemoryLimit: true`, so the Compose `mem_limit` is enforced |
| `docker-cpu-quota-unsupported` | `docker info` reports `CpuCfsQuota: true`, so the Compose `cpus` quota is enforced |
| `docker-pids-limit-unsupported` | `docker info` reports `PidsLimit: true`, so the Compose `pids_limit` is enforced |
| `docker-host-cpus-insufficient` | `docker info` reports at least as many CPUs (`NCPU`) as the CameraAgent [CPU limit](#container-resources); Docker refuses to create a container with a larger quota |
| `product-root-storage-insufficient` | room on the filesystem that holds the product root: twice the catalog bundle and image archive together, plus 1 GiB |
| `docker-root-storage-insufficient` | room on the filesystem that holds Docker's `DockerRootDir`: twice the image archive and 1 GiB |
| `docker-root-unreported` | `docker info` reports an absolute `DockerRootDir` |

One finding is advisory and never refuses: `docker-host-memory-below-limit`
reports that Docker's host has less memory (`MemTotal`) than the CameraAgent
memory limit. The limit is still applied, but it cannot stop CameraAgent from
exhausting that host's memory. The installation proceeds either way. The human
form renders the finding on standard error with the rest of the report. With
`--json` install, standard error is reserved for an error object, so the result on
standard output reports it in `warnings` instead, for the install and the dry run
alike.

A capability `docker info` does not report counts as unsupported. Free space is
measured on the filesystem that actually stores each root, at its nearest
existing ancestor, not on `/`; when the product root and Docker's data root
share one filesystem their requirements are added together. An upgrade likewise
measures the staged archive, snapshot, temporary database copy, concurrent trial
rollback journal and a separate restore-copy allowance against the product root's own filesystem when a migration or retained-state restore requires those phases. Pure image swaps budget only for their archive and headroom. Bulk capture data is never copied, so it is never counted.

A host that cannot enforce the limits would otherwise run CameraAgent unbounded,
so it is refused. On a Raspberry Pi the firmware adds `cgroup_disable=memory` to
the kernel command line, so it is not in `/boot/firmware/cmdline.txt` and there
is nothing there to change. The remedy is to append a space and
`cgroup_enable=memory` to the end of the single line in that file, reboot, and
confirm that `docker info` reports `MemoryLimit`, `CpuCfsQuota`, and `PidsLimit`
as `true`. Each limit finding quotes the cgroup version,
`/sys/fs/cgroup/cgroup.controllers` when it is readable, and Docker's own limit
warnings.

The human form renders every finding and its remedy on standard error. With
`--json` the structured report is written to standard output and standard error
carries one error object with `errorCode` `host-prerequisites`; the exit code is
`3` (refused, nothing changed) either way. The CLI uses SQLite in-process and never
runs `sqlite3`, `jq` or `tar`, so none is required; `install.sh` checks for `tar`
itself, since it unpacks the catalog. An upgrade, recovery that starts the instance
and a backup that starts it check the host's limits ([below](#upgrade-rollback-and-the-hosts-limits)).
Uninstall, purge, and the other lifecycle commands do not evaluate these
prerequisites, so a host that loses limit support can still be cleaned up.

### Upgrade, rollback and the host's limits

An upgrade checks the host's container limits before it changes
anything, with the same checks as an install: `docker-memory-limit-unsupported`,
`docker-cpu-quota-unsupported`, `docker-pids-limit-unsupported` and
`docker-host-cpus-insufficient`, against the limits the instance moves to. An upgrade
measures its own disk space. Swap is
not one of CameraAgent's limits: Docker's own swap warning is quoted beside the
limit findings, as at install. This is install contract section 7, and
RoofController behaves the same way (HVO.RoofController#151).

- **An upgrade is refused** on a host that cannot enforce the limits, or that has
  fewer CPUs than the CPU limit. The refusal lists every finding, with its remedy
  (`cgroup_enable=memory` and a reboot on a Raspberry Pi), and exits `3` with nothing
  changed: it comes before any pull, import, lock or journal. Its `--plan` and its
  `--resume` are refused the same way: resuming goes forward to the candidate, which
  the host cannot bound. Resume an interrupted upgrade after
  the host can enforce the required limits.

## Container Resources

The installer limits the CameraAgent container to **2 CPUs, 4 GiB of memory and
256 PIDs** unless the operator sets other limits, as section 7 of the shared HVO
install contract requires. Raise them when installing:

```bash
hvo-sky-install cameraagent install ... --cpus 3 --memory 6g
```

- `--cpus` is a number from 2 to 1024 with at most two decimal places, such as
  `2.5`.
- `--memory` is whole mebibytes or gibibytes, such as `6144m` or `6g`, from `4g`
  to `1024g`.
- In an [answers file](#answers-file) (or a deprecated `--config` file) they are the
  `cpus` number and the `memory` string, for example `"cpus": 3, "memory": "6g"`.
  Omitting a member or setting it to `null` selects the default at installation.
- A limit below 2 CPUs or 4 GiB is **refused** as a usage error with exit code
  `2`. No acknowledgement admits one: the contract makes these limits a floor,
  and [#1044](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1044)
  records the out-of-memory cold start the former 1 GiB limit produced.
- The PIDs limit stays at 256 and is not set by the operator. It bounds runaway
  process and thread creation rather than capacity, and the .NET runtime adds
  only about one thread for each CPU it is given.

Install and `install --plan` (`--dry-run`) check the limits against the host Docker runs on
before anything is created (see [Host Prerequisites](#host-prerequisites)). A
CPU limit above the CPUs Docker reports is refused, because Docker would refuse
to create the container. A memory limit above the host's memory is the advisory
`docker-host-memory-below-limit`, and the installation proceeds: a 4 GB
Raspberry Pi reports slightly less than 4 GiB, and refusing it would turn away a
host that runs CameraAgent.

The limits are recorded as `resources` in the instance's
`instance-manifest.json`:

```json
"resources": {
  "cpus": 2,
  "memoryBytes": 4294967296,
  "pidsLimit": 256,
  "cpusSetByOperator": false,
  "memorySetByOperator": false
}
```

A `...SetByOperator` flag is `true` when the operator gave that limit, even if
the value equals the default. A limit the operator did not give follows the
installer default:

- **Upgrade** keeps every limit the operator set and moves every other limit to
  the upgrading installer's default.
- **Pending upgrade recovery** uses the predecessor's recorded Compose model and
  keeps its container limits. The recovery start applies the limits Docker can enforce.
  See [Upgrade, rollback and the host's limits](#upgrade-rollback-and-the-hosts-limits) for enforcement details.
- **Reinstall** keeps the recorded limits.
- **A re-run** of a completed Silo install must match the original install's
  explicit limits. A different valid value, explicitly setting a previously
  omitted limit (even to the default), or omitting a previously explicit limit
  is refused with exit `3`. Equivalent values such as `6g` and `6144m` match.
- A failed upgrade candidate restores the exact prior Compose file and manifest,
  limits included.

Upgrade replaces any temporary `docker update` overrides with the limits resolved from the manifest.

An upgrade refuses, before it touches anything, a Compose file whose CameraAgent
limit lines differ from the limits its manifest records. Lifecycle commands do not
run the host check, so on a host with fewer than 2 CPUs the upgrade that moves an
instance to the defaults fails when Docker refuses the candidate, and the
automatic restore returns it to its prior image and limits.

Confirm what Docker applied with:

```bash
docker inspect --format '{{.HostConfig.NanoCpus}} {{.HostConfig.Memory}} {{.HostConfig.PidsLimit}}' \
  hvo-skymonitor-<instance-uuid-without-dashes>
```

The defaults report `2000000000 4294967296 256`.

## Release Install

> `linux/arm64` installation is qualified natively: the `open(2)` flag defect
> ([#603](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/603)) is fixed,
> and the advisory arm64 workflow runs this CLI's Unit suite. The pre-release
> gate runs three install and upgrade scenarios on both `linux-x64` and
> `linux-arm64`, installing from the platform's offline archive and upgrading by
> digest from GHCR before publication ([scenarios and local reproduction](prereleases.md#building-a-release-locally)).

`--release <folder>` installs or upgrades from a release's files downloaded into one folder (install contract
section 4). The folder needs `release.json`, `SHA256SUMS` and, unless the image is pulled, the offline archive for the
platform being installed. `--image-ref` and `--image-archive` instead name an image the operator has already
established. `--release` cannot be combined with them, so an installation never both follows a release and accepts an
operator-supplied image.

```bash
hvo-sky-install cameraagent install \
  --release /path/to/releases/1.2.0-dev.3 \
  --catalog-bundle /path/to/releases/1.2.0-dev.3/catalog/hyg-v4.4-p4-s3-r1.bundle \
  --friendly-name "North All-Sky Camera" \
  --owner-email admin@example.com \
  --latitude 35.2 --longitude -114.1 --elevation 800 --time-zone America/Phoenix
```

`--image-source` chooses how the image reaches Docker:

| `--image-source` | The image |
| --- | --- |
| `archive` (the default) | Loaded from the platform's offline archive in the folder. Nothing is pulled, so an air-gapped host needs only the folder |
| `registry` | Pulled as `<repository>@<digest>`, the digest `release.json` names, never by tag, once its metadata has been read from the registry and checked (below). The host needs `docker buildx` 0.8 or later, and must be signed in to `ghcr.io` while the package is private |

Before it contacts Docker, the installer checks the folder. It refuses, naming the reason and changing nothing, when:

- `SHA256SUMS` is not a list of `<sha256>  <name>` lines in printable ASCII ending in a newline, or lists a file twice;
- `SHA256SUMS` does not list `release.json`, or `release.json` does not match its SHA-256 there;
- `release.json` does not follow schema 1: its version (which carries no build metadata), tag, prerelease flag,
  commit, time, repository, image, offline archives, assets and upgrade notes are each checked;
- `release.json` and `SHA256SUMS` list different files, or give a file different SHA-256s;
- the release does not publish the platform: this host's for an install, the one recorded for the instance's Docker
  daemon for an upgrade;
- with `archive`, the release has no offline archive for the platform, the archive is not in the folder, or its size
  or SHA-256 is not the one the release gives;
- with `archive`, the archive does not hold the release's image, which is read from the archive itself before anything
  is loaded. Its OCI layout must name the release's digest, and only `<repository>:<version>` when it names the image.
  The release's index must list the platform once, as the manifest `release.json` names, and that manifest must name the
  configuration `release.json` names. The configuration must be for the platform and labelled CameraAgent at the
  release's version, commit and created time (`org.opencontainers.image.created`, exactly `release.json`'s `created`).
  Docker's own `manifest.json`, which its classic store loads instead, must describe the
  same image and tag only `<repository>:<version>`, so a load cannot retag another image. Every layer the manifest
  names must be in the archive, the size the manifest gives it and the blob its digest names, so Docker cannot reject
  the load for a missing or damaged layer. The image must also declare the contracts the instance needs, as below.
  Every blob is checked against its digest and the size its descriptor gives;
- with `archive`, an entry of the archive could be read differently by a loader. Docker and containerd clean each entry
  name, and a later entry replaces an earlier one, so every name must be the one canonical spelling of its path: no
  `.` or `..` segment, no empty segment (`//`), no leading `/`, no backslash, and a trailing `/` only on a directory.
  It must also be part of the OCI image layout (`oci-layout` at version 1.0.0, `index.json`, `manifest.json`, the
  `blobs/sha256` directories and the blobs the image uses), appear once, and be a regular file, or a directory where
  the layout has one. A link, a duplicate, an alias such as `metadata/../index.json`, or a blob the image does not use
  is refused;
- with `archive`, a JSON field a loader could read differently. Docker and containerd decode the layout, the index,
  the manifest, `manifest.json` and the configuration with Go, which matches a field's name regardless of case,
  Unicode folds included (`ſ` reads as `s`, the Kelvin sign as `k`), and lets a later spelling replace an earlier one.
  So `oci-layout`, `index.json` and its image entry, the image index and its entries, the platform manifest and its
  descriptors, and each `manifest.json` item may hold only the fields the release tool writes, spelled exactly:
  `manifest.json` holds `Config`, `RepoTags` and `Layers`, and nothing else. In every object of the archive's JSON,
  and of `release.json`, a property name must be ASCII and must not differ from another of the same object only in
  case. A second `repotags` or `RepoTagſ` beside `RepoTags` is refused before anything is loaded;
- `release.json`, or any JSON in the archive, names the same property twice in one object, compared after escapes are
  decoded, so two readers could see different values.

Each file is opened as a regular file with a single link, so a symbolic link, hard link, FIFO or folder under a
release file's name is refused rather than followed. Copy the files into the folder; do not link them.

With `registry`, the image is read from the registry before anything is pulled. The installer runs `docker buildx
imagetools inspect` (buildx 0.8 or later, which added the `--format` template and its `.Image` field). buildx uses
this user's Docker credentials and credential helpers, so the installer never handles them. It reads, by the digest `release.json` names:

- the release's image index (or, for a one-platform release, its manifest) exactly as the registry serves it, which must
  be the content that digest names;
- the index's one entry for the platform, and that manifest exactly as served, which must be the content its digest
  names and, when `release.json` lists an offline archive for the platform, the manifest it names;
- the configuration that manifest names, which buildx fetches by its digest: it must be the configuration
  `release.json` names, when it names one, be for the platform, be labelled CameraAgent at the release's version,
  commit and created time, and declare the contracts the instance needs.

Anything else is refused with nothing pulled, naming what disagrees. When the registry cannot be read this way (no
`docker buildx`, a buildx older than 0.8, no network, or no credentials for a private package), the installer refuses
the registry source before pulling anything and names the default archive source as the alternative.

A new installation then imports the release's image, by loading its archive or pulling it, before it claims anything:
no product root, state, application identity, catalog, staged archive or journal entry exists yet. A load or pull that
Docker rejects, or that is cancelled, therefore leaves nothing for `--resume` or purge to recover, and running the same
install again completes it. A resumed or repeated installation, which already has state, imports in its image step
from the same verified inputs. An upgrade pulls a registry image before its journal entry, once every check that
only reads has passed, the state preflight included, so no refusal follows the pull; a refusal under the instance lock
that still changes nothing removes the pulled image again. It loads an archive after its journal entry, and a load
Docker still rejects there is settled as a terminal refusal that blocks no later operation.

A refusal says that nothing changed, so after removing an image it imported the installer lists every image Docker
holds (`docker image ls --all --digests --no-trunc`). A name is proven gone only when that listing succeeds, reads
completely and does not show it. If the listing still shows any name the import added, or fails, or holds a line the
installer cannot read, the command fails with exit `1` instead of refusing, names the images, and gives the
`docker image rm` command that removes them. Names Docker held before the import are never removed.

Before it claims anything, the installer also requires the release's image, from the archive or the pull, to declare
the configuration and catalog contracts this instance needs (an upgrade also requires the current state contract).
After Docker resolves the image, the installer again requires it to be one the release names: the image index, the
platform's manifest or its configuration digest, as `release.json` or the registry gave them. It must also be labelled
CameraAgent at the release's version, commit and created time. Otherwise the installer refuses, naming the release, and removes what
that step loaded or pulled, unless Docker held it before. It removes it too when the load or pull fails or the
operation is cancelled while it runs.

The installer checks that a release's files agree with each other; it does not check who built them. Verify that with
`sha256sum --check SHA256SUMS` and `gh attestation verify` before installing, as
shown in [Installing a pre-release](prereleases.md#installing-a-pre-release).

An archive install retains the verified archive under
`<instance-root>/state/deployment/image-archive.tar`, so a resumed or repeated
operation does not read the folder again. It is the size of the image and is
included in instance backups; size the instance filesystem accordingly.

The installed release is retained beside the other deployment evidence:

```text
<instance-root>/state/deployment/image-distribution.json
```

It is schema version 3. It records the release's version, tag and commit; the SHA-256s of the `release.json` and
`SHA256SUMS` it was verified with; the image's digest reference and platform; the source, `archive` or `registry`; the
archive's name and SHA-256 for an archive install; the image ID Docker gave the image; and when it was recorded.

The record follows the image the instance actually runs. It is written only once
the image has been prepared and accepted, and a refused install or upgrade leaves
none behind. An upgrade to an image no release names withdraws it. The record of
the image the instance ran before is kept beside it, in
`image-distribution.records.json`, which holds both records and is written
atomically. Recovery and settlement keep the record for the image that runs.
An upgrade reads the version to show the right upgrade notes and to refuse
an older target (see [Upgrade notes and older targets](#upgrade-notes-and-older-targets)).

An upgrade accepts the same options. It selects the platform from the architecture recorded for the instance's Docker
daemon at installation, not from the machine running the CLI, so a remote or cross-architecture daemon is served the
image it can run:

```bash
hvo-sky-install cameraagent upgrade \
  --instance-id <uuid> \
  --release /path/to/releases/1.2.0-dev.4 \
  --image-source registry
```

`scripts/test:release-install --release <folder>` runs the fresh, location-changed, and first-boot-paused scenarios
against the host's local Docker daemon. Each installs a separate disposable instance from the offline archive,
moves it to a stand-in image, and upgrades it by release digest. The test checks the upgrade notes and recorded
release, verifies a repeat upgrade is refused, and cleans up each instance. Both release workflows run all three
scenarios on `linux-x64` and `linux-arm64` before publication. The [local reproduction guide](prereleases.md#building-a-release-locally)
shows how to build a release folder and select a single scenario.

The test creates its private root on writable, executable local ext4. Set `HVO_RELEASE_INSTALL_TMPDIR` to a
short parent directory on that filesystem. Without the override, the test probes `$TMPDIR` (default `/tmp`),
`/var/tmp`, then `/tmp`, skipping duplicates. The physical parent must leave room for the instance's
`owner.sock` within Linux's 107-byte pathname limit. If no parent qualifies, the test stops before using Docker.

The generated CameraAgent rig and pipeline are immutable instance configuration.
The installer-virtualsky-v3 profile changes only the generated **new-install**
20-second ASI174 combined-preview display stretch (white percentile 0.9997,
asinh strength 8 instead of 0.9999 and 4); raw and combined Mono16 samples are
unchanged. Upgrading the image on an existing v2 instance does **not** replace
its rig or pipeline and therefore does not apply the new stretch to its captures.
The scene-layer producer version changes independently: new processing with the
new image draws star names at 14 source pixels on a 1936x1216 frame while
retaining the same cardinal/corner text geometry, even on an existing instance;
retained layers and previews are immutable and do not change retroactively.
To adopt both installer defaults, provision a new isolated instance through a
clean install and migrate operational state only under the supported lifecycle;
do not edit an installed profile in place or treat an image upgrade as a clean
install. These are display choices, not a physical visibility model.

The installer-virtualsky-v4 profile changes only the generated **new-install**
optics to `horizontalFlip: true`. For an upward-looking all-sky camera that is
the physical orientation: with North up, East appears on the **left** of the
frame, as seen when looking up at the sky. The unflipped setting (`false`) is
the mirrored, map-style view with East on the right. Nothing else in the
generated rig, pipeline, or schedule changes. Upgrading the image on an existing
v3 (or earlier) instance does **not** replace its rig, so an installed instance
keeps the flip it was generated with. To change it on an installed instance,
use **Operations > Camera & rig > Edit active rig** in the CameraAgent UI: that
records new optics and rig revisions, stages them, and applies them when
CameraAgent next restarts. It does not rewrite the installed rig in place, and
previously captured frames and layers are not changed. In the installed
container, whose `restart: unless-stopped` policy starts CameraAgent again, the
pending-rig banner offers **Restart now** to operators with Operations change
rights. On a host with no supervisor, restart CameraAgent manually;
`CameraAgent:Restart:Supervised` (`true` or `false`) overrides the container
detection.

`cameraagent preflight` evaluates a planned upgrade's image against persisted state first without loading,
pulling, or starting anything; it takes the image as `--image-ref`, see
[State Contract Preflight](#state-contract-preflight).

### Edge work persisted across an upgrade

Node `PlanSha256` includes two explicit code version inputs as well as the step
configuration: `ICaptureProcessingStep.ImplementationVersion` (initially `"1"`)
and the resolved shared step version. The latter uses `SharedStepVersion` when
provided, otherwise the built-in recipe's `ImplementationVersion`, otherwise
`cameraagent-window-v2:<alias>` or `cameraagent-step-v2:<alias>`. Step authors must
bump the step's `ImplementationVersion` for incompatible execution behaviour
changes, including dependency handling and side effects; shared recipe/algorithm
changes must bump their shared version. Neither version comes from operator
options or the assembly/package version. Unchanged configuration and versions
produce the same hash.

Introducing these version inputs changes every earlier node hash once, even
when the pipeline configuration is identical. Saved revisions containing
processing nodes compiled before this upgrade become superseded; a graph with
no enabled steps has no implementation plan to invalidate. There is no
processing SQLite schema change (schema version 8). This one-time transition intentionally uses the
standard-work abandon path described below. Raw evidence is retained.

Captures accepted by the previous version keep their raw evidence and their
frozen processing plan. When the new version builds a different node plan for
the same pipeline, standard processing of that earlier work cannot run:

- Each such capture's standard work is **abandoned** with reason
  `plan-superseded`, and its execution is expired with
  `processing.plan-superseded`. The raw stays held until its upload completes,
  and a scene-required upload completes with the raw alone. Ingress keeps
  accepting captures. Abandoned work is not a terminal failure and does not
  quarantine the lane.
- Live work that exceeds its maximum queue age is abandoned with
  `processing-expired` instead of quarantined. On startup, standard work that an
  earlier version quarantined for `processing-expired` is converted to
  abandoned, so it stops blocking ingress.
- Genuinely corrupt or missing raw evidence still quarantines and refuses new
  captures until an authorized operator releases each affected capture.
- An archived replay accepted by the previous version, whose frozen plan this
  version no longer builds, is **abandoned** on its first claim. Its execution
  and work become `Expired` with `processing.plan-superseded`. Its unfinished
  nodes record `TerminalFailure` with the same reason; nodes it had already
  completed keep their status. It spends no further attempt, releases its
  pinned inputs, and leaves its raw evidence untouched. It is counted in
  `ReplayAbandonedCount` on the `capture-processing` health check (gauge
  `camera_agent.processing.replay.abandoned`) and in `abandonedCount` of the
  `archivedReplay` section of the operations summary
  (`/api/v1/operations/summary`), not in `ReplayTerminalCount` or
  `terminalCount`, so it does not degrade health. The replay page explains
  this. To run that capture again, submit a new replay against a revision this
  version compiles.
  A replay submitted against the old revision is refused, by the same plan
  comparison that abandons the accepted one.
- Abandonment needs intact evidence. Before abandoning, the replay checks its
  own raw capture and every historical raw input frozen for a window step. If
  any is missing or damaged, the replay is not abandoned. It retries as
  `processing.replay-exception`, because no step may run under the old plan to
  find the damage, then fails once its attempts are spent and counts in
  `ReplayTerminalCount`. That is the same outcome as damage under a current
  plan, where the window step finds it and records `processing.step-exception`.
- A replay whose frozen configuration this version cannot build at all, for
  example because a step was removed, is not abandoned. It retries as
  `processing.replay-exception` and fails terminally once its attempts are
  spent. That failure counts in `ReplayTerminalCount` and leaves health
  **Degraded** with `replay-terminal`.

A replay whose host stopped without releasing its lease, for example after a
crash or a kill, is recovered once the lease expires. The execution returns to
`Pending` with `processing.replay-lease-expired`, and every node attempt the
dead lease left `Running` is recorded as `Interrupted` with that reason. The
lost attempt still counts toward `ReplayMaximumAttempts`, so a replay that
keeps killing its host cannot loop forever. Within its remaining attempts and
deadline it retries on its own. When they are spent it fails terminally, as
any replay does.

When the journal is valid but raw evidence is missing or corrupt, the host keeps
the authenticated operator surface available while capture admission and lane
processing wait for evidence recovery. Configuration, schedule, named-rig and
calibration metadata still initialize against the validated journal. Pending
calibration-acquisition recovery waits for evidence release and preserves its
job if the host stops meanwhile. A persisted capture pause remains paused after
release; resume it explicitly when appropriate. Unsupported schemas and other
integrity failures still fail startup.

If Silo has durably committed the raw publication in its journal (P3), the
publication worker can finish making the exact raw payload and sidecar visible
(P4) even after local staging is lost or damaged. Settlement restores the raw
record to `committed`, releases evidence-related lane quarantines, and records
the `raw-evidence-silo-restored` audit stage in the same transaction. Standard
work is abandoned with `raw-evidence-revalidated` and remains available for
explicit archived replay. Other evidence-failed lanes return to their queue
with their original age and expiry rules. Existing operator write-offs and
unrelated quarantines retain their dispositions.

For failures that still depend on local evidence, open **Quarantine → Raw
evidence quarantine and releases** (`/operations/quarantine?kind=RawEvidence`).
Review the capture identity and failure, then choose an audited action.

- **Revalidate:** recover the exact original payload and sidecar at their
  committed paths from trusted recovery evidence. Preserve the quarantined
  copies. The action verifies the complete manifest, capture identity, payload
  length and SHA-256, synchronizes the recovered files, and durably records
  actor, `evidence-restored`, and UTC time before releasing the failure. Merely
  putting files back or restarting no longer releases an existing failure.
  Evidence-failed standard work remains terminal and its lane is abandoned with
  `raw-evidence-revalidated`; use explicitly requested archived replay for that
  recovered capture. Other evidence-failed lanes return to their queue with their
  original age and expiry rules. Unrelated quarantines remain unchanged.
- **Write off:** explicitly acknowledge irrecoverable evidence or approved loss.
  This records a terminal disposition with actor, controlled reason and UTC
  time, abandons that capture's pending lanes, and preserves its original
  identity. Written-off captures cannot be reaccepted or automatically
  recovered on restart. Local-only storage preserves remaining raw files under
  a retention hold. In Silo installations the publisher can reclaim temporary
  admission staging when the publication is abandoned or becomes visible. A
  capture with a leased lane must settle that lease before either action can apply.

A standard-lane quarantine whose raw capture is still `committed` is not in that list.
It is the lane row, not missing or corrupt raw bytes. Open **Quarantine → Processing
lane quarantine** (`/operations/quarantine?kind=ProcessingLane`) or:

```bash
curl -sS -b "$COOKIE" \
  "https://<camera>/api/v1/operations/processing-lane-quarantine?pageSize=25"
```

The page returns one action token per quarantined standard-lane row whose failure
is not `evidence-invalid` or `evidence-expired`. Acknowledge it with
`POST /api/v1/operations/processing-lane-quarantine/acknowledge`, the owner
session, antiforgery, an `Idempotency-Key`, and JSON
`{"actionToken":"<token>","reasonCode":"processing-failure-acknowledged"}`.
The same key returns the original receipt. A changed row, a leased lane, an
evidence-invalid quarantine, or any other reason is refused.

Acknowledgement sets that lane row to `abandoned` and appends a
`processing-lane-ack.*` stage event naming the actor, reason and time. It keeps
the original failure reason, the raw bytes, the raw checksum, and the failed
execution history. It does not mark the capture successful and does not retry
it. After the lane refresh, a required-lane quarantine no longer blocks
admission or `/health`. Use archived replay when the corrected graph should run
against that same raw capture. Evidence-invalid quarantines stay on the raw
evidence release above and still block admission.

Raw evidence revalidation and write-off keep that capture's raw evidence protected
from ordinary retention, including after lane holds are recomputed. Revalidation
also does not reclaim disk space.

The owner-authenticated operations API exposes the same bounded history through
`GET /api/v1/operations/raw-evidence?pageSize=25`. Use its action-specific token
in `POST /api/v1/operations/raw-evidence/revalidate` or
`POST /api/v1/operations/raw-evidence/write-off`, with JSON
`{ "actionToken": "<token>", "reasonCode": "<controlled reason>" }`, an
`Idempotency-Key` header, and the ordinary antiforgery token. Write-off reasons
are `irrecoverable-evidence` and `operator-approved-loss`. A duplicate request
returns the original audit receipt; reusing its key for another command
conflicts. Paths are not returned by this API. Releases persist in the raw
journal's reserved `raw-evidence-release.*` capture events, and write-off also
records `raw-evidence-written-off` as its terminal disposition.

The next admission attempt reinitializes ingress; other unresolved evidence
failures continue to refuse captures. No release deletes or rewrites raw data.

The image declares raw journal baseline 1, which includes audited recovery and
capture-specific environmental evidence. Earlier raw journals require a fresh
installation. See the [database inventory](../hvo-install-contract.md#cameraagent-state-contract-baseline).

A Named active revision compiled by the earlier version cannot run any live work.
In that case:

- `capture-processing` health is **Degraded**, with reason
  `active-revision-superseded` and the revision in `SupersededActiveRevisionId`.
- CameraAgent logs one Error (event 2097) naming the node and both plan hashes.
- Captures are still accepted and uploaded, but their standard processing is
  abandoned.

To recover, use the **Named graphs** page (`/operations/pipeline/graphs`)
to do one of the following:

- Create, validate and activate a revision of the same pipeline, which this
  version compiles.
- Roll back to configured-basic, which is recompiled from configuration at every
  startup.

Health clears within one refresh, and an Information entry (event 2098) records
it. No restart is needed. Configured-basic is never reported as superseded.

New activation, rollback selection and archived replay commands reject a saved
revision whose node plans no longer match the installed compiler, including a
changed node set or a pipeline the compiler can no longer build. The API returns
HTTP 409 and the operator UI directs you to create or select a compatible
revision. Refreshing the page alone does not repair an obsolete revision.
Rejection leaves the registry, revision, replay queue and raw evidence unchanged.
An exact retry of an already acknowledged command still returns its recorded
result; it does not schedule new work or reapply the selection. Replay checks use
the retained capture configuration, rather than the current camera settings.

For a saved revision that was Validated before this upgrade, selecting it for
activation, rollback or a new archived replay now returns the compatibility
rejection above. On the Named graphs page, create a new revision from the same
pipeline definition, validate it with the installed version, then activate it
(or choose another revision compiled by this version). Re-validating an already
Validated revision does not replace its immutable saved plans. Configured-basic
is an immediate alternative while preparing the replacement revision.

Already-accepted archived replay retains its frozen hashes, so after this
upgrade it takes the archived replay abandonment path above. On its first
claim it becomes `Expired` with `processing.plan-superseded`. It spends no
further attempt and does not retry, and it counts in `ReplayAbandonedCount`
rather than `ReplayTerminalCount`. A replay whose evidence is damaged fails
instead, as described above.

Activating a compatible revision cannot repair that job's immutable frozen plan.
To run the capture again, submit a fresh replay against a compatible revision.
You do not need to cancel the old job first, because it abandons itself on its
first claim. Until then it holds one slot of `ReplayMaximumPendingCount`.
**Request cancellation** on its execution page frees that slot sooner. Raw
evidence is never deleted to bypass the mismatch.

The version inputs do not change recipe output keys or manifest bytes by
themselves. They prevent an earlier frozen plan from running even when its
recipe identity is unchanged. Later implementation version bumps use the same
supersession and recovery paths.

Pending upgrade recovery uses the recorded predecessor image identity.

### Local archive publication and root availability

Local archive readiness follows acknowledged publication. CameraAgent
confirms the exact committed artifact and its materialization before exposing
a current copy. A centered archive receipt binds the copy to its original
storage root. Moving the directory to a different configured path leaves
that copy hidden. Restoring the original mount and path allows CameraAgent to
verify the same receipt again. A released, unmarked file-only archive remains
readable when its applicable journal is genuinely absent.

When a separate archive root's index or journal cannot be read, the gallery
skips that root's affected entries and logs warning event 2026
(`Skipped invalid or incomplete stored-frame entry`) with the index path.
The products list can still return other available entries. Lookup and content
requests return 404 for copies whose publication cannot be verified. A missing
index directory appears empty, as it does before the first export. If a root
unexpectedly disappears from the archive, check the configured storage path,
mount availability, permissions and warning log. Recover the original journal
or mount to restore access to current copies.

The optional Silo archive tracks publication ordering
in [#1969](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1969).
Archive confirmation refers to a locally committed publication whose exact
dependencies have been verified at the archive.

### Archived replay across a lifecycle transition

Lifecycle state (`/api/internal/deployment/lifecycle/state`) reports archived
replay in its own `archivedReplay` section, separate from live
`captureProcessing`. The section contains pending, leased, retry, terminal and
abandoned counts, pending bytes and the oldest pending time. The operations
summary carries the same section. Each recorded continuity boundary keeps the
replay counts as `ReplayPending` and `ReplayLeased`. A
lifecycle CLI reading an image that predates the section records zero.

The pause-and-drain boundary deliberately does not wait for archived replay:

- A capture pause stops new exposures, but accepted work keeps processing, and
  that includes operator-requested replay. The replay queue can hold
  `ReplayMaximumPendingCount` executions (1000 by default), each with a deadline
  of `ReplayDeadlineSeconds` (one hour by default). Waiting for that queue could
  hold any upgrade, rollback or catalog transition well past the two-minute
  drain deadline.
- When the host stops, in-flight replay is returned to its queue as deferred
  work. Its node attempt is recorded as `Interrupted` with reason
  `processing.replay-host-stopping`, and no replay attempt is consumed. A
  replay limited to one attempt therefore still has that attempt after the
  restart. Replay that loses its lease while the host keeps running is still a
  retryable failure.
- Catalog selection and rollback refuse uncommitted live processing, but not
  pending archived replay. Archived replay has no dependency on the mounted
  catalog. An annotation node in replay draws from the projected scene that
  live processing committed and that submission pinned, or from scene
  provenance recorded with the frame. It never builds a scene from whichever
  catalog is mounted when it runs. A retained node that draws constellation
  lines with neither a projected-scene dependency nor frame scene provenance
  therefore fails closed in replay, with reason
  `processing.missing-projected-scene`. A catalog switch cannot change what
  an accepted replay produces, so replay pending at the boundary does not
  refuse the transition.

If a transition times out while it waits for the drain, the error message
reports any replay pending or leased and states that the drain does not wait
for it.

That guarantee belongs to the running image, so the image declares it.
Lifecycle state carries `archivedReplayCatalogIndependent: true` on every image
that fails replay closed this way. Before catalog selection or rollback changes
anything, the CLI reads lifecycle state and refuses the transition unless the
running image declares it. The check assumes the running container uses the
image the deployment retains, because every remount the transition performs,
including failure recovery, recreates the retained image. An image that
predates the guard omits the declaration and could still annotate accepted
replay from the newly mounted catalog. The refusal happens before pause,
before the catalog setting changes and before any container is recreated for
the new catalog. Upgrade the CameraAgent image, then retry.
The check reads the declaration, not the replay counts, because those counts
are a periodic snapshot and an empty count does not prove that no replay was
accepted under the current catalog.

When `--resume` continues an interrupted catalog selection, the CLI first
restores the original catalog and then applies the same check before it
selects again. A refusal at that point leaves the original catalog mounted.

Three paths stay outside the check:

- **An image change after a catalog change.** Image upgrade keeps the current
  catalog. Before changing to an image that predates the declaration, let pending
  archived replay finish or cancel it. That image could run replay accepted under
  the earlier catalog against the current one.
- **A selection interrupted by an older CLI on an older image.** Resuming it
  with this CLI restores the original catalog, restarting the older image on
  it, and only then refuses. Replay that image accepted under the interrupted
  selection can run against the restored catalog in between. An older CLI
  resuming its own operation performs no check.
- **A running image that differs from the retained one.** The CLI reads the
  declaration from the running container but does not compare that
  container's image with the image the deployment retains. If a guarded image
  is running while the deployment still retains an image that predates the
  declaration, the check passes and the transition then recreates the older
  image on the new catalog. Before a catalog transition, make sure the running
  CameraAgent image is the one the deployment retains.

## Archived Replay

Silo is required for fresh installations. CameraAgent runs archived replay in
process using exact retained Silo versions. The installer defaults to
`--storage-layout silo --replay-profile in-process`. Use the existing archive
and retention controls to preserve the inputs you intend to replay.

## Persistent State

Production installation uses the production product root and the canonical
layout in [product-instance-layout.md](product-instance-layout.md). The
production product root is `/var/lib/hvo-sky`, unless the root-owned host
policy described below names another one. Every command defaults to it, so an
instance is found under a relocated root with no extra option. The
`--product-root` override is rejected for any other root unless the invocation
was admitted for a test root. Admission is decided exactly once, when the command
line is parsed: the process environment is read there and nowhere else, and only
`HVO_INSTALLER_ALLOW_TEST_ROOT=1` admits. The decision then travels on the
request itself, so a later change to the environment cannot revoke an admission
already granted or grant one already refused, and an installer configuration
file cannot reach the decision at all because the flag is never deserialized.
Tests that need a temporary root set that admission on the request they build
rather than mutating the environment of the process they share. The host policy
location is carried the same way: a test states its own policy location on the
request it parses, and production always reads `/etc/hvo-sky/host.json`.

### Production product root on another filesystem

A host that keeps application data on another filesystem, for example NVMe
mounted under `/srv`, names the production product root in the root-owned host
policy instead of bind-mounting it over `/var/lib/hvo-sky`:

```json
{"productRoot": "/srv/data/hvo-skymonitor", "mountPoint": "/srv"}
```

Write it with the convenience command, as the deployment user, **before the
first instance is installed**:

```bash
sudo install -d -o root -g root -m 0755 /srv/data   # the parent must already exist
hvo-sky-install host set-product-root /srv/data/hvo-skymonitor
```

The command escalates through one narrow `sudo`-executed internal command,
`internal-set-product-root --product-root <path>`, which accepts nothing else and
always writes `/etc/hvo-sky/host.json`. It re-reads and re-validates the
existing policy itself and refuses to move a production root whose
`cameraagents` directory holds any entry, creates only the final product-root
directory (`root:root 0755`) beneath an existing validated parent, and publishes
the file atomically (`root:root 0644`). It records `mountPoint`, the mount point
of the filesystem the root resolves through at that moment (from
`/proc/self/mountinfo`; `/srv` on a host whose NVMe is mounted there). The command
then reads the policy back as the deployment user and requires it to name
exactly the requested root and mount. Restating the current root reports
`unchanged`, or `updated` when it adds a missing `mountPoint` to a hand-written
policy. It cannot replace a recorded `mountPoint` that no longer validates: the
existing policy is validated first and the command refuses, so repair it with
the procedure under [Repairing the host policy](#repairing-the-host-policy).
Relocating a root that already holds instances is not supported: their manifests
and Compose files name the old root.

The empty-root check and the publication run under a root-only lock,
`/run/hvo-sky-host-policy.lock` (`root:root 0600`, so no other user can
open or hold it). The privileged preparation holds the same lock while it re-reads
the policy and creates an instance root, so an instance can never appear under
the old root between the check and the moment the policy stops naming it: the
preparation either completes first, and the move is then refused because the root
holds an instance, or runs after the move and is refused because the policy no
longer names the root it was asked to prepare.

Without the file, behaviour is unchanged. When the file exists, every command
reads it once while parsing its command line and fails closed unless all of these
hold:

- the file and every directory from `/` to it are `root:root` and not writable by
  group or other users; the file is a regular file with one link, at most 4 KiB,
  holding a JSON object with exactly one `productRoot` string and at most one
  `mountPoint` string; a duplicate or unknown member is refused;
- `productRoot` is an absolute normalized path other than `/`, with no `.`/`..`,
  repeated or trailing `/`, and every segment uses only ASCII letters, digits,
  `.`, `_` and `-` without a leading `-`. The generated Compose environment file
  and bind mounts carry such a path literally; `$`, `#` after whitespace, `:`,
  quotes, and whitespace would be interpolated, cut off, or split by Compose;
- the product root already exists, and it and every component from `/` are
  `root:root` directories that are not symbolic links and not writable by group or
  other users;
- nothing is mounted beneath the product root, so the whole root lives on one
  mount. A mount exactly at the root is accepted;
- when the policy records `mountPoint`, which must be the root or one of its
  ancestors, the recorded path is currently a mount point in
  `/proc/self/mountinfo`, and the product root resolves through the mount
  currently visible there (its `statx` mount ID equals that mount's ID).

That is a check of the mount path, not of the filesystem behind it. The policy
records a pathname, not a device or filesystem UUID. When nothing at all is
mounted at `mountPoint`, every command stops and names the mount point, even if a
directory of the same name remains on the parent filesystem (which is what is
left behind when the filesystem was mounted exactly at the root). It does not
tell one filesystem from another at the same path:

- with stacked mounts, unmounting the top mount at `/srv` exposes the mount
  beneath it, which is still a mount at `/srv` and is accepted when the root
  resolves through it;
- a different filesystem mounted at `/srv` in place of the intended one (another
  partition, a replacement disk, or a tmpfs) is accepted the same way.

Verify the intended backing filesystem yourself after boot or any storage change,
for example `findmnt -no SOURCE,UUID /srv` (or `findmnt -T
/srv/data/hvo-skymonitor`), and compare it with the device or UUID in
`/etc/fstab`. Without `mountPoint`, which only a hand-written policy can lack, the
check is weaker still: an unmounted filesystem stops commands only when the root
directory itself disappears with it. Run `host set-product-root` with the same
root to record the mount point. The narrow `sudo` helpers for preparation and purge
also read and validate the policy themselves and act only on the root it resolves,
never on a root their arguments merely name. The clock-synchronization gate
protects every installation into the production root, wherever the policy puts
it; only an admitted test root is exempt. Compose files stay inside each instance
under `config/compose`, so an instance's configuration and state remain one
backup unit.

#### Repairing the host policy

Use `hvo-sky-install host set-product-root <the same productRoot> --repair` to
re-record a stale `mountPoint`. The narrow privileged helper takes
`/run/hvo-sky-host-policy.lock` before it reads the trusted policy, requires
the requested root to equal its existing `productRoot`, authenticates that
existing root, and atomically records the mount that currently holds it.
It never moves the root, creates a missing root, or deletes the policy.
Normal commands, including the setter without `--repair`, still refuse stale
mount metadata.

A manual edit of `/etc/hvo-sky/host.json` does **not** take the host-policy
lock. A command can then resolve a different production root, for example
create an instance under `/var/lib/hvo-sky` while the policy is absent, and
block restoring the real root. Do not hand-edit or unlink the policy to bypass
validation. Process-name checks do not establish quiescence: apphost, `dotnet`
and privileged helper invocations can have different names. The repair uses
the same lock as policy changes, privileged preparation and namespace work,
regardless of invocation form.

1. **Open the window.** Hold automation and avoid starting installer/lifecycle
   commands until verification is complete. Existing policy critical sections
   finish before repair acquires the lock; if the lock is busy, retry after the
   other operation completes. Running CameraAgent containers can keep running
   during the policy metadata repair.
2. **Verify the intended storage first.** Prefer mounting the intended filesystem
   at the recorded `mountPoint` and changing nothing in the policy. Confirm its
   source and UUID with `findmnt -no SOURCE,UUID <mountPoint>`. If the intended
   filesystem now legitimately holds the same root through a different mount,
   inspect `findmnt --target <productRoot> --output TARGET,SOURCE,UUID` before
   repair. Mount-path validation does not authenticate a filesystem UUID; never
   bless an empty mount-point directory on the parent filesystem.
3. **Repair the mount metadata under the lock.** Run
   `hvo-sky-install host set-product-root <the same productRoot> --repair`
   (add `--json` for the structured result). Keep `productRoot` exactly as it
   was. The helper re-reads it under the lock, refuses a different root, and
   publishes `host.json` as `root:root 0644`. A missing, malformed or untrusted
   policy, or an absent/unsafe root, is refused without replacing the policy;
   repair does not guess the root or recover malformed JSON.
4. **Never delete the policy while any entry exists beneath `cameraagents/` in its root**, including tombstones and unrecognized entries.
   Without the file commands fall back to `/var/lib/hvo-sky` and cannot find
   the policy-root instances. The repair works in place with existing entries.
   Remove the policy only when the root is empty after all instances have been
   uninstalled and purged.
5. **Verify, then close the window.** Run
   `hvo-sky-install host set-product-root <the same productRoot>` without
   `--repair`, then `hvo-sky-install status` and confirm every expected instance
   ID is listed. Resume automation only after both succeed. If a policy or root
   cannot be authenticated, stop and diagnose storage/protected backups; do not
   hand-edit or delete it to force a repair.

The installer records owner-only files beneath the UUID instance root:

```text
instance-manifest.json
application-identity.json
config/camera-module.json
config/compose/{compose.yml,instance.env}
config/secrets/*
config/owner-bootstrap/temporary-password
state/deployment/{installation-state.json,installation-result.json,state-preflight.json}
state/identity/appsettings.local.json
operations/cameraagent-<uuid>.owner-recovery.json
operations/state-reset-<operation-uuid>.evidence.json
operations/cameraagent-<uuid>.state-reset-<operation-uuid>.appsettings.local.json   (only while a reset carries the file)
operations/owner-recovery/<operation-uuid>/temporary-password
```

The manifest binds installation, instance, application, runtime UID/GID, exact
catalog, image, Docker daemon, Compose template/model, configuration, rig,
schedule, deployment-location snapshot, and installation-verification token
hash identities. Password and verification-token content is never written to
the manifest, result, phase state, Compose environment, logs, or terminal output.
The one exception is the public, documented default owner password: when it
seeded the owner, the result records `ownerPasswordIsDefault: true` and the human
output names it.
A release install also retains the release record described in
[Release Install](#release-install).

The installer creates the product root through one narrow `sudo`-executed
internal preparation command when needed. That command prepares only the
production product root the host policy resolves, under the host-policy lock:
under the default root it may also create `/var/lib/hvo-sky` itself, and under a
policy root it validates the existing root; under either it creates the
`cameraagents` and `catalogs` namespaces as `root:root 0755`.
`catalog install` and `catalog gc` use
the same command's product form (`--product-root`, `--uid`, `--gid`, no instance)
when the runtime user is denied creating the runtime-owned `operations` directory
or an approved catalog root beneath the root-owned namespace; neither command ever
changes the shared root's ownership or mode, under the default root or a policy
root. The installer then performs catalog, configuration,
Docker, Compose, and HTTP work as the invoking Docker-capable runtime user. Do
not invoke the whole installer through `sudo`. Purge uses one other narrow
`sudo`-executed internal command, described with purge below, for the two
entries it must change in the root-owned `cameraagents` directory.

### Operator settings file

`state/identity/appsettings.local.json`, mounted in the container as `/app/App_Data/appsettings.local.json`, is
the one persisted place for settings an operator changes on the camera. CameraAgent loads it over the image's
`appsettings.json` and `appsettings.{Environment}.json`, so it survives image upgrades. The Observatory &
location page writes the site profile (observatory name, camera name, owner name and contact) to
`CameraAgent:Site` and the scene object limit to `CameraAgent:SkyMap:MaximumObjects`; any other setting can be
added by hand. The page names the file it writes.

The scene object limit (default 200, 1 to 5,000) is how many of the brightest catalog stars both the page's sky
map and every VirtualSky capture use. A capture keeps the brightest stars whose image crosses the frame during
the exposure, up to the limit, and always adds visible constellation figure stars and the planets, Sun and Moon
on top. Lower values make night images faster; raising it, even above the camera module's `maximumResults`,
deepens the star field at a higher cost per capture. A camera module that sets
`"stellarCandidateSelection": "Exhaustive"` ignores the limit and keeps its complete `maximumResults` query;
qualification profiles use that to retain full catalog depth.

- Environment variables, the command line, and the installer's key-per-file settings in `config/secrets` take
  precedence over the file. The page says when one of them sets a value it edits, because saving that value in
  the file would have no effect.
- The installer seeds the file with the friendly name as `CameraAgent:DisplayName` when the file does not
  exist, and never rewrites an existing one, so an install rerun keeps every name and setting changed since.
  The first time CameraAgent reads the site profile it moves that name to `CameraAgent:Site:CameraName`, in the
  same write that records the profile, unless an earlier release already recorded a profile for this camera, in
  which case that profile is kept and the seeded name is dropped.
- CameraAgent reads and writes a file of up to 1 MiB, the same bound the deployment tooling applies when it
  carries the file across a state reset.
- Each save from the page names the file content it read, so a save never overwrites a hand edit made after
  the page was loaded; the page asks for a refresh instead. The file is watched, so the site profile and object
  limit apply at once, the limit from the next sky map projection and the next capture of a camera module that
  follows it (an exhaustive module never does); most other settings take effect at the next CameraAgent start.
- A hand-edited file may contain comments and trailing commas, as the configuration loader allows. A save from
  the page keeps every setting but rewrites the file without its comments.
- A malformed file stops CameraAgent at startup. A malformed edit made while CameraAgent runs leaves the file's
  settings unset until it is corrected, and the page reports the file as unreadable and refuses to save over it.

Earlier installers also wrote the camera name to `config/secrets/CameraAgent__DisplayName`, a read-only setting
outside the operator's control. The installer deletes it when it rewrites the instance's configuration. A
completed Silo re-run is read-only, so any existing copy remains. The first time CameraAgent reads the site
profile, it can copy the legacy name into the settings file. Once the file has a site profile, its camera name
takes precedence. Delete `config/secrets/CameraAgent__DisplayName` by hand to remove the read-only copy.

## Bootstrap And Recovery

The first startup mounts the temporary password file only long enough for the
application to seed and authenticate the configured owner. The installer then
removes `LocalIdentity__AdminPasswordFile` authority, recreates the exact
Compose service, and requires the durable `owner-password-change-required`
state. The operator completes password replacement through CameraAgent.

Unless `--password-file` or `--generate-password` was given, the seeded owner
is user name `admin` with password `skymonitor`, and the installer prints:

```text
Sign in as admin / skymonitor; a password change is required at first sign-in.
```

Otherwise it prints the owner-only temporary password file instead. The
installer authenticates its own bootstrap check with the owner email, which
every supported CameraAgent image resolves; the browser accepts either the user
name or the email. The default password requires a CameraAgent image that
includes issue #1278; install an older image with `--generate-password` or
`--password-file`.

> **Takeover window.** Until the first sign-in replaces the default, anyone who
> can reach the CameraAgent port can sign in as `admin` / `skymonitor` and claim
> the camera by choosing the new password. Keep the default loopback
> `--bind-address 127.0.0.1` until the password is replaced. A non-loopback
> address still requires `--acknowledge-plaintext-http`; when you use one, sign
> in and replace the default immediately after the install completes, or install
> with `--password-file` or `--generate-password` instead.

The replacement, and every later password, needs at least 8 characters and has
no character-class rules; it cannot be `skymonitor` in any letter case, the
user name, or the current password. Five failed sign-ins lock the account for
five minutes, and the sign-in page says so. Owner recovery below also clears a
lockout. An installation upgraded from an installer that predates issue #1278
keeps its owner's email as the user name; sign in with that email.

If the owner loses the durable password after initial setup, recover access from
the CameraAgent host as the Docker-capable deployment runtime user, never as
root:

```bash
hvo-sky-install cameraagent recover-owner --instance-id <uuid> --generate-password
```

Alternatively, provide an absolute owner-only mode `0400` or `0600` file with
`--password-file`, holding 8 to 256 printable ASCII characters without spaces;
CameraAgent refuses the documented default as a recovery password. Password
input is never accepted on the command line. The
command validates the installed manifest/result, runtime UID/GID, product and
instance locks, and the retained lifecycle-control credential. It contacts the
installed CameraAgent directly through `<state-root>/identity/owner.sock`, which
the existing Identity state mount exposes inside the container as
`/app/App_Data/owner.sock`; redirects and system proxies are disabled. The CLI
requires the socket directory to be mode `0700` and the socket to be a
single-link mode `0600` Unix socket owned by the exact installation runtime
UID/GID. The recovery endpoints return `404` on every TCP listener, including
loopback, bridge, published, and reverse-proxy requests. The command never sends
the lifecycle credential or temporary password to a public listener and never
edits Identity SQLite directly.

Recovery socket activation requires Linux, explicit
`LocalIdentity:AllowMissingAdminPassword=true`, removed runtime password
authority, and a configured lifecycle-control credential. Generated Compose
already mounts the Identity state directory, so an existing installation gains
the socket when upgraded to a supporting CameraAgent image without a Compose
enable flag or host-port restriction. Lifecycle stop, uninstall, and rollback
remove only a socket whose type, ownership, mode, and link count still match the
installed runtime identity. After an ungraceful stop, CameraAgent startup locks
and authenticates the owner-only parent directory, refuses a concurrent startup,
active listener, or unexpected node, and rechecks an inactive runtime-owned
socket immediately before removing it and binding again. The owner-only parent
remains the access boundary if termination occurs in the brief interval before
the new socket is restricted to mode `0600`.

Before disclosing either recovery secret, the CLI sends a random nonce and
requires the Unix-socket listener to return an operation-bound HMAC-SHA256 proof
using the retained lifecycle credential. It then obtains a five-minute Data
Protection challenge bound to the operation, configured owner, and current
security stamp. The challenge, password, and resulting bootstrap state use
bounded `application/octet-stream` messages rather than JSON. Completion
requires exactly one configured site owner, removed bootstrap password
authority, and an unchanged challenge. It resets that owner only, restores the
mandatory temporary-password gate, rotates the security stamp to revoke
existing cookies and interactive authorization, and records the operation
idempotently in existing Identity tables. Capture and durable storage continue
throughout the Identity-only transaction. An older or disabled CameraAgent
fails closed as unsupported.

If acknowledgement is interrupted or the outcome is ambiguous, rerun the exact
command with `--resume`; the same operation ID and staged password are reused.
A definitive pre-completion rejection closes that attempt and requires a fresh
command without `--resume`. Human output prints only the operation ID, resulting
state, and owner-only password-file path; `--json` omits the path. Sign in with
that temporary password, replace it immediately, then securely remove the
recovery password file. Never retain its content in shell history, logs,
tickets, or evidence.

The lifecycle-control credential is site-owner-equivalent recovery authority.
Keep its retained file and mirror owner-only, preserve its manifest hash
binding, and rotate the whole installed instance through an approved lifecycle
when compromise is suspected. Device verification material and
`device-secrets.dat` are not owner-recovery proof.

Each mutation publishes a durable phase. A failed run retains redacted state and
diagnostics. Resume only an explicitly known instance:

```bash
hvo-sky-install cameraagent install --resume --instance-id <uuid> <same-inputs>
```

Immutable input drift fails closed before production configuration or container
mutation. A completed Silo install re-run with the original inputs verifies the
running instance read-only. If the CameraAgent container is stopped, the re-run
is refused with exit `3`.

## State Contract Preflight

The installer admits `cameraagent-silo-state-v1`, introduced in 0.10.0-beta.1 and declared by both the
image and instance manifest. An instance from before 0.10.0-beta.1, an unknown contract, or an
instance directory with unowned state is refused. Use a fresh install of 0.10.0-beta.1 or later with a
new instance ID and empty storage.
Run `cameraagent preflight --instance-id <uuid>` to inspect the installed state, or add
`--image-ref <immutable-local-image-reference>` to check a candidate already on the daemon.
The preflight checks the selected catalog, Identity lineage, raw journal and bind sources without
pulling an image, stopping the instance or changing its stores.

## CameraAgent State Reset

This procedure applies to the retired filesystem layout with a compatible
installer. For Silo, use the [Silo lifecycle procedures](cameraagent-silo-runtime.md#silo-lifecycle-operations).

Reset deletes CameraAgent-owned local runtime state only. It never touches deployment configuration, secrets,
credentials, installation identity, shared catalogs, another instance, or a shared service. It requires an
explicit confirmation that repeats the instance UUID, and it refuses to run until the instance has completed a
preserve-by-default uninstall and its container no longer exists.

Destructive paths, all beneath `<instance-root>/state`:

```text
state/identity          # local Identity SQLite database and owner recovery socket
state/data-protection   # Data Protection key ring
state/provisioning      # device identity and device secrets
state/raw               # raw-ingress journal, frames, index, quarantine, local observations
state/archive           # archived artifacts
state/replay-runner     # local replay runner socket directory
```

Preserved: `instance-manifest.json`, `application-identity.json`, the whole `config/` tree including
`config/secrets`, `config/owner-bootstrap`, `config/lifecycle-control`, `config/installation-verification`,
and `config/compose`, plus `<product-root>/catalogs`, `<product-root>/operations`, and instance backups.

The shared catalog files remain in place. Reinstallation selects the star catalog from the original
`--catalog-bundle` input, so a later star selection can be replaced.

An active deep-sky selection refuses `reset-state`, including `--dry-run`, before any runtime state is
deleted or installation state is rewound. If the instance is already uninstalled, first run
`hvo-sky-install cameraagent reinstall --instance-id <uuid>` to start it from its preserved state. While
installed, run `hvo-sky-install catalog select --instance-id <uuid> --catalog-family deep-sky --catalog-version disabled`.
This explicit target disables the family independently of previous-selection history; ordinary catalog
rollback still returns to the previous selection. Then uninstall, run `cameraagent reset-state`, and run
`hvo-sky-install cameraagent install --instance-id <uuid> <same immutable inputs>` with the original
install inputs. Upgrade to an image that supports the independent deep-sky catalog and reselect OpenNGC. This
ordering preserves a usable reinstall path when the original install image predates the new catalog contract.

Pending installs left by an older reset can still retain an active OpenNGC selection. Both `install --plan`
and the install run validate that snapshot and the requested image's reader support before configuration
writes. A valid retained selection keeps its mount, settings and installation-result identity; a missing or
incompatible snapshot stops admission.

The operator settings file `state/identity/appsettings.local.json` shares the Identity mount but is operator
configuration, not runtime state, so the reset carries it across the deletion. It is read before anything is
deleted, kept as `operations/cameraagent-<uuid>.state-reset-<operation-uuid>.appsettings.local.json` until it
is written back into the recreated `state/identity`, and then that copy is removed. A settings file that is a
symbolic link, has hard links, or is larger than 1 MiB stops the reset before anything is deleted.

A reset interrupted after the deletion but before the write-back leaves the file only in that copy. The next
install rerun or `reset-state` that is not a dry run puts the newest copy back before it seeds or deletes
anything, and removes a copy only once the settings file holds the same content, so a rerun never seeds a fresh
file over the operator's settings. A copy whose content differs from the settings file is left in place for the
operator.

```bash
hvo-sky-install cameraagent uninstall --instance-id <uuid>
hvo-sky-install cameraagent reset-state --instance-id <uuid> \
  --confirm-instance-id <uuid> --dry-run
hvo-sky-install cameraagent reset-state --instance-id <uuid> \
  --confirm-instance-id <uuid>
hvo-sky-install cameraagent install --instance-id <uuid> <same immutable inputs>
```

`--dry-run` records the same authenticated deletion inventory and prints the exact destructive and preserved
paths without deleting anything. Both forms write owner-only evidence to
`<product-root>/operations/state-reset-<operation-uuid>.evidence.json` containing the operation ID, request
hash, host identity, instance manifest, destructive roots, preserved paths, and the complete per-entry
ownership/mode/inode inventory captured before deletion. Deletion re-authenticates every entry's type,
ownership, mode, link count, and filesystem before unlinking it and rejects symbolic links, foreign
filesystems, and hard links.

After deletion each state directory is recreated empty with the runtime UID/GID and mode `0700`, the retained
completed installation result is withdrawn, and the retained installation phase returns to `Preflight` so the
final `install` rerun re-seeds the owner from the preserved temporary password and converges the same
instance identity back to healthy. Take an instance backup first if the deleted capture history matters; see
[product-instance-layout.md](product-instance-layout.md).

## CameraAgent Lifecycle

Install on empty storage using the [Silo layout](cameraagent-silo-runtime.md), then verify the
instance with `cameraagent silo-verify` before the first resume. The installer performs upgrades,
reinstalls and rollbacks for instances on the [baseline state contract](../hvo-install-contract.md#cameraagent-state-contract-baseline).
Reinstall starts the preserved instance with its recorded image and configuration. Use uninstall
to remove its runtime while preserving instance data. Purge additionally requires an uninstalled
instance and its exact UUID as confirmation.

Run lifecycle commands, `backup` and `restore` included, as the Docker-capable deployment user, the instance's service
account, never as root or with `sudo` (see [Backup and restore](#backup-and-restore)).
Image and catalog transitions authenticate through the lifecycle-control credential
provisioned during installation and bound to the instance manifest. Candidate
health, installation identity, owner identity, and runtime ownership are verified
without accepting an operator password file. Image references must be immutable digests:

```bash
hvo-sky-install status --instance-id <uuid> --json
hvo-sky-install cameraagent upgrade --instance-id <uuid> \
  --image-ref <repository@sha256:digest>
hvo-sky-install cameraagent rollback --instance-id <uuid>
hvo-sky-install cameraagent uninstall --instance-id <uuid>
hvo-sky-install cameraagent reinstall --instance-id <uuid>
hvo-sky-install cameraagent backup --instance-id <uuid>
```

`status --instance-id <uuid>` reports Docker's running state as `running` and
its latest CameraAgent `/alive` probe as `alive`. The installer probes `/health`
inside the selected running container and reports its HTTP code in
`healthStatusCode`. A response of HTTP 503, including a quarantined required
lane, gives `healthy: false` even with `alive: true`. A ready application
returns HTTP 200. A required local replay runner must also be ready.
Unavailable readiness observations are reported as unknown. Completed
lifecycle commands that leave a running instance also report current readiness,
including when the operator allowed quarantine for the transition.

`--allow-quarantined-readiness` on `backup`, `upgrade`, and `rollback` requires explicit per-cause health evidence
that the only unhealthy lane is the required `standard` processing lane, with a quarantine and no required-lane
pressure or operational failure. An unhealthy processing check must identify the same durable lane quarantine;
aggregate quarantine counts or a bare `terminal` reason alone are insufficient. Catalog identity, installation
identity, the container, and archive checksums are still verified. Older images without the new cause evidence are
refused; this flag is not a legacy-payload override. It remains outside the operation's request hash, so adding it
does not change immutable inputs, but readiness must still prove the narrow exception.

Upgrade and rollback require an image with the same state contract. The installer pins the
daemon, validates the Compose model, and commits the candidate's image and installation records
while capture is paused. If final settlement is interrupted, rerun the exact command with
`--resume`. See [Checkpoint and image recovery](#checkpoint-and-image-recovery).

### Backup and restore

`backup` copies the entire instance, including bulk captures. Upgrades and their checkpoint
recovery keep bulk capture files in place. Follow the
[Silo backup and recovery procedure](cameraagent-silo-runtime.md#seal-a-backup-and-retain-its-receipt)
to seal a backup, stage it after loss, and activate a replacement.

```bash
hvo-sky-install cameraagent backup --instance-id <uuid> [--plan] [--json] [--resume] [--abort] [--allow-quarantined-readiness]
```

The direct restore command and the direct restore procedures below describe
the retired filesystem layout. Silo backups require verified writer takeover.

```bash
hvo-sky-install cameraagent restore <archive> --instance-id <uuid> [--plan] [--json] [--resume]
```

**Run them as the instance's service account.** Backups are owner-only (owner decision, 2026-10-18). The service
account already owns every live store and secret a backup copies, its Identity database, Data Protection keys and
tokens, and it is in the `docker` group, which is root on the host in all but name. An archive kept from it by root
would protect almost nothing. So both commands run as that account, not started with `sudo`, and handle every archive
and every file of the instance as that account:
- Run with `sudo`, as root or as another user, they are refused (exit `3`) before anything changes, naming the
  account to run them as.
- The account is the owner of the instance root, which the installer creates as the account the instance manifest
  records. For an absent instance it is the account the backup's record names, which the backup verified as the
  instance's owner when it ran.
- Every file they write is that account's.
- **The one exception** (owner decision, 2026-10-18): before they change anything, they may call the installer's own
  folder-preparation helper, the narrow `sudo` helper `install` uses, only to create two folders, both the service
  account's: a missing `<product-root>/backups`, and an absent instance root when restoring after a purge. Each is
  first created as the account, where the product root allows it. Nothing else is privileged: a restore leaves the
  machine install record (`/etc/hvo-sky/install.json`) to `cameraagent reinstall`.

RoofController's backups run as root, in `/var/backups/hvo-roof`. The install contract (section 5) records why
SkyMonitor's differ.

**Where backups are kept.** Each backup is one file in `<product-root>/backups`, named
`hvo-sky-<instance>-<yyyyMMddTHHmmssZ>-<operation>.tar.gz`, with its record `<archive>.json` beside it.
- The folder is the service account's, mode `0700`, and both files are its own, mode `0600`.
- Before a backup changes anything, it checks the folder, even when it does not exist yet:
  - every existing folder above it must be a folder, not a link, that no group or other user can write, unless its
    sticky bit is set;
  - the folder itself, once it exists, must be the account's own, mode `0700` exactly.

  Otherwise the backup is refused (exit `3`), naming the folder and its remedy, because someone else could put another
  folder in its place.
- The first backup creates the folder, still before it changes anything: as the account where it can, and through the
  preparation helper when the product root is root's, as the production product root is. If the folder cannot be
  created, the backup is refused (exit `3`) with nothing changed. A `--plan` creates nothing.
- Copy a backup off the host as the service account, both files together. Backups are kept until you remove them.

**What a backup holds.** It is a gzip-compressed PAX tar:
- under `instance/`, every folder and regular file of the instance root, except the instance lock and the owner
  recovery socket;
- under `snapshots/<operation>/<snapshot>/`, a verified snapshot of the instance's SQLite stores, taken while the
  instance is stopped through the SQLite online backup API, as an upgrade takes one
  ([Checkpoint and image recovery](#checkpoint-and-image-recovery)), and any predecessor snapshot
  referenced by the manifest, for diagnosis;
- as its last entry, the manifest `hvo-sky-backup.json`: every entry's path, type, mode, size and SHA-256, and the
  instance, image, release, catalog and product root the backup belongs to, and the service account it ran as.

A link, device or other special file in the instance refuses the backup before anything changes.

**What proves an archive.** The record binds the archive's bytes: restore reads only an archive whose SHA-256 and length
are the ones its record names. Within those bytes, the restore also requires:
- every entry is named by the manifest, with the same type, mode, size and SHA-256;
- the manifest is the last entry and names nothing else;
- the decompressed stream holds nothing after the tar's end but zero padding.

This is a check of the archive the backup wrote, not a proof of the gzip format.

**How a backup runs.**
1. Before anything changes, it checks the backup folder (above) and that there is room on each filesystem it writes. That
   is the archive at its worst
   case (no compression, every entry's tar overhead, the snapshot it takes and the rollback snapshot the manifest
   keeps), the snapshot itself, and 256 MiB of headroom on each. Any partial archive an earlier interrupted backup of
   the instance left counts as free. Too little room refuses it (exit `3`).
2. A running instance's capture is paused and drained, and its container stopped, only while the snapshot and the
   archive are written. The container is then started, verified and resumed before the archive is read back. That
   start is made as every lifecycle start is, so on a host whose Docker cannot enforce some of the CameraAgent limits
   the backup warns first and starts without a CPU limit Docker refuses there (see
   [Upgrade, rollback and the host's limits](#upgrade-rollback-and-the-hosts-limits)). A stopped instance is left
   stopped, and the host's limits do not apply.
3. The archive is written as `<archive>.partial`, made durable, read back in full, and proved whole against its
   manifest and the hash taken as it was written. Only then does the backup commit it, under the folder's lock: the
   record is written first, then the partial gets its name. A name that is already committed is refused before any
   record is touched.
4. Standard error reports progress at most every two seconds. With `--json` each report is a `backup-progress` event.
   The backup has no fixed deadline, so a large instance is never cut off part of the way.
5. Once complete, it removes every database snapshot of the instance that nothing refers to (see below).

A failure or Ctrl+C discards the partial and puts the instance back as it was (exit `1` or `130`). The instance is
started and resumed whatever becomes of the discard. If the discard or the restart fails, both errors are reported and
the operation stays resumable. After an interruption, `--resume` keeps nothing written before the archive was complete.
From then on, it reads the archive back, proves it whole, commits it and finishes. A partial or unrecorded archive is
never restorable. If recovery already discarded that partial, `--resume` puts the instance back and settles the
operation with no backup, so it no longer blocks a later command.

A backup whose publication record exists beside its `.partial` archive has crossed the publication boundary,
including a crash before the archive rename. `--abort` refuses without discarding it; use `--resume` to verify the
recorded checksum and complete publication. A malformed publication record is not permission to discard the partial.

**A processing-lane quarantine.** `/health` stays unavailable while a required lane is quarantined, which makes the
restart after a backup or an upgrade fail and leaves the backup operation incomplete. That incomplete operation then
refuses every later lifecycle command until it is resumed or aborted. Pass `--allow-quarantined-readiness` to treat
that quarantine as backup-safe:

- `capture-lanes` must publish `Reason=required-quarantine`, `RequiredQuarantinedLaneCount=1`, a positive
  `RequiredProcessingQuarantineCount`, and zero `RequiredPressureLaneCount` and `OperationalFailureCount`.
  Optional-lane quarantines cannot justify a required-lane failure. For this readiness decision, required pressure
  means a hard count, byte or oldest-age limit reached by `pending`, `leased` or `retry_wait` work. Quarantined rows
  are excluded from those three measurements: their age and the persisted admission `pressure_state=2` do not
  constitute active-work pressure. Pending captures queued behind an ordered lane's quarantined head remain
  active work, even though they cannot drain. They still count toward the count, byte and oldest-age limits, before
  and after restart. With the default `RequiredMaximumOldestAgeMinutes=10080`, that queued backlog reaches the age
  limit after seven days; `--allow-quarantined-readiness` then refuses required-lane backlog pressure. This is the
  retained fail-closed policy, including pressure caused by work blocked behind the quarantine. Review the failed
  capture and use the owner **Processing lane quarantine** acknowledgement in [Edge work persisted across an upgrade](#edge-work-persisted-across-an-upgrade)
  when its raw evidence is still valid, let the ordered backlog drain, then retry. Unrelated required-lane pressure
  must also recover; acknowledging one quarantine does not waive other pressure or admission safeguards.
  Ordinary capture admission remains blocked by the quarantine and its retention holds are preserved.
  Worker, claim and lane-state failures remain recorded across backlog refreshes until the matching worker/claim
  operation or state refresh succeeds.
- If `capture-processing` is Unhealthy, its `TerminalCount` and `LaneQuarantineTerminalCount` must both equal the
  required processing lane's quarantine count. The latter comes from durable standard-lane work, not arbitrary
  graph callbacks. Retry, missing-product, replay-terminal/retry, unavailable-state and reconciliation failures are
  refused. The reason must exactly match `terminal`, or `terminal;processing-quarantine` when processing quarantine
  evidence is present. Missing, malformed or inconsistent evidence fails closed, including older image payloads.
- Every other unhealthy check is still refused. Degraded checks do not make `/health` unavailable and are unchanged.
  This deliberately includes a standard-lane `evidence-invalid` quarantine alongside Degraded raw ingress, provided
  all the per-cause conditions above hold. Backup, upgrade and rollback readiness do not acknowledge, revalidate or
  repair that row. Invalid raw evidence cannot use processing-lane acknowledgement; inspect and follow Raw Evidence
  Recovery instead. Unhealthy raw ingress remains refused even with the flag.
- The catalog check must still be Healthy and must still name this instance's catalog. Installation identity, container
  ownership, and the archive's SHA-256 are unchanged. A partial whose bytes differ from the hash recorded when it was
  written is not committed.

`--abort` discards the partial, puts the instance back the way a failed backup does, and settles the journal. It does
not commit an archive and does not restore or overwrite instance data. A discard failure still attempts the required
restart in `finally`, reports both failures with recovery guidance, and retains the journal until both succeed.
It refuses a backup whose archive and record are already published, even if the journal has not reached `Committed`;
finish that one with `--resume`. `--abort` is not a resume, and it cannot be combined with `--plan` or `--resume`. Run it
as the same service account. When the quarantine is why the restart failed, pass `--allow-quarantined-readiness` with
`--abort` or `--resume` as well, provided that image publishes the required cause evidence. A settled abort does not
block the next backup, upgrade, or runtime-control request. A backup whose failure or interruption was fully recovered
also permits runtime control; an incomplete backup or failed recovery still fences it until recovery succeeds. The
settled lifecycle journal is retained. Completing or aborting a backup that had stopped a running instance starts that
instance and resumes capture.

If abort's cleanup and restart succeed but its four-minute recovery budget expires while settling the journal,
the command may exit with cancellation and leave the operation incomplete. Rerun the same backup with `--abort`
(and the readiness flag when needed); it is safe to repeat the restart and finish settlement. Do not delete or edit
the retained journal to unblock another command.

**An incomplete backup on an older image.** The readiness flag cannot accept an image that lacks the cause evidence
above. If that image supports the owner **Processing lane quarantine** acknowledgement described in
[Edge work persisted across an upgrade](#edge-work-persisted-across-an-upgrade),
review the failed capture and explicitly acknowledge its standard-lane quarantine as the owner. That preserves raw
bytes and failed execution history while abandoning that lane's work; it does not retry it or mark it successful.
After health recovers, rerun the original backup with `--resume` to finish or `--abort` to discard its partial.
Evidence-invalid quarantines require the raw-evidence recovery procedure in the same section instead. If the old
image exposes neither recovery action, stop and arrange operator-assisted recovery for that image before retrying
the installer. Keep the journal, partial and instance stores intact; this flag does not bypass old-image health.

**How a restore runs.** `restore` puts back an instance that is uninstalled and preserved, or absent (after `purge`,
or on a rebuilt host with the same product root and Docker daemon). It never replaces an installed instance: uninstall
it first. `<archive>` is the backup's name, or its path in `<product-root>/backups`. Before anything changes, the
restore reads the whole archive and refuses it (exit `3`) when:
- it is partial, has no record, or its bytes are not the ones the record names;
- an entry is not the one its manifest names, the manifest is not last, or the archive cannot be read to its end;
- it belongs to another instance or product root, or its record names another account than the one running the
  restore;
- the catalog it needs is not installed, Docker is another daemon, or the instance's container exists;
- there is not enough room for what is left to do. A fresh restore needs room to stage the archive and to copy each
  database it puts back, with current-size allowances for a carry trial and its rollback journal. A resumed one needs room only for what it has not done: none for staging once the journal
  records the archive staged, and none for the database copies once it records the databases restored.

A `--plan` makes the same checks and writes nothing.

The restore then:
1. records the counters the replaced instance handed out;
2. reads the archive a second time, staging its files in `<instance-root>/.hvo-restore/<operation>` and verifying
   every byte again. If any counter the replaced instance handed out could not be carried into the backup's
   databases, it stops here, with nothing replaced;
3. swaps the staged files in, keeping what they replace until it completes. Each move is a rename on one filesystem,
   durable in both folders before the next step. A resumed restore syncs both folders of every rename again, those it
   finds already made included, since an interruption between a rename and its sync leaves it undurable;
4. puts the databases back through the same staged, durable and verified snapshot restore an upgrade's recovery uses,
   carrying every counter past what the replaced instance handed out. A database that hands out identities, and that
   the backup does not have because the instance created it later, is carried over from the replaced instance whole:
   the database file with its WAL, journal and shared-memory files, as one unit. An interruption between them leaves
   the rest to move when the restore is resumed. The restore is not done until every counter is at least as high as
   the replaced instance took it;
5. revokes again the credentials and authority the live instance revoked after the backup, and reports each change:
   - an API key the backup holds and the live store does not is deleted;
   - an account whose password or security stamp changed keeps the live password and stamp;
   - an account the live store demoted is not the site owner;
   - a role or claim the live store removed is removed;
   - an account the live store no longer has loses its password, roles, claims and site ownership, and is locked out.

   With no live credential store to compare (an absent instance), it warns loudly that every key and password valid at
   the backup is valid again. With `--json`, both are a `credentials-restored` event;
6. keeps the live instance's owner settings over the backup's, because at every start CameraAgent makes the account
   they name the site owner, and creates it from the temporary password when it is missing:
   `config/secrets/LocalIdentity__AdminEmail`, the other `LocalIdentity__Admin*` settings,
   `LocalIdentity__AllowMissingAdminPassword` and `config/owner-bootstrap/temporary-password`. It also keeps the owner
   email the live records name, which `reinstall` verifies the running instance against. So the backup does not give
   back site ownership the live instance moved.
   - When the backup does not hold the live owner's own account, as after a purge and a fresh install with another
     owner, or with the same email but a new account, the restore puts the live account in place, with its live
     password. An installed CameraAgent can only find its owner, by its email, never create it, because the installer
     withdraws the temporary password once the owner is seeded.
   - Every account the backup holds under the live owner's email or sign-in name gives them up first. One the live
     store no longer has gets a sign-in name no other account has (`removed-<id>`, or `removed-<id>-2` and so on),
     loses the email, and is locked out. One the live store still has takes the sign-in name, email and lockout the
     live store gives it, as one an earlier restore of the same backup gave way, so restoring a backup again changes
     nothing more.
   - The restore reports each setting and account it kept, settings by name only (`restore-live-owner-settings-kept`).
     With no live instance it warns loudly that the backup's owner settings are in force again
     (`restore-backup-owner-settings`).

The instance is restored uninstalled, with its release records settled for the restored image. The machine install
record is not touched: start the instance with `hvo-sky-install cameraagent reinstall --instance-id <uuid>`, which
brings it up through the verified reinstall path and settles the install record from the restored manifest. The Docker image the backup names must still be on the host for that.

Before the swap, a failure or Ctrl+C removes what was staged and changes nothing else. After it, the restore can only
go forward: `--resume` finishes it.

**Database snapshot cleanup.** When a backup or restore completes, it removes every snapshot under
`<product-root>/operations/lifecycle/<operation>/state-snapshots/` that its manifest says belongs to this instance and
that nothing refers to. A snapshot is kept when:
- the instance manifest retains it for diagnosis;
- an unfinished operation in the instance's journal wrote it or names it;
- the manifest that operation saved names it.

A snapshot whose manifest cannot be read, or that belongs to another instance, is never touched.

### Checkpoint and image recovery

For a Silo installation, `upgrade --plan` and upgrade preflight check the running
CameraAgent for an unhealthy `disk-pressure` check. If the `/health` probe times
out, exits with a non-zero status, or returns a report the installer cannot
parse, preflight proceeds with the filesystem headroom check as its fallback.
Preflight measures the state, operations and Silo data filesystems and budgets
the small database checkpoint and recovery writes where they will land.
The Silo release threshold includes the installer reserve
(the larger of 10 GiB and 5% free), the catalog and cleanup reserves, and the
1 GiB recovery margin. When the projected space is below the threshold, the
refusal gives the shortfall in bytes. Free space or grow the indicated volume,
wait for any active hold to clear, then rerun the original command if preflight
refused before starting an operation.

The installer groups paths by filesystem device identity (`st_dev`). Separate
btrfs subvolumes or ZFS datasets can report distinct device identities while
drawing space from the same pool. Maintain enough combined headroom in that pool
for state, operations and Silo data.

Before an upgrade or rollback, the installer pauses and drains capture, records the operation and
its exact predecessor identities, and stops the writers. It checkpoints the small databases and
protected deployment records without archiving bulk frames, catalogs or the Silo store. Provider
request floors and other non-rewindable facts remain protected. A candidate starts only after the
checkpoint is recorded and stays paused through readiness and installation verification.

On candidate failure before commit, the installer verifies and restores the operation's original
checkpoint and configuration, then starts and verifies the predecessor. Its diagnostics and
journal identify the operation. If the process was interrupted, rerun the same command with
`--resume`, keeping the exact instance and image inputs. After commit this settles the committed
image, including the release record and capture resume.

If disk pressure appears during the upgrade and the restarted predecessor still
reports `disk-pressure`, exact rollback stays at the `Restoring` phase with
capture held. The error and journal name the unhealthy checks. Free space or grow
the affected volume and wait for CameraAgent's health to recover. Then repeat the
original upgrade with `--resume` and the same instance, image source and other options.
This command resumes an upgrade started from a downloaded release folder.

```bash
hvo-sky-install cameraagent upgrade --resume --instance-id <uuid> --release /path/to/release --no-download
```

Keep the lifecycle journal and the operation's checkpoint in place. The resume
verifies the predecessor and rechecks space before taking the next checkpoint.

To run the retained earlier build of the baseline contract, use
`hvo-sky-install cameraagent rollback --instance-id <uuid>`. Inspect it first with `--plan`.
The previous image and Compose model must still match the retained identities. Rollback keeps
the live databases, captures and instance settings. It has its own checkpoint for recovery
if the rollback itself fails.

Manual rollback skips the upgrade disk-pressure preflight so it remains available in an
emergency. During an active disk-pressure hold, verify there is enough free space for
the rollback checkpoint and recovery writes before running the command.

### Rolling back from 0.10.0-beta.7 to 0.10.0-beta.6

Beta.7 adds seven optional read-performance indexes to the Schema 1 raw journal.
Beta.6 requires its original Schema 1 object set. After draining capture and
stopping the container, the beta.7 installer validates the live journal and
removes those indexes in one SQLite transaction before starting the retained
image. The installer checks the resulting beta.6 raw and processing definitions,
the processing version marker, database integrity, and foreign keys before
committing. Captures and their processing and Silo references written since
the upgrade stay in the live state. A repeated rollback can run with the
indexes already absent. A beta.7 image constructs them again during startup
before opening capture admission.

For an offline rollback when the automatic procedure is unavailable, use the
instance's live `raw/journal/raw-ingress.db` under its state root. Pause and drain
capture, stop all containers and other writers that can open the journal, and
take a verified offline backup including the current Silo state. Use the runtime
account for SQLite access. Keep any SQLite WAL and journal sidecars with their
database throughout the operation. Before executing the SQL, confirm that
`PRAGMA user_version` is `1`, `PRAGMA application_id` is `1213616713` (hex
`0x48565249`), and that each present index in the list has the expected
[beta.7 definition](../../src/HVO.SkyMonitor.CameraAgent.Common/Capture/Processing/ProcessingReadIndexSchema.cs).
Compare the remaining definitions and the `capture_processing_schema` marker
against a known-good beta.6 Schema 1 journal. Record the capture, processing,
and Silo references needed to verify the rollback, including captures written
after the upgrade.

Run the following in an interactive SQLite session with `.bail on`. Keep the
transaction open while checking the results.

```sql
BEGIN IMMEDIATE;
DROP INDEX IF EXISTS main.ix_processing_executions_recent;
DROP INDEX IF EXISTS main.ix_processing_executions_recent_by_class;
DROP INDEX IF EXISTS main.ix_processing_executions_normalization_plans;
DROP INDEX IF EXISTS main.ix_processing_outputs_retention_order;
DROP INDEX IF EXISTS main.ix_processing_outputs_unavailable_state;
DROP INDEX IF EXISTS main.ix_processing_outputs_scene_consumers;
DROP INDEX IF EXISTS main.ix_processing_outputs_scene_lineage;
PRAGMA integrity_check;
PRAGMA foreign_key_check;
```

Verify that the only schema differences are the listed indexes, that
`integrity_check` returns `ok`, that `foreign_key_check` returns no rows, and
that the recorded capture and processing references still agree. Run
`COMMIT;` if every check passes, or `ROLLBACK;` if any check fails. Close SQLite,
start the retained beta.6 image, and check readiness and capture continuity.
Open a post-upgrade capture and its retained preview or product to verify the
Silo references before resuming capture.

### Upgrade notes and older targets

An upgrade from a release reads the release's `release.json` (install contract sections 4 and 6). Before it changes
anything, including before the lifecycle journal, it does two things:

- It prints the upgrade notes of every release after the installed version, up to the release the target belongs to.
  A release candidate shows its release's notes. `--dry-run` shows them too.
- It refuses a target older than the installed version and points to `cameraagent rollback` for the retained compatible image.

Upgrade-note text follows one terminal-safety rule. CRLF becomes LF; LF and TAB are retained, so tabs keep their
existing terminal spacing behavior. All other Unicode controls (Cc), all format characters (Cf), line and paragraph
separators (Zl/Zp), private-use characters (Co), and Unicode noncharacters are refused. This includes bidi controls,
LRM/RLM/ALM, zero-width formatting, BOM (U+FEFF), and soft hyphen. A refusal names the note's version and the first
unsafe code point as `U+XXXX` (at least four hexadecimal digits), without echoing its text. Ordinary letters,
punctuation, symbols, combining marks and spaces in any script remain valid.

Human rendering applies the same rule as defense in depth for directly constructed notes: unsafe code points appear
visibly as `<U+XXXX>`, including lone CRs and U+2028/U+2029. Only CRLF is normalized to LF; unsafe Unicode separators
are escaped rather than turned into extra lines.

With `--json`, standard output carries only the one result, which is written when the upgrade ends, so the notes are
written to standard error first as one `upgrade-notes` event on a single line:

```json
{"schemaVersion":1,"event":"upgrade-notes","upgradeNotes":{"installedVersion":"1.0.0","targetVersion":"1.2.0","notes":[{"version":"1.1.0","text":"Nothing to do by hand."},{"version":"1.2.0","text":"Read the Camera \u0026 rig page after upgrading."}]}}
```

- The event comes before the journal, the pause and the image change, so a caller sees the notes before
  anything changes. A failed upgrade has already written it, and its error object follows it.
- `installedVersion` is `null` when it is not recorded. `text` keeps its line breaks as `\n`.
- The result repeats the notes in its `upgradeNotes` member. A result with no `release.json` behind it has no such
  member.
- A refused older target writes no event, only the error object.
- Read standard error line by line: an object with `event` is an event, one with `errorCode` is the error, and callers
  ignore event names they do not know.

The installed version is the one the retained release record names for the running image. An instance installed from an
image reference records none. Its upgrade then shows every note up to the target, says that the installed version is not
recorded, and cannot apply the older-target refusal.

An upgrade from `--release` reads the notes from the release's `release.json`, and records the installed release
version once the upgrade completes (see [Release Install](#release-install)). An upgrade from `--image-ref` has no
`release.json`, so it shows no notes, withdraws the release record, and leaves the next upgrade without an installed
version. If an upgrade fails before commit, the prior release record continues to describe the restored image.

### Protected installation verification

The protected installation-verification GET used by both the pre-mutation owner
state read and full installation identity verification has one finite **120-second
verification deadline**, including attempts, retry delays and response-body receipt.
Only HTTP 503 with `X-HVO-Installation-Verification: scrub-pending` is retried,
at one-second intervals within that same original budget. Other responses keep
their existing refusal policy. There is no unlimited retry or change to the
separate health/startup, login or drain limits. An elapsed request deadline reports
`CameraAgent installation verification request timed out.` without transport
details or credentials. Caller cancellation remains cancellation, not a timeout.
Before mutation, a timeout follows the existing refusal policy without pause,
stop, snapshot, or image replacement; caller cancellation leaves an unmutated
operation resumable. Do not manually repair the journal or reset the instance.
Issue [#1041](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1041) records
an old-image response of about 35 seconds, beyond the former 15-second client
limit; this CLI compatibility allowance does not fix or attribute the endpoint's
underlying repeated work.

Current agents maintain an authenticated retained-integrity ledger during managed
publication, retention, reconciliation/quarantine and raw-journal changes. A
qualified protected read validates fresh current configuration, schedule,
protected location/history/manual state and owner readiness, plus a small
protected checkpoint. It does not traverse retained capture history. The
checkpoint binds the current process, explicit validation contract/history and ledger
generation; it is never immutable installer identity.

**Out-of-band tampering is detected at the next full scrub**, an explicit policy
approved by Roy for #1041. Full scrubs authenticate the expected ledger and
validate all current retained JSON/journal bytes after unclean/dirty startup,
restore, relevant configuration/location changes, explicit requests and scheduled
maintenance before the original 24-hour expiry. A clean restart authenticates the
previous checkpoint and complete expected-row commitment, compares authenticated
file size/mtime and journal checksum/length metadata, and reads only changed,
new or unaccounted content. Metadata-preserving out-of-band changes are still
found by the next full scrub. Incremental restarts never extend that deadline. Unchanged normal configuration loads, including five-minute
rig-profile synchronization and deployment continuity polls, use the qualified
checkpoint and do not start another scrub. Protected reads independently expire qualification after
24 hours. Changes to managed evidence are checked at publication; arbitrary
external edits can precede a successful protected read until the scrub detects
them. Schema, corruption and location-provenance checks remain in the full scrub.
The [implementation report](../validation/issue-1041-run2-ledger.md) describes
this boundary, writer inventory and local scale/recovery evidence.

Unqualified, expired or busy verification returns sanitized HTTP 503 and
`Retry-After: 1`, with no successful installation identity. Pending work uses
`X-HVO-Installation-Verification: scrub-pending`; a failed, unchanged qualification
uses `recovery-required`. Only pending is retryable by the installer, inside the
same finite 120-second budget. A request timeout or caller cancellation does not
cancel the host-owned scrub. Older installers fail on pending state; retry their
lifecycle command after qualification completes. No identity comparison is bypassed.

Startup checks the configuration and protected location authority, validates the
local Silo admission sidecars, and queries the newest 48 hours of the raw journal
through its capture-time index. It checks at most 20,000 admission sidecars and
20,000 recent journal rows, with a 4 GiB shared JSON budget and an 8 MiB limit per
manifest. Exceeding a limit refuses recent readiness. Recent evidence failures
leave the host and recovery UI available, report unhealthy location readiness,
and prevent capture admission. Older and quarantined evidence is checked during
background verification.
The registered host directly refuses startup before reporting success if the
configured raw journal has an unsupported SQLite version, identity or schema,
if a journal or SQLite companion path is not a regular file, or if recovery
files remain without the main journal. Preserve the journal, its SQLite
companions and the diagnostic. For a supported schema, later retained-evidence
recovery follows the readiness behavior described above.

After host startup, one coordinator performs incremental or full background
qualification; a checkpoint alone never grants new-process lifecycle readiness.
A failed bounded recent check revokes incremental eligibility. The background
pass must then read actual bytes; matching size/mtime or journal checksum/length
cannot erase that observed failure. Recent readiness returns only after a full
successful qualification or a successful fresh recent check. Capture
configuration publication also waits for safe recovery: schedule initialization
can invoke raw-ingress reconciliation, so that work runs after host startup too.
Capture admission, calibration recovery and distribution initialization also wait
until the host has started. A deferred initialization failure leaves recovery
available, marks capture readiness unhealthy and emits event 7312 with the service
and error types only. Configuration initialization retries at most five times,
with 1/2/4/8-second delays; success clears only that service's failure. Health is
Unhealthy (HTTP 503) during this failure, so the installer cannot accept stopped
capture as a healthy upgrade. Persistent failure stays unhealthy. Repair through
an authorized procedure and restart normally after retries are exhausted; do not
delete evidence or reset trust. Dependencies that are merely pending remain degraded. The installer's
normal health wait can reach the recent-ready host while qualification continues.
An upgrade or backup attempted before full qualification still refuses
within its original verification budget. If background work exceeds 120 seconds,
wait for it to finish before retrying; repeated HTTP timeouts do not restart it.
Complete metadata discovery, row authentication and full scrubbing remain linear
background work. The current incremental pass copies and rewrites the whole
entries table on every restart; it avoids retained-byte reads but is not an O(1)
qualification algorithm. Raw recovery also remains linear; host startup and qualified protected reads do not walk the full
corpus. Clean, authenticated older files avoid actual-byte reads and repeated
Data Protection operations; the optional hints use row MACs. An explicit semantic
validation version replaces build MVIDs, so unrelated upgrades do not invalidate
proofs. Missing/corrupt hints fall back to byte verification.

Only an orderly, drained shutdown can seal a checkpoint clean. A running process
keeps its checkpoint unclean; crashes, pending writes, recovered hot journals,
restore and rollback force actual-byte full qualification. SQLite recovers a hot
ledger journal before unchanged layout/authentication checks. A hot optional hint
index is discarded and rebuilt; its failure never replaces authoritative proof. Pending declared writes are validated against
their intended result. Incomplete restores, unexplained file/ledger drift and
damaged authoritative state refuse verification. Restore paired retained state
and ledger from a known-good backup or repair through an explicitly authorized
procedure; never delete the ledger/evidence to force adoption. An agent that
predates this ledger cannot maintain it after rollback, so a later new agent
will detect those unexplained changes and refuse qualification.

Data Protection row proofs and new MAC proofs. The per-ledger random MAC secret
is protected in metadata; nonce/key/digest/kind/generation and the authenticated
set commitment remain bound. A full background scrub rewrites legacy rows in
batches. An interrupted rewrite never qualifies. Offline paired restore must
use the matching updated installer: carried file proofs are authenticated and
re-signed under the target snapshot's secret, or as legacy protected proofs for
a legacy target. Older installers are unsupported for this private-state
migration/restore boundary, even though qualified HTTP verification remains wire
compatible with an older client. Checkpoint recovery pairs the original image
with its saved ledger and associated state.

Protected history seals the original integrity-ledger nonce. Removing both ledger
files does not turn an established installation into a legacy installation.
Initial adoption syncs nonce metadata before publishing the seal; incomplete
adoption requires full verification. The sealed-history reader boundary is
declared by the image. Checkpoints pair the integrity database with protected
history, manual state, identity marker and integrity checkpoint. All parts are verified
before restore; capture/product files are preserved. Interrupted restores remain
pending and can resume. Old database-only snapshots cannot reconstruct sealed
state and are refused before mutation when integrity state is present; restore a
complete paired backup. Use the matching installer for paired-state recovery.
Paired checkpoint recovery preserves authenticated current capture/product file proofs
while restoring the snapshot's authenticated journal expectations; retained files
are not discarded to make a prior ledger fit. Both complete entry and pending-intent commitments must
validate and belong to the same authority. Authenticated current file intents and
snapshot journal intents survive restore without becoming completed proofs; the
next full scrub checks their actual bytes/schema before trust. Mismatched or
unverifiable source state refuses;
the restarted agent still performs a full scrub. A paired snapshot that explicitly records ledger/checkpoint absence and authenticated
unsealed history can recover a failed first upgrade: restore removes only the
candidate-created ledger, restores the old protected files, and preserves retained
captures/products. A later new runtime must fully validate and adopt that legacy
state before qualifying. Historical database-only snapshots without this paired
absence evidence still require a complete paired backup. Database-only restore of an established target
ledger refuses if its current source disappeared, even when a derived
overlay exists; deleting the ledger never authorizes silent adoption. Derived
restore overlays are protected and bound to the selected snapshot and current
file set, so interrupted restores can resume without trusting partial state.

Complete-backup restore verifies the archive and its database snapshot before
replacing the instance. It authenticates the archived ledger with the extracted
keys and stages it beside the archived retained files. Before publishing the
staged ledger it removes and durably syncs only the staged clean checkpoint;
protected history, keys, ledger expectations and captured evidence stay intact.
The first archive qualification therefore reads actual bytes even if extraction
preserves size and timestamps. Use the updated installer for complete-backup
restore; earlier installers do not perform this checkpoint revocation. DB-only
restore instead advances ledger generation. Database-only restore still
refuses a deleted established ledger. Archive restore leaves the instance
uninstalled; reinstall/startup must finish a full scrub before protected
verification succeeds. Missing keys or drift never qualify restored state.

Ordinary configuration/continuity loads wait cancellably for short authority commits or
managed writes; full corpus walks release the configuration gate; the protected endpoint alone uses the finite one-second local gate
wait. An unchanged protected location can remain available to ordinary callers
while retained integrity is unqualified. This does not qualify an installer
identity: ordinary reads request the same host-owned, coalesced scrub. A failed
unchanged state latches recovery-required; time or another continuity/rig poll
cannot launch a replacement scan. Authorized repair followed by a normal agent
restart, a real managed generation/configuration change, or the scheduled
maintenance pass can retry qualification. There is no reset/delete recovery or
new operator scrub endpoint. After repairing evidence, wait for successful full
qualification before lifecycle commands. Missing authoritative state requires a
complete paired backup or an explicitly authorized recovery procedure.
Identity reconciliation runs in the background and checks the current config
snapshot before commit; concurrent edits receive bounded re-reads.

Paired checkpoint recovery restores protected location history and its integrity ledger together.

The separate optional parse index has bounded batches/memory and no fixed
proof-count cap. Fully checked prefixes survive canceled full scans; auxiliary
JSON cannot become a frame-manifest proof. Missing/corrupt proofs are cache
misses. Optional index I/O failures log a sanitized warning and continue without
acceleration; they do not prevent startup or leave in-memory location behind
successfully durable authority. An incomplete index never certifies the corpus.

Startup tolerates malformed/schema-invalid sidecars as the baseline did, so raw
reconciliation and the authenticated quarantine/retry UI can run. It continues
to reject contradictory valid location provenance and invalid protected authority.
Strict installation verification still refuses invalid current retained JSON,
including quarantine contents. Preserve evidence: use the recovery UI to inspect
audited state and existing authorized repair/restore workflows; never reset,
delete retained evidence, or edit protected history to force verification through.
If the bytes cannot be repaired through an authorized workflow, retain the
refusal and seek an explicit disposition decision from Kepler/Roy. Starting the
host/recovery UI is not proof that protected lifecycle verification will pass.

Upgrade compares the current installation's complete identity before
image mutation; running backup compares it before pause/stop. Stopped backup stays
offline, and plans perform no protected read. Old installers receive the faster
endpoint from a new agent without a wire change. New installers retain the finite
deadline against an old agent and cannot make that agent faster. Pre-mutation
verification always runs on the currently running agent: a server-only change
cannot unblock an already-slow old runtime's pre-upgrade verification. A fixed
image must reach the installation while its running verifier can still finish.

Capture-admission initialization is a CameraAgent startup responsibility that
runs after configuration initialization and before the processing and capture
workers; it does not depend on the camera capture worker reaching its loop. The
lifecycle client treats uninitialized `Initializing` or `Unavailable` snapshots
as transient startup observations. An authenticated pause or resume request made
before that initialization completes returns `503 Service Unavailable` with a
one-second `Retry-After` header and does not try to initialize capture admission
on the request thread. The installer retries that response, `408`, `429`, and
non-`500` 5xx responses with one idempotent command ID inside the existing drain
deadline, honoring `Retry-After` when present. A `500` or a non-transient status
remains terminal. Once capture admission is initialized, a
`Running` or terminal `Unavailable` snapshot fails a drain confirmation after
the first state read instead of consuming the full drain deadline.

Uninstall removes only the selected Compose runtime and preserves config,
secrets, state, evidence, rollback identities, and shared catalogs. Purge is a
separate operation and requires `--confirm-instance-id <same-uuid>` after
uninstall. Purge quarantines the inode-authenticated instance tree and resumes
deletion from that tombstone after interruption; it never republishes a partially
deleted tree.

`<productRoot>/cameraagents` stays `root:root 0755`, so the runtime user cannot
rename or remove its entries. Purge first tries each of its two namespace
mutations as the runtime user. Only when the kernel denies that does it run
`sudo -- /proc/<pid>/exe internal-purge-namespace` for exactly one of them:

- **quarantine** renames `<instance-id>` to
  `.purge-<instance-id>-<operation-id>` without replacing an existing entry;
- **remove** removes that tombstone after the runtime user has emptied it
  through the inventory-bound deletion.

The helper re-reads and validates the host policy itself and accepts only the
production product root it resolves, and only when `sudo` reports the same
non-root UID and GID that the command names. It opens every component from `/`
to `cameraagents` without following links and requires each to be root-owned
and not writable by group or other users; under a host-policy root every
component must also belong to group `root`. It derives both entry names
from the instance and operation identifiers. It acts only on a runtime-owned
directory with the authenticated inode and device, on the namespace's own mount,
and it removes only a tombstone that holds no subdirectories; the kernel refuses
any remaining file. It never deletes recursively and never widens a permission.
The CLI re-authenticates the result after the helper returns. A denied or failed
helper leaves the journal at `Purge / Mutating`; rerun the same command with
`--resume`, which continues from whichever side of the atomic rename the
interruption left. Once the journal records the mutation, the CLI adopts an
instance root only if it is the evidenced tree. A retry before quarantine reuses
the deletion evidence that its first attempt recorded and never replaces it. It
continues only when all of these match:

- the evidence names this operation, request and host, and records no
  settlement;
- the evidence records exactly the current manifest and, when it recorded one,
  the current `cameraagents` directory;
- the current tree is exactly the evidenced inventory.

An added, missing or replaced entry stops the retry before anything is renamed.
The CLI also refuses any instance root that reappears after the purge committed
its deletion.

The `Manual` contracts in `PurgeNamespaceRootTests` prove this boundary with
real root ownership. Each run uses a disposable private mount namespace, so the
host's `/var/lib` and installed instances are never touched. The run needs a
non-root user with non-interactive `sudo`, `unshare`, `setpriv`, a reachable
Docker daemon, and a published CLI:

```bash
dotnet publish src/HVO.SkyMonitor.Deployment.Cli -r linux-x64 -c Release -o /tmp/hvo-cli
HVO_DEPLOYMENT_CLI_PUBLISHED=/tmp/hvo-cli/HVO.SkyMonitor.Deployment.Cli \
  dotnet test tests/HVO.SkyMonitor.Deployment.Cli.Tests --configuration Release \
  --filter "TestCategory=Manual&FullyQualifiedName~PurgeNamespaceRootTests"
```

Sometimes `--resume` finds neither the instance root nor its tombstone, although
the journal never committed deletion. The tree is gone from its name, but that
does not prove it was removed, because it may have been moved instead.

The CLI therefore never settles that case on its own. It refuses and prints the
operation ID. Once the operator has confirmed that the tree was removed outside
the CLI, they rerun the same command with that ID as an explicit disposition:

```bash
hvo-sky-install cameraagent purge --instance-id <uuid> --confirm-instance-id <uuid> \
  --resume --confirm-removed-operation-id <operation-id>
```

The disposition is accepted only with `cameraagent purge --resume` and a
canonical, nonempty UUID. It is not part of the request hash. It must name the
interrupted purge. The CLI refuses it whenever the instance root or the
tombstone exists, and whenever the purge already committed its own deletion.

Even with the disposition, the CLI settles only when all of these hold:

- the journal and the retained deletion evidence match the request and this
  host;
- the Docker daemon matches and no container references the instance;
- `cameraagents` is the directory that held the evidenced tree, when the
  evidence recorded it. Evidence written before that identity existed relies on
  the operator's disposition alone for this check;
- `cameraagents` is on the device that held the evidenced tree, so an unmounted
  data filesystem is not mistaken for a deletion;
- nothing exists at the instance name, not even a dangling link;
- no other tombstone of the instance exists;
- the evidenced tree is not under any other name in `cameraagents`.

The CLI then flushes `cameraagents` to disk so that the observed absence is
durable. Only after that does it record `"settlement": "already-absent"` with a
time in the evidence, complete the journal, and report the outcome
`already-absent`, not `completed`. It does not claim it deleted the tree, and it
creates no path. A committed purge whose emptied tombstone has gone also flushes
`cameraagents` before it completes. If a flush fails, the journal stays
resumable. A completed or settled purge is terminal: another `--resume` reports
that no matching interrupted purge exists.

The CLI cannot see a tree that was moved out of `cameraagents`. That is why the
disposition is required, and the operator who supplies it is attesting removal.

### Catalog lifecycle

Catalog versions are explicit per instance.

```bash
hvo-sky-install catalog install --catalog-bundle /owner-private/catalog.bundle
hvo-sky-install catalog select --instance-id <uuid> --catalog-version <version>
hvo-sky-install catalog rollback --instance-id <uuid>
hvo-sky-install catalog gc --catalog-version <version>
```

Each approved catalog ID has its own root at
`<productRoot>/catalogs/<catalogId>/versions/<package-version>`. The default
for a fresh install is HYG 4.4 (`hyg-v44-production`). Supply the composed bundle
at fresh install to use that lineage. CameraAgent declares `hvo-approved-catalogs-v4`.

`catalog install` validates the bundle against the registry and publishes an
immutable revision. `catalog select` selects a different verified revision of
the instance's installed star lineage. `catalog rollback` restores the previous
revision of that lineage and refuses if none exists. Both transitions refuse
while capture-processing work is pending or awaiting retry. This is the
catalog rollback baseline for later releases. The previous revision stays
pinned for retained captures. See the [HYG 4.4 catalog snapshot](../catalog/hyg-v44.md) for package details.

After a star catalog select or rollback, check **Registered stack** under
**Operations → Health & diagnostics**. The file configuration can stage a
pending draft while the active schedule keeps its existing pin. In
**Operations → Schedule**, review a pending draft that pins the installed
catalog and preserves the selected rig equipment. Use **Review apply**, or
**Review rollback** if the draft predates the active revision. Confirm the
capture settings before activating it. If no draft is pending, the signed-in
**Registered stack** check identifies a compatible revision among the newest
20 shown in **Revision history** and gives the corresponding action.

If the pending draft already pins the installed catalog but its equipment
differs from the selected rig, complete any pending named-rig restart and
check **Registered stack** again. If the equipment can be matched in
**Operations → Schedule**, edit that pending draft to match the selected rig
and save it. The editor preserves the pending draft's opaque options,
including its catalog pin. Use **Review apply** on the saved draft, or
**Review rollback** if it predates the active revision.

If no compatible revision is available and no pending draft pins the installed
catalog, restore the catalog version pinned by the active schedule with
`hvo-sky-install catalog select --instance-id <uuid> --catalog-version <version>`.
Use that same action if the pending draft's equipment cannot be matched in
the editor.
The Schedule editor and API restore opaque options for the existing solver
step from the pending basis, or from the active basis when no draft is pending.
Editing that step keeps the basis's pin. CameraAgent skips re-staging unchanged
file profiles, even if the matching revision has fallen outside the newest 20
rows. Restoring the pinned catalog takes effect without a schedule activation.

A named processing graph can retain a separate astrometry pin, including a
`configured-basic` revision selected by rollback. After resolving the schedule
warning, check **Registered stack** again. If it still reports a graph pin
mismatch, open **Operations → Pipeline** and select the refreshed
**configured-basic** revision or activate a matching named graph. Per-exposure
astrometry can fall back to relative registration or a single exposure until
the schedule and graph use the installed catalog. Retained evidence keeps its
stored pins throughout.

Standalone OpenNGC has an independent selection, previous selection and
read-only mount. Install its bundle with `catalog install`, select a version
with `catalog select --instance-id UUID --catalog-version VERSION`, and restore
its previous selection with `catalog rollback --instance-id UUID --catalog-family deep-sky`.
To disable it, use `catalog select --instance-id UUID --catalog-family deep-sky --catalog-version disabled`.
Each family's selected, previous, backup, historical and interrupted-operation
references protect revisions from collection.

Mutating garbage collection requires one explicit version. A dry run without a
version plans collection across every installed approved catalog ID. It fails closed on
unknown instance roots, malformed selection pointers, active Docker mounts,
manifests, backups, operations, rollback slots, or historical reconstruction
references. Interrupted deletion continues from an authenticated tombstone and
never restores a partial immutable catalog. Resume requires the same explicit
version and `--resume`; request hash, operation ID, host, daemon, root inode, and
the original tree inventory must still match. Missing original entries are
accepted after partial deletion, while additions and replacements fail closed.

Remote orchestration and physical-camera discovery remain
future lifecycle scope.

## Harness Inputs For A Published Image

Exercise a current published CameraAgent image in a disposable Silo-layout
install from the release directory. [Silo runtime installation](cameraagent-silo-runtime.md#install)

The `scripts/test:deployment-installer` harness accepts
`HVO_INSTALLER_RELEASE_ARCHIVE` in place of a locally built image. Set
`HVO_PRODUCTION_CATALOG_BUNDLE` to the exact production catalog bundle and use
a short `TMPDIR` on local ext4. The harness prepares the native pinned Silo image
on Docker before it installs from the CameraAgent archive with `--no-download`.
It exercises in-process replay configuration, Silo lifecycle recovery and
backup staging on the disposable instance.

The `scripts/test:cameraagent-dual-standalone-smoke` runner accepts a prebuilt
image for diagnostics via `HVO_CAMERAAGENT_SMOKE_IMAGE`. The checked-in Compose
file lacks the Silo service and binding needed to start a current image.
[Two isolated standalone CameraAgents](smoke-test.md#two-isolated-standalone-cameraagents)

The installer harness derives its native platform from `uname -m`.
`x86_64` selects
`linux/amd64` and the `linux-x64` deployment CLI, while `aarch64` or `arm64`
selects `linux/arm64` and the `linux-arm64` CLI. Any other architecture is
refused. The Docker server must be local Linux of the same normalized
architecture, and every archive loaded by the harness must report that native
platform. An emulated image or an ARM host driving an x64 Docker server is not
native qualification evidence.

### Release install and upgrade smoke

Integration pre-releases, betas, release candidates, and final releases run all
three scenarios from the draft's files on native `linux-x64` and `linux-arm64`
runners before publication. To repeat the gate on a qualified disposable host,
download the files for that platform and run `scripts/test:release-install --release <folder>`.
See [the scenarios and local reproduction steps](prereleases.md#building-a-release-locally)
and [the release approval flow](releases.md#what-the-workflow-does).

## Build Evidence

Build the two supported self-contained binaries with:

```bash
dotnet publish src/HVO.SkyMonitor.Deployment.Cli/HVO.SkyMonitor.Deployment.Cli.csproj \
  --configuration Release --runtime linux-x64
dotnet publish src/HVO.SkyMonitor.Deployment.Cli/HVO.SkyMonitor.Deployment.Cli.csproj \
  --configuration Release --runtime linux-arm64
dotnet publish src/HVO.SkyMonitor.CameraAgent.ReplayRunner/HVO.SkyMonitor.CameraAgent.ReplayRunner.csproj \
  --configuration Release --runtime linux-x64
dotnet publish src/HVO.SkyMonitor.CameraAgent.ReplayRunner/HVO.SkyMonitor.CameraAgent.ReplayRunner.csproj \
  --configuration Release --runtime linux-arm64
```

Each installer publish is one self-contained file. The native SQLite library that catalog validation opens is bundled
into it, and the .NET host extracts it when the installer starts, under `$DOTNET_BUNDLE_EXTRACT_BASE_DIR` or, by default,
`~/.net`; the user running the installer needs a writable home for that. `scripts/release:assets` refuses a publish that
leaves anything the installer loads beside the executable.

Each installer publish is stamped with its version and commit. A publish given no version is the product version's
development build, `X.Y.Z-dev+<commit>`. A release passes `-p:Version=<version> -p:SourceRevisionId=<40-character
commit>`. The build refuses a version that is not the product version or a pre-release of it (`Directory.Build.targets`,
[releases.md](releases.md#the-product-version)), a version that is not 1-128 letters, digits, periods and hyphens, and
a commit that is not 40 lowercase hexadecimal digits or `unknown`. `scripts/ci:component-publish delivery`, the Architecture & Publish job and the release workflow
each check that `--version` prints exactly `<version>+<commit>`. On ARM64 they check that the binary contains that
string.

Run the x64 output with `--capabilities`; require protocol version `1` and
completed runtime/native-library warmup. The ARM64 advisory publishes the ARM64
artifacts on a hosted VM, then `scripts/test:cameraagent-arm64-ci` verifies the
equivalent capabilities and constrained-container behavior on native hardware.

The campaign additionally proves the state preflight, the operator-confirmed CameraAgent-only reset, and the
reset-then-reinstall convergence against a real image and a real product root.

The disposable installer campaign uses an image on the baseline contract and a synthetic next
build. It verifies the candidate transition, predecessor recovery after a failed startup, and
rollback. It checks backup restore and reinstallation against the recorded instance, including
preservation of the live owner settings. Supply the exact production catalog bundle through
`HVO_PRODUCTION_CATALOG_BUNDLE`.

Final releases are cut by `.github/workflows/release.yml` ([releases.md](releases.md)), and integration pre-releases
by `.github/workflows/prerelease.yml` ([prereleases.md](prereleases.md)). The key-signed design, its independent
installer and catalog trains and its bootstrap script were retired by the owner on 2026-10-16 and removed (#1310).
