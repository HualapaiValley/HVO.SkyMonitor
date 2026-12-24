# CameraAgent stock Silo runtime

This runbook covers the stock Silo runtime required by new standalone CameraAgent installations (#1966). The
[CameraAgent Silo storage and cutover contract](../planning/cameraagent-silo-cutover.md) defines the layout. The
installer provisions, binds and verifies the store and holds capture paused until it is authorized. CameraAgent
checks the installed bucket marker and writer fence before using the scoped credential.

The first Silo release uses the centered profile and launches only under the launch hold of contract section 9. Use
this runtime for qualification and disposable installs until then.

## Supported topology

- Each instance has one CameraAgent container and one stock Silo container in one Compose project, on one Linux host
  and Docker daemon, amd64 or ARM64 (Raspberry Pi 5 class).
- The Silo data root is `<product-root>/cameraagents/<instance>/silo`, beside the CameraAgent state root `state/`. It
  must be on local ext4. NFS, overlay and other filesystems are refused before anything is created.
- Silo listens on the instance's Compose network `silo` (`hvo-skymonitor-<instance>_silo`), which is
  `internal: true` and labelled with the instance. The instance's CameraAgent connects at `http://hvo-silo:9000`.
  Silo publishes no host port and its console is off.
- **Trusted host.** Processes on the host itself can still reach the instance's bridge address, which needs no
  published port. The instance boundary is between containers and against published ports, not against the host's own
  users and processes.
- The Silo container runs as the instance's runtime user with a read-only root filesystem, no capabilities and
  `no-new-privileges`, with 1 CPU, 1 GiB and 256 PIDs.

## Pinned image, release record and distribution

| Item | Value |
| --- | --- |
| Image | `docker.io/pgsty/silo@sha256:c20d112390b9a9ce8c11b8af95ad35bcaa62f4759663c09c936cd8d2b511f329` (multi-platform index) |
| Release | [RELEASE.2026-11-12T00-00-00Z source](https://github.com/pgsty/silo/tree/RELEASE.2026-11-12T00-00-00Z), revision `44e848fedf8cec3d8c0da4b1aa8422390a2b7a8b` |
| linux/amd64 | manifest `sha256:6f48a60830eb101e19f955124914554d73c4a4721396d3d13d61634e1396eadf`, config `sha256:f8cec3d6c63585d664c035acecfacb92dc974ab70c1f57a528d5baa3c224e082` |
| linux/arm64 | manifest `sha256:dad2a4bc279f9095d9835398dda266abd4f2f7486d0cb66a071951f1e4a6791d`, config `sha256:66e09caa8c3e0e834de2202d9a4c45a9a0608f63ab2061a8f3953ae23fc135e7` |
| License | AGPL-3.0-or-later (`org.opencontainers.image.licenses`); text, NOTICE and CREDITS in the image at `/licenses` |

- **One pin.** The installer and the release tool share one pin, so they cannot name different images. Changing it is a
  new installer release, which first qualifies the new image with `scripts/qualify:silo-runtime`.
- **Release record.** `release.json` names the image under `images.silo`: repository, tag, index digest, reference,
  each platform's manifest and config digests, source revision, licence, source URL and `"supplier": "upstream"`.
  Installation from a release requires the exact Silo record pinned by this installer.
- **Accepted image.** The image must be this daemon's own platform child of the pin. Docker's classic store names it by
  its config digest, which fixes the platform. The containerd store names a loaded single-platform image by its
  platform manifest digest, and a pulled one by the pinned index. Only `docker image inspect --platform linux/<arch>`
  resolves the index's child for this platform, which needs Docker Engine 28 or later. A cached image of another
  platform, a foreign child of the same index included, is not the pinned image and never suppresses a staged archive.
  The OS, architecture and the release, revision and licence labels must also match. The Compose model runs the
  verified local image with an explicit `platform`.
- **Running image.** A container created from the shared index reports the index as its image whichever child it runs.
  Every verification therefore checks the manifest the container actually runs (its `ImageManifestDescriptor`, under
  the containerd store) or its config ID (classic store). Any representation of the same pin passes, so a same-pin
  replacement verifies. A foreign child does not.
- **Distribution.** The HVO release carries the image metadata. Docker Hub supplies the unmodified upstream Silo
  image by digest. The image carries AGPL-3.0-or-later Silo and Red Hat UBI content with its licence, notice and
  credits. Attaching the image to a release would make HVO a distributor of that object code and require it to offer
  the corresponding source and pass on the UBI terms, obligations HVO avoids by having Docker Hub supply the image.
  The CameraAgent service communicates with Silo over S3, so CameraAgent remains a separate work for licensing purposes.

### Who provisions and verifies the image

| Situation | Who provides the image | Who verifies it, and how |
| --- | --- | --- |
| Clean install, online | The installer reuses a matching local image or pulls the pinned index digest for the daemon's platform. | The installer checks the image ID, OS, architecture and labels before naming it in configuration. |
| Clean install, offline | The operator makes the pinned image available on the daemon or stages a `docker save` archive. | The installer verifies any staged archive before loading it and checks the resolved local image. |
| Resume of an interrupted install | The installer reuses the pinned image if present. It can resolve the image again with the original install inputs. | The installer repeats the image and container shape checks before bootstrap. |
| Re-run of a completed install | Uses the running Silo image. | The installer checks the image, network, store, binding, listeners, headroom and configured archive. |
| `silo-verify` | Uses the running Silo image. | The installer verifies the running platform child against the pin. |
| Stock image replacement | The operator, from the same pin. | The operator's replacement check (below) and `silo-verify`. |
| Uninstall and purge | The image stays in Docker. | Nothing to verify. Remove it with `docker image rm` when no instance uses it. |

## Install

```bash
hvo-sky-install cameraagent install --friendly-name "North Camera" \
  --catalog-bundle /path/to/catalog.bundle --release /path/to/release   # or --image-ref for an image-only install
```

New installations require Silo through the command line, answers files, and the interactive wizard. Omit the layout
or use `--storage-layout silo` on the command line and `Silo` for `storageLayout` in an answers file. The installer
refuses the retired `filesystem` layout. The wizard keeps `--silo-image-archive` and the optional archive settings
in the answers it checks and saves. Supply these options when starting the wizard.

Before anything is created, the installer refuses an install in any of the following cases.

- The selected instance already has a retained filesystem-layout installation. Use a fresh instance for Silo.
- A completed Silo installation is given changed installation inputs. A re-run with matching inputs verifies the
  existing runtime. An interrupted install requires matching inputs to resume.
- The request selects `--replay-profile local-runner`. Silo uses `in-process` replay.
- A fresh install's Silo data root already exists or would be on a filesystem other than local ext4.
- The Silo data-root filesystem lacks the required headroom.
- The supplied release lacks the exact Silo image record or a staged Silo image archive fails verification for the
  daemon's architecture.
- `--no-download` is set and the daemon lacks the pinned Silo image and the operator has supplied no staged Silo
  image archive.
- The optional archive store fails its admission probe.

The CameraAgent image must declare `io.hvo.skymonitor.first-boot-contract=cameraagent-first-boot-pause-v1`.
The installer checks a local or newly imported release image before claiming the instance. It checks an image
that only becomes available during the image phase before writing the service configuration or starting CameraAgent.

- **Online.** The installer reuses a matching local image, loads a verified staged archive if one is supplied, or
  pulls the pinned image by index digest for the daemon's platform.
- **Offline.** On a connected host that uses Docker's containerd image store (the default for new Docker Engine 29
  installs; `docker info` shows `driver-type io.containerd.snapshotter.v1`), save the pinned reference for the target's
  platform:

  ```bash
  docker pull --platform linux/arm64 docker.io/pgsty/silo@sha256:c20d112390b9a9ce8c11b8af95ad35bcaa62f4759663c09c936cd8d2b511f329
  docker save --platform linux/arm64 -o silo-arm64.tar \
    docker.io/pgsty/silo@sha256:c20d112390b9a9ce8c11b8af95ad35bcaa62f4759663c09c936cd8d2b511f329
  ```

  Carry the archive across. Install with `--silo-image-archive /path/to/silo-arm64.tar` and, for a fully offline host,
  `--no-download`. Before anything is loaded, the installer checks the following:
  - every blob hashes to its name;
  - the index names the pinned platform manifest exactly once, plus only provenance attestations of it;
  - the image carries no name other than `pgsty/silo:RELEASE.2026-11-12T00-00-00Z`;
  - `manifest.json`, which the classic store loads, names the pinned config and layers;
  - the config is the pinned release for the target's OS and architecture;
  - the archive holds no unused blob.

  A save from Docker's classic store regenerates the manifest, so it cannot match the pin and is refused. Saving the
  release tag instead of the digest is accepted.

  The installer reads the staged archive once, without following a symbolic link, into a private copy in `TMPDIR`.
  The copy is owner-only and unlinked at once. It verifies that copy and loads it through its own handle
  (`/proc/<pid>/fd/<n>`), so Docker loads exactly the verified bytes even if the staged path is replaced or rewritten
  in the meantime. `TMPDIR` needs free space for one archive (about 60 MB). Nothing remains after the install or a
  crash.
- **Headroom (G2).** The data-root filesystem must keep free the larger of 10 GiB and 5% of its size. 10 GiB holds
  the contract's proposed two-hour spool bound (9.08 GB, section 10.3) beside the store. The installer requires this
  reserve for installation and first resume. `silo-verify` reports lower headroom as `not-ready`. The
  [local retention settings](#local-tier-retention) describe the separate reclaim budget.

Before CameraAgent first starts, the installer does the following, in order:

1. Starts only the Silo service and waits for it to report healthy. It then checks the container: the pinned image,
   no published port, only the internal network, read-only root, non-root user, console off, `MINIO_FS_OSYNC=on`,
   and this data root. It refuses when another container mounts the data root, by the check `silo-verify` makes
   (below).
2. On an empty store, creates the versioned bucket `hvo-<instance>` and a server-generated writer access key. The key
   is limited to that bucket: object reads and writes and exact-version deletes. It has no bucket or admin rights and
   no write or delete under `meta/`. A store that already holds a bucket is refused.
3. Creates `meta/instance.v1.json` (the instance marker) and `meta/fence.json` (writer generation 1 and its key ID)
   create-only (`If-None-Match: *`), using the root credential. It reads each back as the writer by exact version
   and SHA-256.
4. Runs CameraAgent once in its initialize-only mode, with no web host, camera or capture loop. This creates the
   capture journal, whose schema transaction writes the installer's first-boot pause. The installer then reads the
   database itself and proves the pause is durable.

The installer then starts CameraAgent and completes owner bootstrap. It verifies the store, binding, listeners, network,
headroom and optional archive again, and confirms that CameraAgent reports the first-boot pause still in force.

### Resume and re-run

- **Resume.** Resume an interrupted install with `--resume`, the original instance ID and the same installation
  inputs, including `--silo-image-archive` and archive options. A fresh bootstrap first proves that the store holds no
  bucket and no access key. Only then does it write an owner-only, durable bootstrap intent naming the instance,
  store, bucket and data root. A store that was not empty therefore never becomes adoptable. It writes one durable
  record of the writer credential before either CameraAgent setting file, and reuses the exact marker and fence bytes.
  - If the bucket or writer key was created but its acknowledgement was lost, resume reads the store's
    machine-readable `mcli --json` answers whole and judges them in the installer, not with a shell pattern:
    - every bucket row must be this instance's bucket, and it must hold no object version;
    - no temporary key may exist, and no key may inherit its parent's policy;
    - every access key must be an earlier writer: the shape Silo generates, the root user as parent, the writer's name
      and description, and exactly the writer's least-privilege policy (compared as sets, since Silo reorders
      actions).
    Only then does it adopt the bucket, enable its versioning if needed, remove those earlier keys (whose secret was
    never recorded) and create the writer again. The changing step acts only while the store still has the same bucket,
    object and versioning answers and the same keys. Anything else, including an answer it cannot read whole, is
    refused with nothing changed.
  - A resume after the binding already completed writes the marker and fence create-only again. It accepts them only
    as the exact recorded bytes.
  - If the run stopped between the two setting files, resume writes them again from the record.
  - An intent for another instance or data root, a setting file without a record or differing from it, or a store
    holding anything else is refused before the store is touched.
- **Re-run of a completed install.** Matching installation inputs cause a read-only check of the containers, store,
  binding, listeners, network, headroom and configured archive. The installer reports unchanged plan items after verification.
  A request with changed installation inputs is refused. The [verification command](#verify-readiness-health-and-capacity)
  also reports first-boot pause status. Use `cameraagent upgrade` for compatible CameraAgent image changes.

## Optional archive configuration

An instance may use one independent archive. The installer offers a read-only admission probe. Archive setup and
CameraAgent verification are explicit maintenance steps after the source bucket exists.

```bash
  --silo-archive-endpoint https://archive.example:9443 --silo-archive-bucket hvo-archive \
  --silo-archive-ca-file /path/to/archive-ca.pem --silo-archive-credential-file /path/to/archive-credential
```

- Supply all four options together. Use an HTTPS origin with a host and optional port.
- The server's certificate must be valid now, name the endpoint's host, allow TLS server authentication, and chain to
  the given PEM authority alone. System trust, proxies and redirects are not used.
- The credential file is owner-only (mode 0600 or 0400) and holds the access key ID and the secret on two lines.
- The probe is one AWS Signature Version 4 `GET /<bucket>?versioning=`, with a 10-second budget. The bucket must be
  versioned.
- Install refuses unless the archive is verified. The installer keeps owner-only copies of the authority and
  credential under `config/silo-archive/`. The manifest records the endpoint, bucket, authority SHA-256, access key ID
  and the server certificate SHA-256 seen at install, never the secret. The installer also supplies the public CA to the
  stock Silo process through its read-only certificate directory, so a restart retains archive trust.
- `silo-verify` probes again and reports the archive's state and a fixed reason; it never prints server text.

| State | Reasons | Readiness |
| --- | --- | --- |
| verified | `archive-verified` | ready |
| temporarily unavailable | `archive-unreachable`, `archive-timeout`, `archive-server-error` | degraded: local capture is unaffected |
| refused | `archive-tls-untrusted`, `archive-tls-failed`, `archive-credential-refused`, `archive-bucket-missing`, `archive-versioning-not-enabled`, `archive-unexpected-response`, `archive-authority-changed`, `archive-credential-changed` | not ready |

### Provision one-way replication

Use the same pinned November 12, 2026 stock image for both Silo servers and use `mc` from that image. The archive
has a separate Silo deployment identity, failure domain, ext4 data root and credentials. Run both stores with
`MINIO_FS_OSYNC=on`. Give the source Silo an outbound route to the archive's HTTPS name. On installer-managed
stock Silo, the archive CA comes from `config/silo-root/certs/CAs/archive.pem` and is visible only to Silo and the
runtime account. For an installed source on an internal Docker network, one option is an
operator-managed TCP relay bound to the private bridge gateway. Resolve the archive's canonical name to that
gateway inside the source Silo, forward only to the archive, and pass TLS through. CameraAgent separately needs
direct HTTPS access to the same archive. Its leaf certificate must match the configured name or IP in its
subject alternative names, carry the TLS Server Authentication extended key usage, and chain to the configured
archive CA. Keep the local Silo listener private.

On the maintenance system, set `MC_HOST_source`, `MC_HOST_archive`, `MC_HOST_replica` and `MC_HOST_reader` using
protected service credentials. Use three distinct identities at the archive. Give the stock clients the
archive CA, for example through `SSL_CERT_FILE` on a private maintenance session. Create an empty dedicated archive
bucket with `mc mb --with-lock` and two dedicated enabled archive users with no group memberships or attached
policies. Use the archive administrator for object holds and exact version expiry. Export the source bucket and
binding from the installed Silo record. Allocate a permanent archive store ID of the form
`silo-archive-<32 lowercase hexadecimal UUID digits>` and retain it when the endpoint moves.

```bash
./scripts/silo:archive enable --source-bucket "$source_bucket" --archive-bucket "$archive_bucket" \
  --store-id "$archive_store_id" --binding "$source_binding_id"
./scripts/silo:archive verify-enabled --source-bucket "$source_bucket" --archive-bucket "$archive_bucket" \
  --store-id "$archive_store_id" --binding "$source_binding_id"
```

The setup checks the server pairing and versioning, writes the archive binding marker on the empty bucket, and
installs bucket-scoped stock Silo policies. The replication user can receive replicas and tags. Explicit denies
exclude delete markers, exact version deletes, replicated deletes, lifecycle changes, holds, and retention
changes. Archive binding, expiry evidence and generation witnesses are writable only by archive administration. CameraAgent uses the
separate reader user. The tool verifies the rule, target, and credential scope after setup and on rerun. Rule
readback must show asynchronous one-way existing-object replication, both delete options disabled, replica
metadata modification sync disabled, and proxy reads disabled.

### Activate CameraAgent verification

Configure `CameraAgent:SiloArchive` with the following keys. On an installed instance the existing KeyPerFile
mount accepts these as owner-only files named `CameraAgent__SiloArchive__<Key>`. Apply the settings before starting
the app. Use the same values as the verified archive binding and the dedicated read credential.

| Key | Value |
| --- | --- |
| `StoreId`, `Bucket`, `SourceBindingId` | The qualified archive store and original source binding |
| `Endpoint`, `AuthorityPem` | The HTTPS origin and PEM CA content |
| `AccessKey`, `SecretKey` | The scoped archive reader |
| `ReplicationEnabled` | `true` after successful rule readback, `false` for archive-only reads |
| `ReadScratchRoot` | Optional absolute writable physical directory for checked downloads. Defaults to CameraAgent's raw state directory. |
| `MaximumReadBytes` | Optional limit on a single checked download and on total scratch space reserved by concurrent checked downloads. Defaults to 512 MiB and can be set up to 5 GiB. |

CameraAgent can serve up to eight checked archive downloads concurrently. Each
response is verified against the receipt's exact version, SHA-256, and length
before the payload is sent, and exposes the version in `X-HVO-Object-Version-Id`.
The archive connection and its successful bucket profile check are shared
across requests. CameraAgent refreshes the check after 30 seconds, when the
archive configuration changes, or after a read failure indicating loss of
trust in the profile.

CameraAgent publishes and opens local captures independently of the archive. The verifier reads the archived
publication journal entry, manifest, payloads and dependencies by exact version, computes lengths and SHA-256
from returned bytes, then appends copy receipts to the instance journal. Stock Silo preserves the source
version ID on this qualified pairing. A current object, ETag, replication status, or replica arriving ahead of
one of its required reopen dependencies cannot prove a copy. The manifest, required members and required
reopen dependencies need exact copy proof or an authorized policy-expiry disposition. Local last-copy
expiry counts after the archive has verified the journal prefix through its settlement. A partial-expiry
receipt preserves verified surviving copies and records the expired roles. The worker continues to recheck
any surviving manifest or required copy after restart. Optional members and compute inputs have their own
availability.
When a late copy verifies, the publication lookup adopts a new receipt after its journal version joins the
verified prefix. Previously issued receipt identities remain valid for the evidence they record. The verifier
confirms the receipt segment and rechecks the required closure at the archive before reporting the publication
reachable. The worker backs off while a replacement receipt awaits prefix coverage. Local SQLite keeps the
retry and receipt index. The archive prefix check includes journal segments
and any referenced checkpoints.

### Inspect, disable and restore

Use the instance lifecycle token in `X-HVO-Installation-Token` for these routes under
`/api/internal/deployment/lifecycle/silo/archive`.

| Method and route | Result |
| --- | --- |
| `GET` | Archive state, qualified store ID and bucket, backlog count, age and logical bytes, latest receipt, and the verified cutoff across the contiguous publication history |
| `GET /publication?groupId=<id>&revisionId=<revision>` | Status and exact receipt identity for that publication |
| `POST /read` | Verified bytes for one artifact, with `X-HVO-Content-Sha256`. Send `receipt` from the publication response, `artifactId` and `artifactRevision`. |

`disabled` means verification of new work is off. `pending` means a local publication still needs archive proof.
`reachable` means the archive answered and the discovered backlog verified. `blocked` covers failed
authentication, outages, and copies that remain pending through bounded retries, including a capped target.
`failed` means the evidence or configuration was refused. Backlog bytes include known referenced logical bytes
and can count shared data more than once. The cutoff advances across expiry only after the manifest and
each required member and reopen dependency have either verified or been authoritatively settled. It waits
at any unsettled gap. A settled publication transitions to `policy-expired` only when no verified surviving
copies remain. It keeps any historical receipt. If an optional member still has a verified copy after the
manifest and all required roles expire, the publication stays `reachable`. Its partial-expiry receipt records
the surviving copies, the expired roles, and `ManifestState: "policy-expired"`.
Each receipt reports its verification time. Retain exact receipt identities and digests with
recovery records for selected restores.

### Local operator workflow

Sign in as this CameraAgent's site owner. **Operations** shows local publication,
display and storage admission separately from archive verification. Open
**Storage & retention** to see the installed storage profile, physical headroom,
reserves, raw and publication staging, restore-cache use, retention reason and
alarms. The archive row shows whether replication is disabled, waiting on proof,
reachable, or blocked, with the backlog and contiguous verification cutoff when
available. Backlog bytes are logical estimates. A reachable archive and an
empty backlog do not establish backup or recovery readiness.

For a local-only installation, omit `CameraAgent:SiloArchive`. Confirm **Local-only
Silo** and **Disabled** archive verification. Start with expiry held. The Archive
gallery is empty until the first capture is published. In **Storage & retention
→ Retention policy**, inspect the policy document and active exact-version pins.
Paste a proposed policy, select **Simulate disk pressure** if needed, then run
**Dry run**. Review the totals and exact version decisions before applying the
previewed policy. Adding or releasing a pin invalidates the preview. Use the
artifact ID and revision or the manifest group ID and revision from capture
detail. Both identify roles owned by this instance.

The same owner controls are available under `/api/v1/operations/silo`. Retention
preview and dry-run are non-destructive policy simulations under
`OperationsReadV1`, available to Read API keys and Viewer browser sessions.
Restore planning returns exact restore target locators, so
`POST /api/v1/operations/silo/restore/plan` uses `OperationsMutateV1` along
with restore batch and file requests. Use a Write (`ReadWrite`) API key or an Admin
or local site-owner browser session for the restore workflow. Read API keys and
Viewer browser sessions receive HTTP 403 for restore planning. Browser requests
under the mutation policy require antiforgery validation. Keep keys out of URLs
and logs.

| Method and route | Result |
| --- | --- |
| `GET /status` | Local readiness, physical capacity and reserves, staging and cache use, archive verification, and bounded alarm codes |
| `GET /retention?afterPin=<cursor>` | Current policy and one page of active exact-version pins |
| `POST /retention/preview` | Evaluate the proposed `policy` with `asOfUtc` and `underPressure`, without installing it. Each candidate includes a nullable `skipReason` |
| `GET /retention/dry-run` | Evaluate the installed policy at the requested time and pressure scenario. Returns the same candidate fields as preview |
| `PUT /retention/policy`, `PUT /retention/pin` | Journal a policy or update an exact-version pin |
| `POST /restore/plan`, `/restore/batch`, `/restore/file` | Plan, verify or read a bounded selection through the same restore contract below |

Keep the dry-run timestamp fixed when comparing policies. `within-policy` means
the version is not due. `held-reference` covers holds, shared retained references,
leases, staging and unsettled authority. `verify-survivor` requires the worker to
prove and protect an archive copy before local eviction.
`last-copy-policy-or-survivor-required` needs explicit expiry authorization or a
protected survivor. `expire-role` proposes permanent role expiry.
`confirmed-abandoned` describes an unreferenced exact version. These forecasts
do not authorize a deletion. The sweep rechecks holds, authority, protection and
physical reclaim budget before acting. The dry run can show eligibility while
the policy's expiry hold is on.

`skipReason` is `null` when the preview has no skip reason for the exact version.
For `held-reference`, possible values are `catalog-authority-incomplete`,
`reference-count`, `time-lapse-hold`, `missing-role-or-publication-time`,
`staged-publication`, `read-lease`, `delete-in-progress`, `pin`, `metadata-hold`,
and `runtime-hold`. For `within-policy`, the values are `role-without-rule`,
`future-publication`, `younger-than-maximum-age`, `pressure-not-active`, and
`no-expiry-trigger`. The `last-copy-policy-or-survivor-required` decision uses
`last-copy`.

For capacity triage, measure actual allocated growth over representative day,
twilight and night windows. Divide free bytes above the installer, catalog,
cleanup and in-flight reserves by measured net allocated bytes per hour.
Account separately for the Silo and State filesystems when they differ. Size
staging and restore-cache limits for the real cadence and expected outage or
restore window. Use the smaller usable margin. Avoid treating logical expiry
bytes as free space. If storage admission pauses, check the physical margin,
staging fill and reclaim alarms before changing retention. If reclamation is
waiting, check for actual free-space recovery or trash drain. Follow the Silo
lifecycle procedure for any restart and leave manually managed bucket contents
alone. During an archive outage, check target capacity, TLS, credentials and
replication on the qualified pairing while local publication and display
continue where their own requirements are met.

In Archive, open a capture and select **Inspect capture revisions**. The existing
preview and revision navigation is preserved. The Silo inspection lists exact
published groups and revision identities and the available roles, including
raw. A centered view can also be inspected by its selected base and revision.
Local and archived describe a transfer source. Temporarily unavailable means
the source could not be checked. Expired means a policy disposition exists,
and missing means an expected version could not be found. An archived delayed
copy can require retrieval before a transfer is possible.

Review the estimated online bytes before selecting **Restore this page**.
Progress counts checked objects and verified logical bytes. A partial result
keeps the page available for retry and reports each unavailable input. Cancel
to interrupt the current restore. Already verified cache entries can be reused
when retrying the same selection. A completed batch can move to the next page
using its cursor. A changed selection requires a fresh inspection.

For incident recovery, leave capture paused or fenced while you check writer
binding, exact local history and surviving backup evidence. Use `silo-verify`
and the instance recovery procedure for the installed release. A selected
restore populates a bounded cache for inspection and reuse. Instance recovery
requires a verified backup and generation witnesses. The
[cutover recovery contract](../planning/cameraagent-silo-cutover.md#75-recovery) defines the recovery cutoffs.
The archive cutoff here measures replication verification. Read admission,
authority and complete-publication cutoffs from recovery evidence when available
in the installed release (#1972). After recovery, verify local publication and
display, physical reserves and any archive gap before resuming capture.

### Preserve a refused Silo database

Treat “fresh install required” for Silo, a binding mismatch or an ambiguous catalog
recovery set as a stop condition. A failure may surface during readiness, reconciliation,
offline catalog rebuild or archive work. Check the underlying diagnostic and the affected
store. Even a previously working version 1 file can contain unrelated tables, views,
indexes or triggers that an earlier build overlooked. A name such as `sqliteXforeign`
is a user object. SQLite's own implicit indexes and supported statistics tables are valid.
Rebuild and interrupted replacement require the same proof of ownership as startup.

The local worker can report `silo-binding-refused` during readiness or
`silo-reconciliation-refused` during recovery. The archive worker can report
`failed` with `archive-configuration-or-evidence-invalid`. These codes also cover
other faults. Confirm the store name and reported format before drawing conclusions.
“Unversioned schema objects” means the database is populated without Silo's version
markers. “A drifted schema” means an object is extra, missing or changed. Neither
diagnosis grants permission to remove data.

1. Keep capture fenced. Stop retries and arrange a consistent offline snapshot with the
   instance administrator. If writers are still active, coordinate a storage snapshot
   before shutdown can checkpoint SQLite. Do not open originals in SQLite, retry with an
   older binary, delete an index, move a sidecar, run repair or reinstall over the state.
2. Preserve the entire instance state and its matching storage, backup and witness
   evidence. Keep the names and relative paths under `raw/.silo/`, including
   `publication-state.db`, `catalog-index.db`, each archive work database,
   `.building`, `.replacement`, `.retired`, inspection files and all `-wal`, `-shm`
   and `-journal` files. A live-name WAL or journal can still belong to a retired main.
   Record the diagnostic, release, binding, generation, file list, lengths and checksums.
   Verify an independent copy and retain an untouched copy before examining any files.
3. Have the instance administrator verify a coherent same-instance backup, journal
   prefix, generation witnesses and recovery cutoffs on separate working copies. Use the
   [instance recovery procedure](../planning/cameraagent-silo-cutover.md#75-recovery)
   with a separate clean destination. Never reconstruct writer state from the catalog
   or copy one database over another. A fresh installation requires an empty destination.
   If ownership or a recovery cutoff cannot be established, leave capture fenced and
   escalate with the diagnostic and inventory. Retain the originals for manual recovery.
4. Verify binding, the exact writer head and publication history, local display, archive
   gap and available space on the recovered instance before resuming capture.

### Restore through the instance cache

Use the instance lifecycle token in `X-HVO-Installation-Token` on these POST routes under
`/api/internal/deployment/lifecycle/silo/restore`.

| Route | Request and result |
| --- | --- |
| `/plan` | Send a `selection` containing a `captureId`, an `artifactId` with an optional `revisionId`, a stack `baseId` and `revisionId`, a `fromUtc` and exclusive `toUtc`, or an `observingDate`. UTC ranges can be up to seven days. An observing date uses the deployed sunrise calendar. |
| `/batch` | Send the same request with `cursor` set to the plan's `page`, plus its `selectionSha256` and `availabilitySha256`. The response lists the exact verified objects and any inputs that became unavailable. |
| `/file` | Send one planned `input` and its `bytes`. The response streams the checked file with `X-HVO-Content-Sha256`. |

Plans list the exact required roles, source tiers and versions, and expected byte counts before downloading
payloads. Set `purpose` to `Display` for the reopen set, `Reprocess` for the compute set, or `All` for both.
An optional `roles` array selects publication members by role name. Associated sidecars and required
dependencies are included. `transfer-ready` means exact-version metadata permits a transfer. The batch
verifies the actual bytes. A delayed tier reports `retrieval-required`.

Keep the current request and its `page` cursor to retry an interrupted or incomplete batch. A complete
batch supplies `next` when the frozen selection has more pages. Save that cursor before advancing so a
client can resume after a CameraAgent restart. If the selection digest changes, preview that page again.
A complete batch means its required objects verified. Read a file through `/file` to keep that file pinned
while consuming it. Later batches can evict an earlier file and a later read checks it again.

The cache lives in the instance State directory at `.silo/restore-cache`. Set
`CameraAgent:Silo:RestoreCacheMaximumBytes` (default 1 GiB) and
`CameraAgent:Silo:RestoreCacheMaximumAgeMinutes` (default 60) in the installed settings. Transfers reserve
space through the Silo disk budget and lease the exact versions they read. The cache also serves exact
time-lapse inputs and archive fallback for historical artifact reads.

### Archive verification and receipt reads

The worker uses at most four publication attempts per pass and a 45-second deadline per attempt. Retry starts
at two seconds and caps at 16 seconds for missing replicas. Other failures can back off to about four minutes.
A verified publication becomes due for a repeat
check after one day. Restore reads are serialized and use one bounded scratch file. Use a scratch filesystem with
headroom for the configured limit. When connectivity, credentials or headroom recover, the worker rechecks the same versions.
After the archive passes its profile check, an exact-version miss can trigger a bounded HEAD on the local source.
Stock Silo uses that request to requeue failed replication. The worker still requires an exact archive GET and
digest match before accepting a copy. Silo also retries asynchronous replication through its default scanner.
Check archive capacity and the source's replication
target separately, then use the stock resync command only for an authorized catch-up. Resync can re-transfer
previously expired versions, so archive disposition remains authoritative for the exact version.

To disable new replication, use `scripts/silo:archive disable` with the same arguments and verify with
`verify-disabled`. Set `ReplicationEnabled=false` and keep the reader settings. A replacement CameraAgent can
use those reader settings with replication disabled and the retained receipt identity. It reads the archive
directly after complete source loss, rechecks the receipt and manifest, and streams the selected artifact
only after its exact byte length and digest verify. This selected restore path is separate from backup and
instance recovery.

### Archive retention and expiry

Source delete markers suppress the source's current object. An explicit source version deletion removes that
version at the source. Both operations leave an already verified archive version intact under the installed
rule. Treat source lifecycle results as source-only. The pinned release has separate lifecycle actions for
current versions, noncurrent versions and delete markers. The qualified archive uses no bucket lifecycle
rules. It keeps journal, checkpoint, manifest and disposition metadata; payload expiry uses exact versions
under the archive owner's independent policy.

Each copy receipt records archive custody, the exact-version retention policy, and observed Object Lock
protection. An archive administrator can qualify protection with an exact-version legal hold. Archive expiry
must wait for applicable holds and all references to a shared payload. After that review, use the archive
administrator's protected alias to run the explicit expiry operation:

```bash
./scripts/silo:archive expire --archive-bucket "$archive_bucket" --store-id "$archive_store_id" \
  --binding "$source_binding_id" --key "$payload_key" --version-id "$version_id"
```

The tool records an immutable intent before deleting the exact version, and a completion entry after it
confirms absence. A rerun completes an interrupted operation. A selected read returns `policy-expired` for that
version after completion. An absent version without completed disposition is missing. A newer version of the
same key has its own custody, and a late arrival of the exact expired version remains expired until the archive
administrator resolves it under the policy. Keep instance backups on their existing schedule.

### Local tier retention

New installations start with expiry held. Use the authenticated lifecycle routes under
`/api/internal/deployment/lifecycle/silo/retention` to inspect and control Silo retention.

| Request | Parameters or body |
| --- | --- |
| `GET /` | Current policy and a page of active pins. Pass the returned `nextPin` as `afterPin` to continue. |
| `POST /preview` | Supply `policy`, `asOfUtc` and `underPressure` to preview a proposed policy. |
| `GET /dry-run` | Supply `asOfUtc` and `underPressure`. The response identifies physical versions, participating roles, and candidate decisions. |
| `PUT /policy` | Supply `expiryHeld` and `roles`. Each role may specify `maximumAge` as a .NET duration, `expireUnderPressure`, and `allowLastCopyExpiry`. Use a role name for a specific rule or `full`, `display`, or `metadata` for a tier default. |
| `PUT /pin` | Supply `pinId`, `kind` (`member` or `manifest`), `artifactId`, `revision`, `active`, and `reason`. Use the same pin ID with `active: false` to release it. |

For a canary, inspect a dry run at a fixed time while expiry is held. Enable a
role's last-copy expiry only when losing its last usable copy is intentional.
Keep display and manifest policies independent of full-fidelity payloads when
maintaining display history.

| Optional setting | Effect |
| --- | --- |
| `CameraAgent:Silo:DataRoot` | Set this to the Silo data directory as seen by CameraAgent. A read-only mount is sufficient. On Linux, CameraAgent can then measure allocated blocks in `.minio.sys/tmp/.trash` as well as filesystem headroom. When omitted, CameraAgent uses the State filesystem's headroom and has no trash sample. Use that default when State and Silo share a filesystem. |
| `CameraAgent:Silo:ReclaimCaptureHourBytes` | Set this positive byte count from the worst-case physical allocation for one hour of capture at the installed cadence, including derived products. It defaults to half of `MaximumStagedBytes`. It sets the capture-rate allowance in the early pressure band. The pending measured-allocation limit is the smaller of this setting and 5% of Silo filesystem capacity. |

After a resize or data-root change, CameraAgent starts measuring from the new
baseline. A jump in free space or a smaller trash count at that point earns no
reclaim credit. Pending entries can still settle on later physical progress or
an applicable empty-trash sample. When exact allocation is unknown and trash is
observed, CameraAgent keeps the pending count until it observes trash empty.
This prevents a small object's allocated `xl.meta` blocks from being credited
as several drained objects.

The archive reader verifies each survivor's exact version and its non-expiring
legal hold. Optional `CameraAgent:SiloArchive:CustodyAccessKey` and
`CustodySecretKey` credentials can establish that hold. Scope this separate
credential to legal-hold updates on the intended versions. The archive owner
manages subsequent release of the physical legal hold.

### Capture storage profiles

Add `captureProfiles` to the body of `PUT /policy`. Silo journals the policy and
applies it to retained captures as well as new ones. A weekly or date-exception
window ID from the capture's admission evidence takes precedence over its
`Day`, `Twilight`, or `Night` condition. The condition uses retained
acquisition evidence when available. Otherwise CameraAgent uses the geometric
solar altitude at exposure start for the capture's verified deployment-location
version. Day begins at 0°, night includes −12° and below, and twilight lies
between. A capture with no matching evidence uses the global role and tier rules.

Each profile rule selects a role and can narrow it by `mediaType`, `variant`,
or both. The most specific matching rule wins, with a named variant taking
precedence over a media-type-only rule. Unspecified roles use the global rules.
The age begins at the Silo publication's recorded time. A zero age makes the
role eligible as soon as its holds release. A profile rule authorizes expiry
of the last copy, so inspect `GET /dry-run` with `expiryHeld` still enabled
before enabling expiry.

This example keeps JPEG previews for seven days after daytime captures. It
releases full-size and packed presentation copies after their holds settle.
The `centered-archive` rule gives a Storage step's archive selection one hour
of required dependency protection. Use a longer interval if that selection
must remain reopenable longer.

```json
{
  "expiryHeld": true,
  "roles": [],
  "captureProfiles": [
    {
      "name": "daytime",
      "skyConditions": ["Day"],
      "variants": [
        { "role": "raw", "maximumAge": "00:00:00" },
        { "role": "calibrated", "maximumAge": "00:00:00" },
        { "role": "combined", "maximumAge": "00:00:00" },
        { "role": "preview", "maximumAge": "00:00:00" },
        { "role": "annotatedPreview", "maximumAge": "00:00:00" },
        { "role": "preview", "mediaType": "image/jpeg", "maximumAge": "7.00:00:00" },
        { "role": "annotatedPreview", "mediaType": "image/jpeg", "maximumAge": "7.00:00:00" },
        { "role": "centered-view", "maximumAge": "7.00:00:00" },
        { "role": "centered-archive", "maximumAge": "01:00:00" }
      ]
    }
  ]
}
```

Use `"windowIds": ["morning"]` to bind a profile to a configured schedule
window named `morning`. Window IDs and variant names are case-sensitive.
Profile role and media-type matches are case-insensitive.

#### Detection-gated night retention

Set `maximumAgeWithoutDetection` on full-size variant rules in a night or
schedule-window profile. For example, this profile keeps raw, calibrated, and
combined copies for seven days at the regular age. A qualifying negative
scan makes the raw eligible as soon as its holds release and the two derived
copies eligible after 15 minutes.

```json
{
  "expiryHeld": true,
  "roles": [],
  "captureProfiles": [
    {
      "name": "night-detections",
      "skyConditions": ["Night"],
      "variants": [
        { "role": "raw", "maximumAge": "7.00:00:00", "maximumAgeWithoutDetection": "00:00:00" },
        { "role": "calibrated", "maximumAge": "7.00:00:00", "maximumAgeWithoutDetection": "00:15:00" },
        { "role": "combined", "maximumAge": "7.00:00:00", "maximumAgeWithoutDetection": "00:15:00" }
      ]
    }
  ]
}
```

The shorter age requires verified night admission and a completed edge
transient scan with no candidate, after that frame leaves the detector's
rolling history. Every frame used by a candidate, including one later rejected,
preserves the regular age. This covers its recorded source frames and the five-frame
causal and centered evidence window from two captures before the target to two
after it. Pending, skipped, failed, unavailable, or missing scan evidence
also preserves the regular age. Include the shorter rules in the profile that
wins schedule precedence. CameraAgent applies the shorter age only to Silo's
full-size raw, calibrated, and combined payloads. Specify a full-size media type
when selecting a variant by name. Preview and evidence rules use their own ages.

Durable raw admission and all exact-source holds still apply. A detection-gated
raw rule also waits for unfrozen time-lapse jobs that cover the capture. While
automatic time-lapse generation is enabled, early expiry respects the supported
backfill lookback, the longest reporting period and processing allowance, and
the source reader's one-minute predecessor window. The automatic lookback only
limits early expiry. Keep the regular raw age
long enough for the time-lapse and replay history you need. A capture can be
irreversibly expired when those limits and holds release. Review the dry run
before enabling expiry. Silo records early expiry under the selected profile
with the `no-detection` reason.

**Storage & retention** shows the capture profile applied to the latest
durable capture and its timestamp. The daily projection scales up to 24 hours
of sampled local retained payloads to a 24-hour rate, with a one-hour minimum
sample. It can show a rate without a recent raw capture and shows `0 B/day`
when the sample contains no retained local payloads. It counts distinct active local versions and excludes archive copies,
manifests, staging, and filesystem overhead. Recent retention, outages, and
cadence changes affect the estimate.

#### JPEG output in the capture graph

Use the `JpegEncoding` processing step with `durable-local` publication for
each presentation output. This example takes its packed inputs from the
installer graph's `CombinedPreview` and `PresentationMaterializer` nodes.
Add the JPEG node IDs to the Storage node's dependencies if its archive
selection should include them.

```json
[
  {
    "id": "PreviewJpeg",
    "type": "JpegEncoding",
    "order": 82,
    "dependsOn": ["CombinedPreview"],
    "publication": { "persistence": "durable-local" },
    "options": { "sourceRole": "Preview", "outputVariant": "preview-jpeg", "jpegQuality": 85 }
  },
  {
    "id": "AnnotatedPreviewJpeg",
    "type": "JpegEncoding",
    "order": 83,
    "dependsOn": ["PresentationMaterializer"],
    "publication": { "persistence": "durable-local" },
    "options": { "outputVariant": "annotated-preview-jpeg", "jpegQuality": 85 }
  }
]
```

`sourceRole` defaults to `AnnotatedPreview`, and JPEG quality accepts 1–100.
Use `memory-only` for packed intermediates when they are needed only inside
the graph. Keep them durable if an operator must render those exact layers
again from the packed pixels. Raw, calibrated, and combined artifacts retain
their original precision. The centered live view preview has its own JPEG
encoding and retains the quality recorded with the view.

#### Holds and reopening

Every accepted capture first commits its raw bytes and evidence durably. The
initial Silo publication is required even for a zero-age raw rule. Pending lanes,
recent inputs, in-flight centered windows and their actual stack contributors,
replay choices, pending publication, and exact restore leases can extend the
time bytes remain. A shared Silo version remains while any reference needs it.
Archive replication and archive-owner custody apply independently. CameraAgent
records role expiry only after all authoritative copies are proven absent under
the authorized intent. Archive detail identifies settled roles as **Policy
expired**.

With the example policy, a single or stack and each of its published layer
revisions can be reopened for seven days from that revision's publication.
During that period the manifest holds its exact required preview, closed-window
evidence, displayed science, and required layers. A current live revision or
an explicitly saved selection pins that exact revision beyond the age limit.
A later layer revision has its own publication time and hold. Optional science
and the source inputs needed to recompute a view can expire sooner once their
own holds release. Set a longer age or pin exact revisions to keep those
sources. The archive owner must honor applicable holds when expiring copies.

## Credentials

| Credential | Where | Seen by |
| --- | --- | --- |
| Silo root user and password | `config/silo-root/` (0600), mounted read-only at `/run/hvo-silo` | Silo only |
| Writer access key and secret | `config/secrets/CameraAgent__Silo__AccessKey`, `__SecretKey` (0600) | CameraAgent only |
| Read-only installer probe | `config/silo-archive/authority.pem`, `credential` (0600) | Installer |
| Runtime archive reader | Archive KeyPerFile settings (0600) | CameraAgent |
| Archive replication user | Stock source Silo's target configuration | Source Silo |

- No secret is ever on a command line. The installer runs its scripts inside the Silo container through standard
  input. Silo itself generates the writer key.
- The fence names the writer key's ID; the manifest records the ID but never a secret.
- **Root credential lifecycle (limitation).** The installer generates the Silo root user and password once, at
  install. Only the Silo container reads them, through a read-only mount; no CameraAgent setting, manifest or other
  container holds them. This release has no supported way to rotate or replace them. Editing the files and restarting
  Silo is not a qualified procedure. Use the root credential only for the scripts in this runbook.

### Writer key rotation (G3)

**Scope.** This rotates the CameraAgent writer access key within writer generation 1 on a running, installed
instance. It is a supported manual operation, qualified on real installs (four complete rotations, each interrupted
state below, and a stale-fence guard) and by `scripts/qualify:silo-runtime` (`rotation`). The fence keeps its
generation and names the new key; a new writer generation is a takeover (#1972). The root credential is not rotated
(see its limitation above). Run it as the user that installed the instance, with `jq` on the host. Secrets travel only
through files and standard input; none is ever an argument.

```bash
ID='<instance-id>'; P='<product-root>'; HVO=hvo-sky-install
N=${ID//-/}; I=$P/cameraagents/$ID; SILO=hvo-skymonitor-$N-silo; CA=hvo-skymonitor-$N; BUCKET=hvo-$N
SECRETS=$I/config/secrets; set -euo pipefail; umask 077
ROOT_ENV='export MC_HOST_root="http://$(cat /run/hvo-silo/root-user):$(cat /run/hvo-silo/root-password)@127.0.0.1:9000"'
W=$(mktemp -d)   # owner-only working directory; the new secret is in it until step 8
```

1. **Check before.** The instance must verify, and the fence's key must be the one CameraAgent holds.

   ```bash
   $HVO cameraagent silo-verify --instance-id "$ID" --product-root "$P" --json > "$W/before.json"
   jq -e '.readiness != "not-ready"' "$W/before.json" >/dev/null
   OLD=$(jq -r .writerAccessKeyId "$W/before.json")
   ```

2. **Create the new key** with the old key's exact policy. Silo generates it; the secret goes only to `$W/new.json`.

   ```bash
   docker exec -i "$SILO" bash -c "set -euo pipefail; $ROOT_ENV; mcli admin accesskey info root/ '$OLD' --json" |
     jq -e '.policy | select(.Statement | length > 0)' > "$W/policy.json"
   docker exec -i "$SILO" bash -c "set -euo pipefail; umask 077; $ROOT_ENV; f=\$(mktemp); cat > \"\$f\";
     mcli admin accesskey create root/ --policy \"\$f\" --name hvo-writer-g1 --description 'HVO CameraAgent writer generation 1' --json; rm -f \"\$f\"" \
     < "$W/policy.json" > "$W/new.json"
   NEW=$(jq -er .accessKey "$W/new.json")
   ```

3. **Prove the new key reads the marker.**

   ```bash
   jq -r '.accessKey, .secretKey' "$W/new.json" | docker exec -i "$SILO" bash -c "set -euo pipefail; read -r a; read -r s;
     export MC_HOST_w=\"http://\$a:\$s@127.0.0.1:9000\"; mcli stat 'w/$BUCKET/meta/instance.v1.json' >/dev/null && echo new-key-reads-marker"
   ```

4. **Point the fence at the new key** as root, only if the fence is still the version just read (`If-Match` on its
   ETag). A fence that changed in between is refused ("At least one of the pre-conditions you specified did not hold")
   and stays as it was.

   ```bash
   docker exec -i "$SILO" bash -c "set -euo pipefail; $ROOT_ENV; mcli stat 'root/$BUCKET/meta/fence.json' --json" > "$W/fence.json"
   docker exec -i "$SILO" bash -c "set -euo pipefail; $ROOT_ENV; mcli cat 'root/$BUCKET/meta/fence.json'" > "$W/fence.old"
   [[ "$(grep -o "\"writerAccessKeyId\":\"$OLD\"" "$W/fence.old" | wc -l)" == 1 ]]
   sed "s/\"writerAccessKeyId\":\"$OLD\"/\"writerAccessKeyId\":\"$NEW\"/" "$W/fence.old" > "$W/fence.new"
   ETAG=$(jq -er .etag "$W/fence.json")
   docker exec -i "$SILO" bash -c "set -euo pipefail; umask 077; $ROOT_ENV; f=\$(mktemp); cat > \"\$f\";
     mcli put --disable-multipart --checksum SHA256 -H 'If-Match: \"$ETAG\"' \"\$f\" 'root/$BUCKET/meta/fence.json' >/dev/null; rm -f \"\$f\"" \
     < "$W/fence.new"
   ```

5. **Give CameraAgent the new key**, keeping each file's owner and mode, and restart it.

   ```bash
   jq -j .accessKey "$W/new.json" > "$SECRETS/.CameraAgent__Silo__AccessKey.new"
   jq -j .secretKey "$W/new.json" > "$SECRETS/.CameraAgent__Silo__SecretKey.new"
   for name in AccessKey SecretKey; do
     chown --reference="$SECRETS/CameraAgent__Silo__$name" "$SECRETS/.CameraAgent__Silo__$name.new"
     chmod --reference="$SECRETS/CameraAgent__Silo__$name" "$SECRETS/.CameraAgent__Silo__$name.new"
   done
   mv -f "$SECRETS/.CameraAgent__Silo__AccessKey.new" "$SECRETS/CameraAgent__Silo__AccessKey"
   mv -f "$SECRETS/.CameraAgent__Silo__SecretKey.new" "$SECRETS/CameraAgent__Silo__SecretKey"
   docker restart --timeout 30 "$CA" >/dev/null
   for _ in $(seq 1 90); do [[ "$(docker inspect --format '{{.State.Health.Status}}' "$CA")" == healthy ]] && break; sleep 2; done
   ```

6. **Verify.** `silo-verify` reads the fence from the store and requires CameraAgent's key to be the one it names. It
   proves the key from CameraAgent's own network namespace and live settings mount. It requires CameraAgent to be
   healthy and to have started after both key files were published (renamed into place). That proves the running
   process crossed the replacement before the old key is retired.

   ```bash
   $HVO cameraagent silo-verify --instance-id "$ID" --product-root "$P" --json > "$W/after.json"
   jq -e --arg new "$NEW" '.readiness != "not-ready" and .writerAccessKeyId == $new and .writerRotated' "$W/after.json"
   ```

7. **Retire the old key**: disable it, so that it is refused (`InvalidAccessKeyId`) and `accesskey info` no longer
   finds it, then remove it. Until removal, `mcli admin accesskey enable` undoes the disable.

   ```bash
   docker exec -i "$SILO" bash -c "set -euo pipefail; $ROOT_ENV; mcli admin accesskey disable root/ '$OLD' >/dev/null"
   docker exec -i "$SILO" bash -c "$ROOT_ENV; mcli admin accesskey info root/ '$OLD' --json || true" |
     jq -e '.error.cause.error.Code == "XMinioAdminNoSuchAccessKey"'
   docker exec -i "$SILO" bash -c "set -euo pipefail; $ROOT_ENV; mcli admin accesskey rm root/ '$OLD' >/dev/null"
   ```

8. **Remove the working directory**, which holds the new secret: `rm -rf -- "$W"`.

**Interrupted rotation and recovery.** `silo-verify` names every intermediate state with a fixed diagnostic and never
prints a secret.

| Stopped after | `silo-verify` | Recovery |
| --- | --- | --- |
| Step 2 or 3 (new key exists) | Ready on the old key | Continue at step 4, or remove the new key (`mcli admin accesskey rm`) |
| Step 4 (fence names the new key) | Refused, exit 3: "The writer credential CameraAgent holds is not the one the fence names." | Continue at step 5. To abandon, put `$W/fence.old` back with step 4's conditional put against the current ETag; it is then ready on the old key |
| Part of step 5 (one file replaced) | Refused, exit 3: `writer-cannot-read-bucket` | Write both files from `$W/new.json` (step 5) and restart |
| Step 5 before the restart, or a restart before both files were renamed into place | Refused, exit 3: "CameraAgent has not restarted since its Silo writer credential was written" | Restart CameraAgent after both renames (step 5) |
| Step 6 or 7 (old key still enabled) | Ready on the new key | Complete step 7 |
| `$W/new.json` lost before step 5 | As above, by step | Silo never shows a secret again: put the old fence back, remove the new key and start over |

Never disable the old key before step 6 shows the new key ready.

## First boot, device allocation and the first resume

- The instance starts paused under the installer's first-boot pause. The pause holds through restart and owner
  bootstrap. The camera module may initialize, but nothing is admitted and no capture sequence is allocated.
- While that pause is the latest capture command, only `hvo-sky-install cameraagent first-resume --instance-id <id>`
  can resume. An operator resume is refused.
- If an operator pauses later, even a pause that changes nothing, the first resume is refused. The operator who paused
  then decides when to resume.
- Installer lifecycle commands check who owns the current pause before lifting it. Reinstall can act for the preceding
  uninstall while that operation still owns the pause.
- **Device allocation.** The installer maps no camera device. Map the real camera into the candidate only after the
  former owner's container is removed and no process holds the device (`fuser`/`lsof` on the device node). Keep that
  mapping the only one until the handoff ends. Run the first resume only after that.
- `first-resume` requires a completed journal for the installation named by the instance's manifest and result.
  It holds the installer locks through verification and the resume to prevent a concurrent install of the instance.
  An interrupted install is finished by running the same install again.
- `first-resume` verifies the store, binding, listeners, network and data root. It lifts the first-boot pause only while
  that pause is still in force and reports the resulting capture state and version. A previously accepted first resume
  reports `already-resumed` after verification.

## Verify, readiness, health and capacity

- `hvo-sky-install cameraagent silo-verify --instance-id <id> [--json]` changes nothing except a throwaway probe
  container (below). It first correlates the instance's manifest and result. A result of another instance or another
  endpoint is refused before the lifecycle token is read or anything is called. It then checks:
  - the container shape and listeners, and that the data root is this Silo's alone: every mount of every other
    container, running or not, must be proved apart from it, by the rules the stock-image replacement below states.
    Every listed container must be inspected, and only Docker's own answer that one is gone counts as its absence;
  - that the container runs this daemon's own platform child of the pin;
  - that the private network is the instance's, internal, labelled, and holds only this Silo, under its alias
    `hvo-silo`, and this instance's running CameraAgent;
  - that CameraAgent is running now, healthy, on the image the instance records, and consumes this instance's
    settings. That means a read-only bind of `config/secrets` at `/run/hvo-secrets`, with no environment variable
    overriding a Silo setting;
  - that CameraAgent started after its active writer credential pair was published. Publication is the later change
    (rename into place) of the two key files, not a staged file's write time, so the running process read this pair;
  - that the bucket, store, binding, writer-generation and state-contract settings CameraAgent is configured with hold
    exactly the values the manifest records, and that none of them, nor the endpoint, changed after CameraAgent
    started. CameraAgent reads its setting files once, when it starts, so a setting corrected afterwards is refused
    until CameraAgent is restarted;
  - the filesystem and device recorded at install;
  - bucket versioning;
  - that the marker's latest version is the recorded one and binds this instance;
  - that the fence in the store is a writer fence of this instance at its generation, and names the writer key
    CameraAgent holds. While the fence is the install-time version, its bytes must be the recorded ones;
  - the data-root headroom and the optional archive (above);
  - the first-boot pause status.

  The binding is read back as CameraAgent would reach it. The probe is a `docker run --rm` of the verified local Silo
  image joined to CameraAgent's network (`--network container:<id>`) and to its mounts, read-only
  (`--volumes-from <id>:ro`). Before it reads a credential or sends anything, it proves the settings directory and
  files it sees are this instance's own (same device and inode as on the host, no symbolic link). It also proves the
  endpoint file holds exactly this instance's endpoint, byte for byte. Only then does it read the writer credential
  and reach the store, at that expected address. It reports the endpoint, the key ID and the secret's SHA-256, which
  must match this instance's endpoint and recorded credential. It never pulls, runs unprivileged with a read-only root and no
  capabilities, is labelled `io.hvo.skymonitor.component=SiloProbe`, and is sent no credential. A wrong endpoint,
  bucket, store, fence, writer key, network member, image, settings mount or data root, or a stopped, unhealthy or
  stale CameraAgent, is refused (exit 3) with a fixed message.
- **Readiness** (G2) is reported as `readiness` and decides the exit code. The `first-resume` column describes a
  request to lift an active first-boot pause.

  | Readiness | When | `silo-verify` | `first-resume` |
  | --- | --- | --- | --- |
  | `ready` | Every check above passes, headroom is kept and, if configured, the archive verified | exit 0 | proceeds |
  | `degraded` | Only the optional archive is temporarily unavailable; local capture is unaffected | exit 0 | proceeds |
  | `not-ready` | Headroom below the reserve, or the archive answered and was refused | exit 3 | refused; capture stays paused |

  A completed install re-run with the same inputs makes the same checks and refuses when the instance is not
  ready.

  `--json` also reports `headroom` (`availableBytes`, `totalBytes`, `requiredBytes`, `state`), `archive` (`state`,
  `reason`, `certificateMatchesInstall`), `writerAccessKeyId`, `writerRotated` (the fence has changed since install)
  and `fenceVersionId`. The `firstBootPauseInForce` and `firstResumeAccepted` fields report the pause and resume state.
- **Health** uses Silo's `/minio/health/live` in Compose. CameraAgent's `/alive`
  reports process liveness. Its `/health` dependency checks report local Silo
  publication readiness, disk pressure and capture admission. The optional
  archive check can be degraded independently of local publication. A healthy
  process does not imply that capture can continue under disk pressure.
- **Capacity.** CameraAgent checks physical headroom and its staging limits before admitting capture. Silo purges
  `.minio.sys/tmp/.trash` on restart (contract 7.4).

## Durability setting

`MINIO_FS_OSYNC=on` is part of the qualified profile:

- In the pinned release, part data and `xl.meta` are always `fdatasync`ed.
- The commit renames in `RenameData` are made durable before the PUT is acknowledged only when this setting is on. Silo
  then issues `sync(2)` before returning.
- With it on, an acknowledged version is meant to survive power loss on ext4 that honors flush (contract 5.2). That is
  the design, not a measured guarantee. A process crash (SIGKILL) has been qualified. A physical power cut has not been
  measured. Physical host power-loss testing is tracked in #2126.
- `scripts/qualify:silo-runtime` measures the cost (`osync-cost`). `sync(2)` is host-wide, so the cost depends on other
  dirty data on the host. The native ARM64 measurement on physical storage is the relevant one.

### CameraAgent payload and verification limits

- Each object is written in one create-only PUT with a supplied SHA-256. The ceiling is 5 GiB per object. CameraAgent
  does not initiate multipart uploads. The installed writer policy grants no multipart cleanup authority.
- CameraAgent checks length and SHA-256 via exact-version GET. A lost response body reports store unavailability and
  can be retried. A completed read with the wrong bytes reports an integrity failure. A confirmed missing version is
  reported separately.
- Raw ingress syncs the local payload and evidence before it commits admission and the pending Silo publication row.
  Publication advances independently. `CameraAgent:Silo:MaximumStagedBytes` and `MaximumStagedFiles` default to
  2 GiB and 4,096 files. Pending raw admission and the publication spool each enforce those limits. The raw pressure
  fence stops new exposures while pending admissions drain. It leaves operator and installer controls in effect.
  Allow roughly twice the configured staging byte limit at peak while raw admission files and publication-spool copies
  coexist. The local raw pair is reclaimed after P4 and directory synchronization.
- The `silo-storage` health check reports the writer binding, journal-head probe, and publication recovery status. The authorized
  `POST /api/internal/deployment/lifecycle/silo/verify-history` route checks the local admission database, verifies the
  journal through its indexed cutoff, and reads retained roles by exact version. The response reports the cutoff and
  counts for verified, unavailable, expired, damaged and missing roles. Damaged bytes return HTTP 409, missing
  required versions return 410, and temporary unavailability returns 503. Full verification can take time proportional to retained
  history.
- Centered archive receipts bind selected output revisions and their evidence. The Silo catalog verifies those exact
  dependencies before the receipt becomes visible. Current Sky follows the catalog's open live interval during
  publication and recovery.

### #1968 publication measurement

On 2026-11-26, the `MeasureStockSiloDurabilityCost` test in `CameraAgent.IntegrationTests` ran on Linux amd64 on
`hvo-dev-04`, using the pinned stock image, Linux Docker overlay storage and a loopback endpoint. Each setting started
with a fresh bucket and State directory. Each serial sample staged and committed 144 groups with 288 payloads totaling
1,017,004,032 bytes. Each direct-I/O sample transferred 24 objects of 6,996,992 bytes.

| Measurement | Sync off | Sync on | #1964 Pi baseline |
| --- | ---: | ---: | ---: |
| Committed ingest (Mb/s) | 64.04 | 75.82 | 312 |
| PUTs / GETs per 144 commits | 576 / 1,728 | 576 / 1,728 | 720 / 1,440 |
| Commit latency p95 / p99 (ms) | 1,706 / 3,237 | 1,271 / 1,430 | — |
| Direct PUT, one / eight workers (Mb/s) | 1,966 / 7,727 | 1,239 / 1,482 | 1,038 / 1,580 |
| Exact GET + SHA-256, eight workers (Mb/s) | 4,550 | 11,416 | 1,972 direct GET |
| Client CPU time / peak working set | 58.66 s / 421.67 MiB | 47.32 s / 443.76 MiB | — |

The sync-on sample used four PUTs and twelve GETs per group. The group path adds local fsync, serialized journal and
catalog transactions, and independent payload and manifest verification around group commit. Direct sync-on loopback
I/O sustained enough throughput to exceed committed ingest. The higher sync-on committed rate in this single pair is
inconclusive given the host-wide effects of `sync(2)`, the nonmatching topology and the separate #1964 import path.
Comparison with the [#1964 Pi baseline](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1964) remains open for installed workload qualification.

## Silo lifecycle operations

- Use `status` to inspect a Silo instance, `cameraagent silo-verify` to verify it, and
  `cameraagent first-resume` to lift the first-boot pause after verification.
- `cameraagent upgrade` changes the CameraAgent image. The
  [baseline state contract](../hvo-install-contract.md#cameraagent-state-contract-baseline) governs compatibility.
  `cameraagent rollback` starts the retained compatible image on the live state.
- `cameraagent uninstall` pauses and drains a running CameraAgent, then removes both containers and networks with
  `compose down`. It keeps the state root, Silo data root and Docker images. Use `cameraagent reinstall` to start the
  preserved instance. Reinstall resumes capture if uninstall still owns the pause. An operator pause or a first-boot
  pause stays in force.
- After a completed uninstall, `cameraagent purge` requires `--confirm-instance-id` to match `--instance-id` before
  deleting the instance root, including the Silo data root.
- `catalog select` and `catalog rollback` manage the instance's catalog selection.
- Run `cameraagent lifecycle-worker` for Drain and scheduled Restart. Use `cameraagent recover-owner`
  as the recorded runtime account to recover the local owner on an installed instance.
- Use `cameraagent backup` for a sealed cold backup. Recovery activation requires verified writer retirement or the
  archive-backed proof required for confirmed primary loss.

### Seal a backup and retain its receipt

Run as the installed instance's runtime user on the verified local daemon. The app must be running.
`backup --plan` checks the source binding and measures space.

```bash
hvo-sky-install cameraagent backup --instance-id "$ID" --product-root "$P"
```

The command pauses admission, drains work, and stops CameraAgent. It stops stock Silo
and proves process exit and data-root exclusivity to drain any accepted mutations. It then restarts Silo alone
on the same volume, inventories version IDs and delete markers, and reads each listed live version by exact ID
to record its SHA-256. It stops Silo again and backs up the state and cold volume at that cutoff. Capture stays
paused for the full census and copy. The backup includes configuration, credentials,
protected keys, pending work, catalog selection, the admission ledger and the exact Silo journal head. It
includes all exact versions present on the primary. Archive-only payloads remain in their separate custody.
The installer checks runtime readiness and the Silo binding before lifting the backup operation's pause. Settle an
interrupted operation with `backup --resume` or abandon it before publication with `backup --abort`.

Copy the committed `.tar.gz` and companion `.tar.gz.json` off the primary into owner-only storage. Retain the
reported receipt SHA-256 through a separately controlled channel. Both backup files are sensitive because
the archive includes identity and storage credentials. The cutoff reports the last admission and the highest
admitted capture sequence that the sealed State can prove, plus the committed journal position. More recent
admissions must be accounted for separately using surviving State or verified archive evidence.

### Verify and stage a sealed backup after loss

Place the backup pair in the selected host's owner-only product backup vault. Use the receipt digest retained
at sealing, and independently confirm the target host and its local daemon ID. Pass the archive filename in the
vault as `--backup`. Staging binds the recovery point to that daemon and publishes a fresh offline directory under
`operations/recovery/<backup-operation-id>`.

```bash
hvo-sky-install cameraagent silo-verify-backup --instance-id "$ID" --product-root "$P" \
  --backup "$BACKUP" --receipt-sha256 "$RECEIPT_SHA256"
hvo-sky-install cameraagent silo-stage-recovery --instance-id "$ID" --product-root "$P" \
  --backup "$BACKUP" --receipt-sha256 "$RECEIPT_SHA256" --target-daemon-id "$TARGET_DAEMON_ID"
```

The staging report is `restoring`. Keep CameraAgent and Silo off the staged volume and keep admission,
expiry and replication held until takeover authority, identity floors and archive validity have been proved.
An interrupted or corrupt extraction cannot publish a staging directory. A killed installer can leave an
owner-only `.partial-<id>` directory, which can be discarded after confirming that process exited. Keep the
sealed backup pair and receipt so staging can be retried. A stage is separate from an installed runtime and
only establishes the backup cutoff. Record any independently evidenced admissions later than that cutoff
as the recovery gap.

### Retire the writer and activate the replacement

Prepare the approved catalog versions and the exact images from the backup on the replacement daemon. The replacement
uses the same runtime UID, GID, CPU architecture, binding address, and port. Its instance directory must be empty.
Provide a dedicated live witness directory on independent storage, writable only by the runtime user and accessible on
both hosts. Keep using that directory for subsequent takeovers of the same instance.

On the original host, use its local Docker daemon. Retirement drains CameraAgent, removes its verified container,
records the surviving counter floors, provider ledgers and orbital content, revokes its Silo writer credential, and proves that the
former stock Silo process and container have exited. It verifies that no remaining Docker container holds the instance
or Silo data root. Treat retirement as a permanent transfer of writer authority.

```bash
hvo-sky-install cameraagent silo-retire-primary --instance-id "$ID" --product-root "$SOURCE_P" \
  --backup "$BACKUP" --receipt-sha256 "$RECEIPT_SHA256" --target-daemon-id "$TARGET_DAEMON_ID" \
  --witness-directory "$SOURCE_WITNESS"
```

Transfer the reported retirement directory through owner-only storage and retain its reported SHA-256 separately.
Point both commands at the same live witness ledger even if its mount path differs. Copying a sealed backup and its
receipt alone provides the offline cutoff. A local-only stage needs authenticated retirement evidence before activation.

```bash
hvo-sky-install cameraagent silo-activate-recovery --instance-id "$ID" --product-root "$TARGET_P" \
  --backup "$BACKUP" --receipt-sha256 "$RECEIPT_SHA256" --target-daemon-id "$TARGET_DAEMON_ID" \
  --retirement-directory "$RETIREMENT" --retirement-sha256 "$RETIREMENT_SHA256" \
  --witness-directory "$TARGET_WITNESS"
hvo-sky-install cameraagent silo-verify --instance-id "$ID" --product-root "$TARGET_P"
hvo-sky-install cameraagent first-resume --instance-id "$ID" --product-root "$TARGET_P"
```

Activation rechecks the sealed files and every exact object version, restores the surviving counters and provider
ledgers, and rebuilds the catalog through the authenticated journal prefix. It carries forward later environmental
poll deadlines, such as a surviving NWS Retry-After, while keeping the sealed observation history. It opens a witnessed generation and
verifies the replacement's image, storage binding, configuration, and health. At `resume-ready` the recovered capture
pause, provider holds, and expiry hold are in force. A receipt with newer surviving admissions reports the observed gap.
Check the cutoff and gap before sending the separate first resume. Rerun activation with the same inputs after
interruption. Keep both sets of evidence and the live witness directory while recovery is in progress.

### Take over an archive-enabled instance

Keep the sealed backup and its independent digest, and retain the authenticated lifecycle archive status's
`verifiedCutoff` receipt as a separate owner-only JSON file. Record its SHA-256 independently. A newer receipt
from the same writer generation can extend the sealed SQLite cutoff. An older matching receipt verifies archive
history while the sealed backup provides the newer local cutoff. Keep the configured archive identity, TLS
origin and authority reachable from the source, replacement and maintenance host.

On the archive, provision a fresh enabled replication user with no groups or attached policies. Keep the
archive administrator, former replication credential and replacement replication credential in separate owner-only
files, each containing the access key and secret on two lines. Continue to use the installed scoped reader for
receipt verification. Use the retirement and activation commands above with these additional options.

| Command | Additional options |
| --- | --- |
| `silo-retire-primary` | `--archive-admin-credential-file "$ARCHIVE_ADMIN"` and `--former-replication-credential-file "$FORMER_REPLICA"` |
| `silo-activate-recovery` | Both retirement options, plus `--replacement-replication-credential-file "$REPLACEMENT_REPLICA"`, `--archive-receipt-file "$ARCHIVE_RECEIPT"`, and `--archive-receipt-sha256 "$ARCHIVE_RECEIPT_SHA256"` |

Retirement binds the actual former replication key to the sealed receipt and authorized daemon. It disables
the native rule, verifies the archive rejects the retired user, and retains the retired writer's SQLite operation
evidence alongside its counter floors and provider state. Keep the archived receipts and exact versions under
archive-owner retention throughout the operation.

The replacement starts the copied Silo volume with networking disabled to clear the saved rule. It verifies the
archive receipt and journal chain against the sealed cutoff and retired commit evidence, intakes verified copies at
their original stock Silo version IDs, and records exact locator remaps. A live witness on the independent archive
must agree with the external backup witness before the new generation opens. The activation report preserves
archive prefix uncertainty and the complete-publication frontier separately from the replacement writer's head.

Only then does the installer attach the qualified bucket-scoped policy to the new user and enable one-way,
non-delete replication. Activation checks the retained archive's exact version census and SHA-256 hashes,
including the receipt objects, and verifies that the replacement's opening replicated under its exact version ID.
Check `archiveReplicationVerified` and `archiveAuthority` in the `resume-ready` report. Run `silo-verify`
and authorize `first-resume` separately. Expiry stays held for the operator's review of retained holds and gaps.

### Recover after total primary loss

Permanently fence the destroyed primary and its storage. On the independent archive, identify and disable
the former native replication user. Keep the archive reachable and provision the fresh replication user
described above. Use the original live backup witness directory. For the first generation, the installer
can bind an unused witness directory and the live archive from the authenticated backup's exact initial opening.
Subsequent generations require the existing records on both witnesses.

Stage the sealed backup on empty replacement storage. Confirm the backup verification report shows
`archiveTakeoverKeySealed`. Run `silo-activate-recovery` with the archive options
in the table above and replace both retirement options with `--confirm-primary-loss "$ID"`. The installer
checks that the sealed backup names the supplied former replication credential, reads back the independently
disabled user, and verifies that the archive rejects it. Both live witnesses must agree before the installer
opens the new writer. Missing archive reachability, a conflicting receipt, a different replication user, or a
conflicting witness keeps admission fenced. Retry the same activation inputs after correcting the underlying problem.

The replacement imports the verified suffix through the archive receipt, including exact object versions and
publication identities. The report sets `primaryLossConfirmed` and reports admissions beyond the cutoff as
unknown. Compare `archiveAuthority` with the retained receipt before the separate `first-resume`. Local-only
backups and unavailable archives provide an offline inspection cutoff while the primary-loss stage stays fenced.

### Recovery point, time and workspace for #1972

| Scenario | Recoverable point | Time and temporary storage |
| --- | --- | --- |
| Local-only cold backup | The sealed admission/SQLite cutoff and exact Silo census. Any admission after the cutoff is a gap unless the original runtime/volume survives. | Capture pauses while work drains, SQLite snapshots and the stopped Silo volume are sealed, and services restart. Budget for the incoming backup, extracted instance and Silo data, SQLite snapshots, and a rebuilt index to coexist on the replacement. |
| Archive-enabled backup | The later authenticated, verified prefix of the sealed backup and same-generation archive receipt. An unproved or unreplicated suffix remains a gap. | Allow additional verified-copy intake space and time for archive readback and replication catch-up. Keep the sealed backup, witness records and independently retained archive receipt until activation and readback finish. |
| Disposable stock runtime replacement | Retained-volume repair reopened both fixture admissions. Empty-volume recovery reopened the sealed admission and reported a gap of one, about 1.62 s after the cutoff. | Measured 1.30 s cold backup pause, 1.40 s retained repair, and 1.24 s empty-volume restore/readback. The tar and staged databases occupied 1,396,224 logical bytes. |
| Disposable archive rebuild | An older SQLite checkpoint at g1/1 extended to the verified archive receipt at g1/7. The suffix beyond it remained unknown. | Index rebuild and exact historical reopen took 192 ms. |
| Disposable archive takeover with and without a surviving primary | The newer receipt extended the sealed SQLite checkpoint. Both drills verified a new generation opening and kept the existing archive versions intact. | About 18 s from empty-volume extraction through replication readback, including a deliberate archive outage and retry. Each cold volume tar was 81,920 logical bytes. |
| Disposable #1059 interruption matrix | Seven process exits across staging, fsync/rename, SQLite, publication, acknowledgement, late update and retention deletion. The fixtures verified exact versions and reconciled acknowledged admissions, including replay and retention interactions. | Recovery took 411–546 ms and total measured pause took 423–642 ms. Peak sampled allocated storage was 3,313,664 bytes. Peak RSS was about 319 MiB for the interrupted worker and 1,019 MiB for the recovery test process. |

Measurements are from the pinned Stock Silo integration fixtures on a Linux x86-64 development host with
local ext4 and a disposable Docker daemon. The crash runs use one or two admissions and report test-process
RSS with accumulated suite memory. They exclude image or catalog transfer, operator time and production-scale
history. Measure the actual archive bandwidth, volume size and publication backlog before using these timings
as an operational RTO.

## Stock image replacement on the retained data root

`scripts/qualify:silo-runtime` qualifies this procedure (`exit-exclusive` and `replacement`). Contract 7.2 takeover
uses the same storage drain:

1. Stop the Silo container (`docker stop --timeout 30`) and verify its process has exited: the daemon reports it not
   running with PID 0, and the former PID no longer runs `silo`.
2. Verify that no other container mounts the data root.
3. Start the replacement stock container on the same data root, with the pinned image and the same profile. Wait for
   it to report healthy.
4. Read back the marker and earlier object versions by exact version and SHA-256.

On an installed instance, as the user that installed it, with `jq` on the host:

- **No other writer.** Keep every additional bucket writer stopped through step 4. The procedure stops CameraAgent
  before recording every object version and its SHA-256. It compares the full inventory after replacement, then
  starts CameraAgent. Reading every version takes time in proportion to the data stored.
- **Exclusivity, proved before the stop and after it.** The installer's own check makes the same proof (above), so
  `silo-verify` refuses what it refuses. Step 2 lists every other container, running or not, and refuses unless each
  of its mounts is proved apart from the data root. It runs once before the stop, so a refusal then changes nothing,
  and again after it, so nothing that appears meanwhile is missed. Only Docker's own answer that a listed container is
  gone counts as its absence.
  - A bind mount's source must resolve on this host, links followed. A source that does not resolve is refused as one
    that "does not resolve here": one renamed after the stop, or one the installing user cannot reach, such as a folder
    only root may enter.
  - It is refused when, as given or resolved, it is the data root, lies inside it or is an ancestor of it. It is
    refused when it is the data root, an ancestor of it or `/` under another name (the same device and inode), or when
    any directory above it is the data root under another name.
  - It is refused when the mount table places it on the data root, inside it or on a directory holding it: the device
    of the mount that holds it and its path within that filesystem. That covers a bind mount of the data root, of a
    path inside it or of an ancestor, under any name. Any mount below it is judged the same way, because Docker binds
    a source with the mounts below it.
  - A volume of Docker's local driver is judged by where its data lies. A volume whose options make it a bind (`bind`
    or `rbind`) is judged by its `device` path, as a bind mount, whatever type it declares. A volume Docker manages
    lies in Docker's data root, which must be apart from the data root in the same way. A tmpfs mount or volume holds
    no host path. Any other volume driver, type or options, and any other mount type, is refused. Every volume is
    judged as well by what the mount table holds at its mount point now, read from the table alone, so Docker's own
    root-only folders need not be entered.
  - A running container is judged as well by its own mount table (`/proc/<pid>/mountinfo`), which shows what it holds
    now whatever its configuration names today: a link retargeted, or a folder replaced, after it started leaves the
    mount it started with. A running container whose table cannot be read is refused, unless Docker answers that it has
    stopped or gone meanwhile; on a host whose `/proc` hides other users' processes, that refuses every such container.
  - Docker's answers are read as JSON with `jq`, so every path, type and option is judged exactly as Docker reports it.
    No message repeats a volume's mount options, which may hold credentials, and a driver or type is shown only when it
    is a plain name.
  - A file hard-linked from inside the data root is another name for that one file, not a mount of the data root, and
    is not detected.
- **What a stop leaves.** Any failed step stops the procedure once, names what failed, and says what the step it reached
  leaves and how to recover. The opening verification runs before stopping CameraAgent. If the replacement inventory
  fails, CameraAgent stays stopped. Silo stays stopped, its original container
  kept, whenever its data root is not proved its own; start it only once nothing else references the data root. When
  the original container is removed, the message gives the command that starts the replacement. A completed inventory
  taken before the stop is kept, and the message names it; remove its folder when done. An inventory that did not
  complete is not kept.
- **Result.** It ends with `silo-verify`. `ready` and `degraded` both complete the local replacement; `degraded` reports
  the archive store's state, which the replacement does not change (above).

```bash
ID='<instance-id>'; P='<product-root>'; HVO=hvo-sky-install
N=${ID//-/}; I=$P/cameraagents/$ID; APP=hvo-skymonitor-$N; SILO=$APP-silo; DATA=$I/silo; BUCKET=hvo-$N; set -Eeuo pipefail; umask 077
ROOT_ENV='export MC_HOST_root="http://$(cat /run/hvo-silo/root-user):$(cat /run/hvo-silo/root-password)@127.0.0.1:9000"'
COMPOSE=(docker compose --project-name "hvo-skymonitor-$N" --env-file "$I/config/compose/instance.env"
  --file "$I/config/compose/compose.yml")
W=$(mktemp -d); phase=unchanged
fail() {   # prints, once, what failed and what the phase reached leaves, then stops
  trap - ERR
  rm -f -- "$W"/*.partial   # an inventory that did not complete is not kept
  {
    echo "Stopped: $1"
    case $phase in
      unchanged) echo "Nothing was changed; Silo is still running." ;;
      stopping-app) echo "CameraAgent may still run; inspect $APP. Silo was left running." ;;
      app-stopped) echo "CameraAgent is stopped and Silo was left running. Restart CameraAgent after resolving the inventory failure." ;;
      stopping) echo "The stop did not prove Silo's process exited, and Silo may still run; check it with: docker inspect $SILO" ;;
      stopped) echo "Silo stays stopped and its original container is kept: its data root is not proved its own."
               echo "Start it only once no other container references $DATA: docker start $SILO" ;;
      proved) echo "Silo stays stopped and its data root is proved its own, but removing its original container failed."
              echo "If docker inspect $SILO still finds it, start it again (docker start $SILO) and repeat this procedure;"
              echo "otherwise start the replacement with: ${COMPOSE[*]} up --detach --no-deps silo" ;;
      removed) echo "The original Silo container is removed and no replacement runs. Start the replacement with:"
               echo "  ${COMPOSE[*]} up --detach --no-deps silo" ;;
      started) echo "The replacement Silo started but is not healthy; read its log with: docker logs $SILO" ;;
      replaced) echo "The replacement Silo runs but did not verify as the original. Stop it (docker stop $SILO) and keep it"
                echo "stopped until this is resolved." ;;
      restarting-app) echo "The replacement version inventory matched. Check CameraAgent and run silo-verify again." ;;
    esac
    if [[ -s $W/before ]]; then echo "The version inventory taken before the stop is $W/before; remove $W when done."; fi
  } >&2
  if [[ ! -s $W/before ]]; then rm -rf -- "$W"; fi
  exit 1
}
trap 'if [[ $BASHPID == "$$" ]]; then fail "\"$BASH_COMMAND\" failed."; fi' ERR
versions() {   # every object version in the bucket and the SHA-256 of its bytes, into $W/$1 once complete
  docker exec "$SILO" bash -c "set -euo pipefail; $ROOT_ENV; mcli ls --versions --recursive --json 'root/$BUCKET'" |
    jq -er 'select(.status == "success" and .type == "file" and (.isDeleteMarker // false | not)) | [.key, .versionId] | @tsv' |
    sort > "$W/$1.list"
  while IFS=$'\t' read -r key version; do
    sha=$(printf '%s\t%s\n' "$key" "$version" | docker exec -i "$SILO" bash -c "set -euo pipefail; $ROOT_ENV
      IFS=\$'\t' read -r key version; mcli cat --version-id \"\$version\" \"root/$BUCKET/\$key\"" | sha256sum)
    printf '%s\t%s\t%s\n' "$key" "$version" "${sha%% *}"
  done < "$W/$1.list" > "$W/$1.partial"
  mv -- "$W/$1.partial" "$W/$1"
}
# A resolved path and its parents are kept exactly: the shell would drop a name's trailing newlines from command output.
D=$(realpath -e -- "$DATA" && printf .); D=${D%.}; D=${D%$'\n'}
DID=$(stat -L -c '%d:%i' "$D"); DROOT=$(docker info --format '{{.DockerRootDir}}')
roots=()   # the data root, its existing ancestors as named and as resolved, and /, by device and inode
for path in "$DATA" "$D"; do
  while [[ $path == /* && $path != / ]]; do
    if [[ -e $path ]]; then node=$(stat -L -c '%d:%i' "$path"); roots+=("$node"); fi
    path=${path%/*}; path=${path:-/}
  done
done
node=$(stat -L -c '%d:%i' /); roots+=("$node")
# The mount-table rules, in jq so the shell splits no path: where the table places a resolved path (the device of the
# mount that holds it and its path within that filesystem), whether two places overlap, and the mounts at or below a path.
TABLE='def placed($p): .filesystems | to_entries
    | map(select(.value.target as $t | $t == "/" or $t == $p or ($p | startswith($t + "/"))))
    | sort_by((.value.target | length), .key) | last | .value | .target as $t
    | {dev: .["maj:min"], path: ((.fsroot | rtrimstr("/")) + (if $t == "/" then $p else $p[($t | length):] end) | if . == "" then "/" else . end)};
  def overlaps($a; $b): $a.dev == $b.dev and ($a.path == $b.path or $a.path == "/" or $b.path == "/"
    or ($a.path | startswith($b.path + "/")) or ($b.path | startswith($a.path + "/")));
  def below($p): .filesystems[] | select(.target == $p or (.target | startswith(($p | rtrimstr("/")) + "/")))
    | {dev: .["maj:min"], path: .fsroot};'
get() {   # REPLY: exactly what jq filter $1 prints from JSON $2, every character and trailing newline kept
  REPLY=$(jq -j "$1" <<< "$2" && printf .); REPLY=${REPLY%.}
}
ask() {   # yes or no: jq condition $1 about path $2 ($p) and the data root's place ($d), in mount table $3
  jq -r --arg p "$2" --argjson d "$DWHERE" "$TABLE"' if '"$1"' then "yes" else "no" end' <<< "$3"
}
shown() {   # a driver or type for a message, only when it is a plain name: mount options may hold credentials
  if [[ $1 =~ ^[A-Za-z0-9._/:-]{1,64}$ ]]; then printf '%s' "$1"; else printf '(not shown)'; fi
}
apart() {   # fails unless host path $2, which $1 describes, is proved apart from the data root
  local r p b node answer
  if ! r=$(realpath -e -- "$2" 2> /dev/null && printf .); then fail "$1, which does not resolve here, so it is not proved apart from $DATA."; fi
  r=${r%.}; r=${r%$'\n'}                                            # realpath's own newline only
  for p in "$2" "$r"; do
    for b in "$DATA" "$D"; do
      if [[ $p == "$b" || $p == "$b/"* || $b == "${p%/}/"* ]]; then fail "$1."; fi
    done
  done
  node=$(stat -L -c '%d:%i' "$r")
  for b in "${roots[@]}"; do
    if [[ $node == "$b" ]]; then fail "$1, the same directory as $DATA, an ancestor of it or /."; fi
  done
  p=$r
  while [[ $p != / ]]; do
    node=$(stat -L -c '%d:%i' "$p")
    if [[ $node == "$DID" ]]; then fail "$1, inside $DATA under another name."; fi
    p=${p%/*}; p=${p:-/}
  done
  answer=$(ask 'overlaps(placed($p); $d)' "$r" "$MOUNTS")
  if [[ $answer == yes ]]; then fail "$1, which the mount table places on $DATA, inside it or holding it."; fi
  answer=$(ask 'any(below($p); overlaps(.; $d))' "$r" "$MOUNTS")
  if [[ $answer == yes ]]; then fail "$1, which holds a mount of $DATA, of a path inside it or of one holding it."; fi
}
exclusive() {   # fails unless every mount of every other container, running or not, is proved apart from the data root
  local ids c json count i type volume source v driver options vtype vo mountpoint device p running pid live now answer
  MOUNTS=$(findmnt -J -l -o MAJ:MIN,FSROOT,TARGET)
  DWHERE=$(jq -c --arg p "$D" "$TABLE"' placed($p)' <<< "$MOUNTS")
  ids=$(docker ps -aq --no-trunc)
  for c in $ids; do
    if ! json=$(docker inspect "$c" 2> "$W/inspect.err"); then
      if grep -qiE 'No such (container|object)' "$W/inspect.err"; then continue; fi    # removed since the listing
      fail "Docker could not inspect container $c, so its mounts are unknown: $(head -c 300 "$W/inspect.err")"
    fi
    get '.[0].Name' "$json"; if [[ $REPLY == "/$SILO" ]]; then continue; fi
    get '.[0].Mounts | length' "$json"; count=$REPLY
    for ((i = 0; i < count; i++)); do
      get ".[0].Mounts[$i].Type // \"\"" "$json"; type=$REPLY
      get ".[0].Mounts[$i].Name // \"\"" "$json"; volume=$REPLY
      get ".[0].Mounts[$i].Source // \"\"" "$json"; source=$REPLY
      case $type in
        tmpfs) ;;                                                                     # no host path
        bind) apart "container $c mounts $source" "$source" ;;
        volume)
          v=$(docker volume inspect "$volume")
          get '.[0].Driver // ""' "$v"; driver=$REPLY
          get '.[0].Options // {} | length' "$v"; options=$REPLY
          get '.[0].Options.type // ""' "$v"; vtype=$REPLY
          get '.[0].Options.o // ""' "$v"; vo=$REPLY
          get '.[0].Options.device // ""' "$v"; device=$REPLY
          get '.[0].Mountpoint // ""' "$v"; mountpoint=$REPLY
          if [[ $driver != local ]]; then
            fail "container $c mounts volume $volume, whose driver $(shown "$driver") is not the local driver, so where its data lies is not proved."
          elif [[ ,$vo, =~ ,r?bind, ]]; then                                          # a bind, whatever its type
            if [[ -z $device ]]; then fail "container $c mounts volume $volume, a bind that names no device, so where its data lies is not proved."; fi
            apart "container $c mounts volume $volume, a bind of $device" "$device"
          elif [[ $options == 0 && $mountpoint == "$DROOT/volumes/$volume/_data" ]]; then
            apart "container $c mounts volume $volume, kept in Docker's data root $DROOT" "$DROOT"
          elif [[ $vtype != tmpfs || ,$vo, =~ ,(move|remount), ]]; then            # its options are never shown
            answer="container $c mounts volume $volume, a local volume of type $(shown "${vtype:-unset}") that is not a bind,"
            fail "$answer a volume Docker manages or a tmpfs, so where its data lies is not proved."
          fi
          for p in "$mountpoint" "$source"; do                                       # what its mount point holds now
            if [[ -n $p ]]; then
              answer=$(ask 'any(below($p); overlaps(.; $d))' "$p" "$MOUNTS")
              if [[ $answer == yes ]]; then
                fail "container $c mounts volume $volume at $p, whose mount point holds a mount of $DATA, of a path inside it or of one holding it now."
              fi
            fi
          done ;;
        *) fail "container $c has a mount of type $(shown "$type"), so where its data lies is not proved." ;;
      esac
    done
    get '.[0].State.Running' "$json"; running=$REPLY
    if [[ $running == true ]]; then                                                 # what it holds now
      get '.[0].State.Pid' "$json"; pid=$REPLY
      if [[ ! $pid =~ ^[1-9][0-9]*$ ]] || ! live=$(findmnt -J -l -o MAJ:MIN,FSROOT,TARGET --tab-file "/proc/$pid/mountinfo" 2> /dev/null); then
        if now=$(docker inspect --format '{{.State.Running}}' "$c" 2> "$W/inspect.err") && [[ $now == false ]]; then continue; fi
        if grep -qiE 'No such (container|object)' "$W/inspect.err"; then continue; fi  # stopped or gone meanwhile
        fail "container $c runs, but its own mount table cannot be read, so what it holds now is not proved."
      fi
      answer=$(ask 'any(.filesystems[]; overlaps({dev: .["maj:min"], path: .fsroot}; $d))' "" "$live")
      if [[ $answer == yes ]]; then fail "container $c holds in its own mount table now $DATA, a path inside it or one holding it."; fi
    fi
  done
}
opening=$("$HVO" cameraagent silo-verify --instance-id "$ID" --product-root "$P" --json | jq -er .readiness)
if [[ $opening == not-ready ]]; then fail "silo-verify reports this instance not-ready."; fi
exclusive                                                                            # step 2, before the stop
phase=stopping-app; "${COMPOSE[@]}" stop cameraagent
if [[ "$(docker inspect --format '{{.State.Running}} {{.State.Pid}}' "$APP")" != "false 0" ]]; then fail "CameraAgent still runs."; fi
phase=app-stopped
versions before
if [[ ! -s $W/before ]]; then fail "the store listed no object version (the marker and fence at least)."; fi
PID=$(docker inspect --format '{{.State.Pid}}' "$SILO")
phase=stopping; docker stop --timeout 30 "$SILO" > /dev/null                         # step 1
if [[ "$(docker inspect --format '{{.State.Running}} {{.State.Pid}}' "$SILO")" != "false 0" ]]; then fail "Silo still runs."; fi
if [[ -r /proc/$PID/cmdline ]] && tr '\0' ' ' < "/proc/$PID/cmdline" | grep -q silo; then fail "Silo process $PID still runs."; fi
phase=stopped; exclusive                                                             # step 2, after the stop
phase=proved; docker rm "$SILO" > /dev/null; phase=removed
"${COMPOSE[@]}" up --detach --no-deps silo; phase=started                            # step 3
for _ in $(seq 90); do
  if [[ "$(docker inspect --format '{{.State.Health.Status}}' "$SILO")" == healthy ]]; then break; fi
  sleep 2
done
if [[ "$(docker inspect --format '{{.State.Health.Status}}' "$SILO")" != healthy ]]; then fail "Silo did not report healthy."; fi
phase=replaced
versions after                                                                       # step 4
if ! diff "$W/before" "$W/after" >&2; then fail "the object versions read back differ from those before the stop."; fi
phase=restarting-app; "${COMPOSE[@]}" start cameraagent
app_ready=false
for _ in $(seq 30); do
  if docker exec "$APP" curl --max-time 2 --fail --silent http://localhost:8080/health > /dev/null; then
    app_ready=true
    break
  fi
  sleep 2
done
if [[ $app_ready != true ]]; then fail "CameraAgent did not report ready."; fi
"$HVO" cameraagent silo-verify --instance-id "$ID" --product-root "$P" --json > "$W/verify.json"
case "$(jq -er .readiness "$W/verify.json")" in
  ready) result="silo-verify ready" ;;
  degraded) result="silo-verify degraded: archive $(jq -r '.archive.state + " (" + .archive.reason + ")"' "$W/verify.json"), unchanged by the replacement" ;;
  *) fail "silo-verify reports the replacement not ready." ;;
esac
trap - ERR
echo "Replaced: $(wc -l < "$W/after") object versions read back by version and SHA-256; $result."
rm -rf -- "$W"
```

If the replacement fails to start, keep CameraAgent stopped. Keep the original version census and the
retained data root together. Once Docker proves the failed container has exited and the data root is exclusive,
remove the failed container and start the previously verified pinned runtime on the retained volume. Compare
every listed version and SHA-256 with the saved census, then run `silo-verify` after restarting CameraAgent.
When the runtime/volume pair cannot be established, keep both processes stopped and use the sealed backup
intake on empty staging storage.

**Replica pairing.** The optional archive (#1969) runs a separately qualified Silo on another host over authenticated
TLS. [One-way replication](#provision-one-way-replication) configures the replica pairing.
[Archive retention and expiry](#archive-retention-and-expiry) covers custody operations.
[Archive-enabled takeover](#take-over-an-archive-enabled-instance) describes the live generation witnesses.

## Qualification

On the host under test:

```bash
scripts/qualify:silo-runtime --root /owner-only/ext4/parent/new-run-dir [--samples 20] [--max-seconds 1800]
```

**Refused before anything is created** (the script exits 3):
- `--root` is not absolute and canonical, or it already exists.
- Its parent is not owned by the user, is group- or world-writable, is not on local ext4, or has less than 2 GiB free.
- An existing container mounts the root or any ancestor of it.
- Any container, network, label or evidence file the run would use already exists.
- Shell tracing is on.

**Isolation:**
- Docker is reached only through the local socket `--docker-socket` (default `/var/run/docker.sock`). `DOCKER_HOST`,
  `DOCKER_CONTEXT`, TLS settings and the user's Docker configuration are ignored.
- The name prefix is generated with 64 bits of entropy unless `--name` is given. A name is not ownership: every
  container and network the run creates also carries `io.hvo.qualification.invocation`, a 128-bit identity drawn for
  this invocation alone, and is read back by the ID Docker returned.
- Every inventory, before startup, before the replacement and at cleanup, must be answered. A query the daemon does
  not answer never reads as empty: it refuses the run before anything is created, or fails it before the next step.

**Cleanup:**
- The script removes only the IDs this invocation recorded and resources the daemon reports carrying its identity. A
  resource of someone else's holding the run's name, label or a reserved name is never removed.
- Cleanup is complete only when a final read-only inventory is answered in full and lists nothing. It covers the
  invocation identity, the recorded IDs, the run's name label and the reserved names. If a query fails, the cleanup
  deadline elapses, or anything remains, the script exits nonzero and keeps the run root.
- Credentials are deleted at exit, success or failure. A deletion that fails makes the run fail, naming paths only.
- On success the evidence is published beside the root without replacing anything, and then the root is removed. If
  either fails, the script exits nonzero and says what it kept. On failure or interruption, the data and evidence are
  kept, owner-only, for diagnosis.
- `scripts/test:silo-runtime-qualification` proves this against a fake daemon, without Docker.
- Every Docker call and the whole run are time-bounded.

**Credentials** stay in owner-only files or in script text sent on standard input. None is ever an argument to docker
or `mcli`.

**Host-wide effect.** The script itself never runs `sync`. The qualified profile's `MINIO_FS_OSYNC=on` makes Silo call
`sync(2)` before each acknowledged PUT, which flushes host-wide. The `osync-cost` probe measures that with `--samples`
PUTs per size.

**Evidence.** Each check writes one JSON line: platform, listener, bootstrap, writer denials, versioned I/O, osync cost,
kill recovery, exit and exclusivity, replacement, rotation, wrong endpoint and isolation. On success the evidence is
published as `<parent>/<name>.evidence.jsonl`.

- `listener` asserts no published port, an internal network, and that `:9000` is Silo's only TCP listener (apart from
  Docker's resolver on `127.0.0.11`), with no console listener.
- `isolation` asserts no TCP connection between the instance and a sibling instance's store, either way, by name or by
  address.
- It also records `hostBridgeReachable`: whether processes on the host itself can open the instance's bridge address,
  which needs no published port.

### What the qualification proves, and what it does not

The independent runs on one native ARM64 host and two native amd64 hosts used an earlier revision of this qualifier,
with the same probes, workloads and checks as below. The integrated revision only tightens ownership and cleanup. Each
container and network it creates carries this run's own identity and is read back by the ID Docker returned. An
inventory the daemon does not answer refuses or fails the run, including the data-root exclusivity check. The run root
is removed only after a complete, empty final inventory.

- **Process crash.** `kill-recovery` sends one SIGKILL to the Silo process after five acknowledged PUTs. All five
  versions verify by exact version and SHA-256 after restart. That is a short, single-event sample. It is not a
  long-running or concurrent-write proof.
- **Replacement.** `replacement` replaces the stock container once on the retained data root. Eight earlier versions
  verify by exact version and SHA-256, in about 2.5–3.7 s from removal to the last verified version on the three hosts.
- **Disk-sync cost.** `osync-cost` times single PUTs of 4 KiB (4096 bytes) and 7 MiB (7340032 bytes) of random data,
  `--samples` per size (default 20), with `MINIO_FS_OSYNC` on and off.
  - Server: the pinned image (`RELEASE.2026-11-12T00-00-00Z`, revision `44e848fedf8cec3d8c0da4b1aa8422390a2b7a8b`).
  - Client: the `mcli` it ships (`RELEASE.2026-11-12T00-00-00Z`, commit `a37a9f054fba828a0bbbceb4e9ff247ccf09c28d`),
    run by `docker exec` in the Silo container.
  - Each sample therefore includes the client's start, and measures the client path end to end, not the server's sync
    alone.
  - On the native ARM64 host, 20 samples per size gave a p50 of 23.9 ms (on) versus 22.8 ms (off) at 4 KiB, and 81.2
    versus 86.7 ms at 7 MiB.
  - One amd64 run was on a virtual disk, which does not establish the cost for physical storage.
- **Trusted host.** All three hosts recorded `hostBridgeReachable`: processes on the host itself reach the instance's
  bridge address. See the topology caveat above.
- **Power loss.** Physical testing of acknowledged versions on ext4 that honors flush is tracked in #2126.

## Wave 4 CameraAgent campaign

Run `scripts/qualify:cameraagent-silo` from the qualification checkout. Use a native
Linux amd64 or ARM64 daemon and an owner-only ext4 parent. Give each invocation a
fresh run root and a separate fresh evidence directory. The local Docker socket
defaults to the system Unix socket. The qualifier uses a private Docker
configuration, checks overlapping mounts and reserved names, and reads back
ownership before removing its containers and networks. Stage the pinned native
Silo image in Docker before a local build rehearsal.

### Local build rehearsal

```bash
./scripts/test:cameraagent-silo-qualification
./scripts/qualify:cameraagent-silo --local-build --smoke --scale 0.0002 \
  --root "$QUAL_PARENT/smoke" --output "$QUAL_PARENT/smoke-evidence"
```

The rehearsal publishes the checkout's standalone binary, uses the checked-in
catalog fixture, and starts stock Silo with `MINIO_FS_OSYNC=on` on a private
Docker network. It checks the paused start, mono and Bayer publication, exact
manifest and role reads, capture-ID restore, Silo process recovery, and stock
compression. The short smoke fixture preserves the canonical UTC slot and
scene seed for each generated row. Its observations are for the local build.

### Pinned development commit trials

For #1974 qualification and the disposable #1975 rehearsal, use an approved
40-character lowercase commit from `development/v1`. On the trusted builder,
confirm the commit belongs to the fetched branch, check out that exact commit
with a clean tree, and build the complete installer asset set. Use a
development build version such as `0.10.0-dev` for the local installer manifest.

```bash
git merge-base --is-ancestor "$RELEASE_COMMIT" origin/development/v1
./scripts/release:assets --commit "$RELEASE_COMMIT" --version 0.10.0-dev \
  --output "$RELEASE_DIR" --image-oci "$IMAGE_OCI"
./scripts/verify:wave4-release-assets --commit "$RELEASE_COMMIT" --release-dir "$RELEASE_DIR" \
  --owner-build-ref "$BUILD_APPROVAL_REF" --verification-evidence proof/build.json \
  --output "$BUILD_RECEIPT"
```

Retain the receipt and the trusted SHA-256 of `SHA256SUMS` with the asset set.
Use the installed `--release-dir` path and replace each
`--release-tag "$RELEASE_TAG"` below with `--commit "$RELEASE_COMMIT"`
or `--release "$RELEASE_COMMIT"`. Supply the same commit to campaign, arm,
verify, aggregate and populated export. The qualifier checks the bytes and
digest inventory, checks the installed images, and revalidates the staged
assets after boot before restarting a power-loss trial. These runs qualify for
a pass when all required evidence and technical gates pass. A GitHub release
tag and GitHub attestations are unnecessary for the pinned build.

### Exact release trials

Stage the complete asset folder in `RELEASE` and set `RELEASE_TAG` to the
Decision 2 tag. The qualifier accepts `v0.10.0-beta.N` for positive `N` with
no leading zeros. The default is the initial `v0.10.0-beta.1` baseline. The
qualifier copies
the assets into private scratch, verifies every entry in `SHA256SUMS`, and
requires GitHub build provenance for the checksum list, each asset and the
CameraAgent OCI index digest. The release workflow, source commit and tag
must agree. The native installer uses the verified assets to provision Silo.
Supply the accepted centered VirtualSky camera configuration with a continuous
20-second capture schedule. For the campaign and `--phase arm`, the qualifier
stages a copy that keeps `SolarDriven` lighting and the advancing sky, disables
rendered solar-system disks, and sets the background to 2 electrons per second.
It uses 250 ms exposure and zero gain in scheduled setpoints and day, twilight,
and night defaults, with `exposureControl` and `gainControl` both set to
`Disabled`. The qualifier applies the staged fixture to the paused runtime
through its KeyPerFile mount. The recorded `cameraFixtureSha256` hashes the
staged file. Use two distinct configurations and fresh installations for mono
and Bayer on each architecture.

Run the same commands on both architectures, with fresh output names for each
sensor and archive profile.

```bash
./scripts/qualify:cameraagent-silo --release-dir "$RELEASE" --release-tag "$RELEASE_TAG" \
  --camera-config "$CAMERA_FIXTURE" --replacement-restore \
  --root "$QUAL_PARENT/local" --output "$EVIDENCE_PARENT/local"

./scripts/qualify:cameraagent-silo --release-dir "$RELEASE" --release-tag "$RELEASE_TAG" \
  --camera-config "$CAMERA_FIXTURE" --archive-profile "$ARCHIVE_PROFILE" --same-route-tcp \
  --root "$QUAL_PARENT/archive" --output "$EVIDENCE_PARENT/archive"
```

An archive profile is an owner-only JSON file with `endpoint`, `bucket`,
`storeId`, `caFile`, `credentialFile`, and `control`. Use a dedicated empty
versioned archive bucket with a separate authority and reader. Follow
[one-way replication](#provision-one-way-replication) when `source.json` appears
in the fresh owner-only control directory. The installer provides the local
source against which to configure the rule. Verify the configured replication
rule, then create an owner-only `replication-ready` control file. The qualifier
enables archive verification and resumes the installed runtime. When signaled
by `disconnect-request` and `reconnect-request`, apply the fault or restore
connectivity in the disposable archive environment, then create the owner-only
`disconnected` and `reconnected` files. The qualifier checks live archive state,
local admissions and exact restore. The optional TCP measurement runs the
host's `iperf3` in reverse mode from the disposable CameraAgent container's
network namespace. On the disposable qualification host, install `iperf3` and
run the qualifier as root or scope `nsenter --net` privileges to the qualification
account on that host.
Serve TCP port 5201 at the same uniquely resolved archive address and ensure
its traffic traverses the same route as the archive HTTPS traffic.
The qualifier retains periodic status and journal positions, state or error
transitions, and the final observation in `events.jsonl`, including on a
300-second catch-up timeout. Before teardown, it summarizes unsettled receipts by state and reason and probes
the journal after the verified prefix. The failure record includes the exact key and version, destination GET
status and source HEAD replication status when the probe can reach both stores. The qualifier takes the
destination observation first because the source HEAD can requeue replication. Local hour, day, and week restore records count
all verified objects and distinguish bytes fetched from Silo from bytes
reverified in the restore cache. The transfer rate uses only newly fetched
bytes. The archive windows read and hash exact versions from disjoint age bands
within the frozen hour, day, and week ranges. Use enough distinct data in every
band for real transfer to overlap capture and publication at the 20-second
cadence. The reported rate includes receipt resolution, downloading and
verification, and credits each exact payload version once across the archive
windows.

Run each pressure trial with a dedicated mounted ext4 filesystem. The cap must
leave free space above CameraAgent's soft reclamation threshold after install and warmup.
The qualifier reads both thresholds from `/api/internal/deployment/lifecycle/silo/status`
with the local lifecycle credential. Size the filesystem for the soft threshold plus
the expected allocated history, processing outputs and State. Supply a filler limit
large enough to reach 128 MiB below the hard admission floor in the final drill.
The first fill targets 128 MiB below the soft threshold. The actual installed status
must show the filler has entered the band and capture is accepting.

The soft threshold is the hard admission-hold floor plus the 1 GiB recovery margin,
room for both staging queues at their byte limit, and 615 seconds of the configured
capture allocation rate. The 615 seconds cover a 15-second sweep and a 600-second
physical reclaim budget. The status panel shows the live free bytes, both floors,
and whether pressure reclamation is active. The hard floor still includes the
installer reserve, catalog and cleanup allowances, and current reservations.
Admission still waits for the existing recovery margin after a hard hold.

The default fixture holds
the newest 100 committed raws directly and up to 128 available outputs per processing node
with `MaximumWindowInputs` set to 32. `CombinedPreview` uses `RollingCombination` with a
five-capture window, so the oldest protected preview can hold four earlier raw inputs.
The resulting raw protection depth is 132 captures (128 + 5 − 1). At a 20-second cadence,
plan space for up to 149 more captures and their processing products during the 2,980-second
warmup, in addition to initial history and the free-space reserve. For archive-enabled trials supply
a fresh archive profile each time. On the qualifier's request file, apply the
archive-only disconnect or cap, then write the corresponding owner-only
`disconnect-archive-observed` or `fill-archive-observed` control file.
Keep that fault active through reclamation and expiry verification. Allow time for a fresh post-fault
capture and more than 132 captures of history after the fault, with a further five minutes for
processing and publication to settle. The expiry preview must identify an eligible unpinned exact
last copy from after the fault. The archive-disabled trial also waits for an eligible last copy to
age out of processing protection. On failure, `events.jsonl` retains the final raw-version preview
and counts by `skipReason`, including runtime holds and pins. The
600-second reclamation measurement begins after the dedicated extent is
allocated and synced. Keep the writer and stock Silo running during this window
so the stock trash drain provides the physical reclamation. The native report
counts missed admissions from warmup through exact pinned reads, `All` and `Display`
expiry verification, and a new committed exposure after filler removal.

After that measurement, the qualifier holds new expiry so it can compare the
persisted reclaim ledger across a restart. It tops up the soft band as needed,
restarts both installed containers, and verifies `/health`, the ledger checkpoint,
and a fresh exact raw publication. A second filler then brings free space below
the hard admission floor. The qualifier samples HTTP `503` and Operations
`disk-pressure` for a full capture interval and checks for zero committed admissions.
It shrinks the second filler into the hysteresis band to verify that the hold persists
above the hard floor. Removing the second filler crosses the release floor and
allows `/health` and a fresh verified capture to recover. The restart and hard hold
have their own `pressureRestart` and `pressureHardHold` observations in the report.

```bash
./scripts/qualify:cameraagent-silo --release-dir "$RELEASE" --release-tag "$RELEASE_TAG" \
  --camera-config "$CAMERA_FIXTURE" --pressure disabled --max-fill-mib "$FILL_MIB" \
  --root "$CAP_PARENT/disabled" --output "$EVIDENCE_PARENT/disabled"

./scripts/qualify:cameraagent-silo --release-dir "$RELEASE" --release-tag "$RELEASE_TAG" \
  --camera-config "$CAMERA_FIXTURE" --archive-profile "$ARCHIVE_PROFILE" \
  --pressure unreachable --max-fill-mib "$FILL_MIB" \
  --root "$CAP_PARENT/unreachable" --output "$EVIDENCE_PARENT/unreachable"

./scripts/qualify:cameraagent-silo --release-dir "$RELEASE" --release-tag "$RELEASE_TAG" \
  --camera-config "$CAMERA_FIXTURE" --archive-profile "$ARCHIVE_PROFILE" \
  --pressure full --max-fill-mib "$FILL_MIB" \
  --root "$CAP_PARENT/full" --output "$EVIDENCE_PARENT/full"
```

For a bounded Bayer archive diagnostic on an installed development commit, build
[the synthetic seeder](../../scripts/silo-qualification-seed.cs)
with `dotnet build scripts/silo-qualification-seed.cs -c Release -o "$SEED_BUILD"`.
Pass the absolute path to `HVO.SkyMonitor.CameraAgent.SiloQualificationSeed.dll`
via `--synthetic-bayer-seeder`. Use a
Bayer RGGB16 fixture, dedicated archive profile, at least 12 GiB for the generated
payloads on both stores in addition to runtime headroom, and the same tooling and
installed artifact commit. The qualifier seeds 384 distinct 32 MiB captures through
durable ingress and publication with at least two seconds between write starts.
Their historical timestamps keep the 20-second fixture cadence. The source Silo
keeps the shipped 1 GiB limit. The campaign records cgroup v2 memory, file cache,
and OOM counters in `source-silo-memory.jsonl` starting as the installer creates
the container. Docker OOM events remain in the evidence when a restart replaces
the cgroup between samples. This bounded diagnostic produces a smoke report.

The `--replacement-restore` drill uses the seal, stage, retire, and activate
operations from the installer verified with `SHA256SUMS` and GitHub provenance
attestations. It stages and activates the replacement on a second empty root
on the same local daemon. Follow [the replacement-host procedure](#retire-the-writer-and-activate-the-replacement)
for the independent-host measurement and the archive-enabled takeover
procedure for an archive recovery. Include the source retirement and target
generation evidence with the campaign.

### Abrupt power-loss evidence

Use an authorized disposable ext4 filesystem backed by NVMe. Use a witness
file on independent durable storage. A file witness is created exclusively,
and each row is flushed and fsynced. Alternatively, direct `--witness -` to
an independent collector that acknowledges writes only after fsync on its
own storage. Keep one fresh run and witness per fault window. Atlas records
the actual cut time in UTC and controls the physical test equipment separately.

```bash
./scripts/qualify:cameraagent-silo --release-dir "$RELEASE" --release-tag "$RELEASE_TAG" \
  --camera-config "$CAMERA_FIXTURE" --phase arm --fault-window "$FAULT_WINDOW" \
  --witness "$EXTERNAL_WITNESS" --root "$QUAL_PARENT/power-loss" \
  --output "$EVIDENCE_PARENT/arm" --max-seconds 1800
```

Select `admission`, `staging`, `object-write`, or `group-commit`. Use the
requested boundary in the witness's `boundaries` array and the timestamp of
the sample to coordinate the cut. Synchronize the test host and the
independent cut recorder to UTC. The latest checkpoint must show the requested
boundary and fall within the two seconds ending at the cut. This allows one second
beyond the checkpoint heartbeat for delivery and clock skew. Retain the
independently recorded cut time and equipment evidence for the exact injected
boundary. A normal timeout, signal, or command failure cleans up the
disposable run. An abrupt power interruption leaves the runtime and
installer state on disk for verification.

After power restoration and reboot, give the verifier the same run root
and release, the retained witness, and the independently observed UTC cut
time.

```bash
./scripts/qualify:cameraagent-silo --release-dir "$RELEASE" --release-tag "$RELEASE_TAG" \
  --phase verify --fault-utc "$CUT_UTC" \
  --witness "$EXTERNAL_WITNESS" --root "$QUAL_PARENT/power-loss" \
  --output "$EVIDENCE_PARENT/verify" --max-seconds 1800
```

Verification requires a changed boot ID and the original CameraAgent and
Silo image identities. It reopens witnessed admissions, exact commit segments,
manifests and required payload versions, then checks sampled interrupted
groups for complete visibility or continued closure. Checkpoints, admission
commits and timestamped publication observations after the reported cut fail
verification. The witness reports the admission and publication boundaries it
observed. A capture which finishes between the last external witness write and
the cut has no external acknowledgment. Verification failures retain the
isolated runtime for investigation and retry. Successful verification cleans
up the runtime.

### Read the results

Retain `events.jsonl`, `fixture.jsonl` when present, `report.json` and
`report.md`. The reports record §10.3 limits, measured observations and the
epic's comparison baseline. Missing observations stay open. Combine the
exact-release reports for both architectures with
`./scripts/qualify:cameraagent-silo aggregate`. Use `aggregate --help` for the
report format for independently measured cases.

To stage Wave 4 Track 1 evidence offline, run
`./scripts/qualify:cameraagent-silo export-populated --release-tag "$RELEASE_TAG" --output "$BUNDLE" "$AMD64_REPORT" "$ARM64_REPORT"`
with the native `report.json` files for the same attested release or pinned
development build. Supply
absolute paths to owner-only files and a fresh output path under an owner-only
directory. Include additional native reports as needed. The export writes
`manifest.json` and copies the reports with SHA-256 hashes. Its verdict is
`blocked` with the missing proofs or `fail` with the measured failures.
Complete the evidence and approval records in the
[Wave 4 qualification plan](../silo-qualification/wave4-silo-qualification-plan-1964.md).

Review the centered acceptance evidence, archive and pressure cases,
independent replacement-host evidence and Atlas's fault records before making
a site decision. Record open pipeline reconciliation cases. The product owner
gives the explicit site go-ahead and operations executes production work.

### Pre-beta unattested power-loss qualification

**Pre-beta unattested runs MUST NOT count toward #1975 canary sign-off.**
Use the approved pinned development commit mode for eligible disposable
qualification evidence.

For an authorized disposable trial, build the release assets from a clean
checkout at the approved `development/v1` commit. Set `RELEASE_COMMIT` to the
full SHA and `DEV_VERSION` to a development version such as `0.10.0-dev` or
`0.10.0-dev.3`.

```bash
./scripts/release:assets --commit "$RELEASE_COMMIT" --version "$DEV_VERSION" \
  --output "$RELEASE_DIR" --image-oci "$IMAGE_OCI"
```

Confirm `release.json` records the approved commit and the matching `v`-prefixed
development tag before staging the full asset directory on the rig. Keep that
directory outside the run root.

Add `--pre-beta-unattested` to the installed qualification command. For power
loss, supply the flag to **both** `--phase arm` and `--phase verify`. Use the
same staged release, preserved run root and external witness for verification.
The flag skips GitHub attestation checks. The qualifier still checks the exact
`SHA256SUMS` inventory and every asset hash, the manifest identity, the pinned
CameraAgent and Silo images, the catalog archive, and the disposable ext4/NVMe
and witness requirements. Verification checks the release files again before
starting the retained runtime.

The run state, witness header and reports record `githubProvenance` as
`unattested-pre-beta`, `qualificationMode` as `pre-beta-unattested`, and
`canarySignOffEligible` as `false`. Read the results locally or use
`aggregate --pre-beta-unattested` with reports from the same pinned build.
Keep these exploratory reports in the legacy aggregate.
