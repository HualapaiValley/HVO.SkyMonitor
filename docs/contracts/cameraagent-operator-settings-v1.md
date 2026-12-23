# CameraAgent Operator Settings and API Keys v1

CameraAgent describes each operator setting once, in a catalogue its operations API serves, so the web UI, the
`hvo-sky` command line and its terminal UI build the same forms and apply the same rules. Non-browser clients reach
the operations API with owner-created API keys. This implements section 8 of the
[HVO installation contract](../hvo-install-contract.md) for CameraAgent. The command line is `hvo-sky`
([hvo-sky.md](../runbooks/hvo-sky.md), #1317), which also uses the operations routes `GET info` and `POST restart`
that runbook describes.

## Catalogue

`GET /api/v1/operations/settings/catalogue` returns `schemaVersion` (1) and the groups in display order. Each group
names the store that keeps it, and a group is the unit of one write.

| Group | Settings | Store | Applies |
| --- | --- | --- | --- |
| `site` | `site.observatoryName`, `site.cameraName`, `site.ownerName`, `site.ownerContact` | operator settings file (`CameraAgent:Site`) | at once |
| `location` | `location.latitudeDegrees`, `location.longitudeDegrees`, `location.elevationMeters`, `location.timeZoneId` | protected deployment-location history (a new manual version) | at the next CameraAgent start |
| `sceneContent` | Depth preset, advanced depth values, active constellations and presentation subset | operator settings file (`CameraAgent:SceneContent:Profile`) | sky-map limit at once, capture settings at restart |
| `skyMap` | `skyMap.maximumObjects` | legacy configuration readout | read-only |
| `camera` | `camera.skyLighting` (VirtualSky only) | a new camera revision and a staged rig revision | at the next CameraAgent start |
| `virtualSky` | `virtualSky.rendererCandidateCap` | legacy configuration readout | read-only |
| `schedule` | `schedule.activeRevision` | capture schedule revisions | at the next capture boundary |
| `currentSky` | `currentSky.minimumRefreshSeconds` | operator settings file (`CameraAgent:CurrentSky:MinimumRefreshSeconds`) | at once |
| `orbitalElements` | `enabled`, `requestTimeoutSeconds`, `maximumRetainedSnapshots`, `minimumRetentionHours`, `staleAfterHours` | operator settings file (`CameraAgent:OrbitalElements`) | at the next CameraAgent start |
| `satellitePlanning` | `satellitePlanning.enabled` | operator settings file (`CameraAgent:SatellitePlanning:Enabled`) | at once |
| `timeDataRefresh` | `timeDataRefresh.enabled` | operator settings file (`CameraAgent:SatellitePlanning:TimeDataRefreshEnabled`) | at once |
| `spaceWeather` | `enabled`, `products` | operator settings file (`CameraAgent:SpaceWeather`) | at the next CameraAgent start |
| `transientDetection` | `mode`, `required`, `candidateTimeoutMinutes`, `maximumAttempts`, `starMaximumMagnitude`, `starMaximumResults`, `starSupportRadiusSourcePixels`, `causalSatelliteAssociationEnabled` | operator settings file (`CameraAgent:TransientDetection`) | at the next CameraAgent start |
| `environmentalAcquisition` | `enabled`, `maximumConcurrency`, `queueCapacity`, `sourceTimeoutMilliseconds` | operator settings file (`CameraAgent:EnvironmentalAcquisition`) | at the next CameraAgent start |
| `artifactRead` | `measuredTransientTrailsEnabled` | operator settings file (`CameraAgent:ArtifactRead`) | at the next CameraAgent start |
| `processingGraphs` | `replayMaximumConcurrency`, `replayDeadlineSeconds`, `liveDeadlineSeconds` | operator settings file (`CameraAgent:ProcessingGraphs`) | at the next CameraAgent start |

Use fully qualified keys in writes, such as `processingGraphs.replayDeadlineSeconds`.
Switches use the `Enum` wire strings `"false"` and `"true"`. The catalogue supplies current bounds and defaults.
`spaceWeather.products` takes a nonempty JSON array of distinct approved product names. A saved list replaces
lower-priority entries. A higher-priority setting for the list or any of its entries makes the field read-only.
While the meteor lane is running in `Edge` mode, pause capture and drain active meteor work before staging
`mode: Off` or changing `required` or `candidateTimeoutMinutes`. Restart CameraAgent to apply the staged
meteor policy before resuming capture, or revert the staged changes to their running values. Idle frame history
is preserved when the lane stays in `Edge` mode.

The builder's host inspectors and its shared scene settings editor use these endpoints. Host and scene values
apply across graph revisions. Meteor mode has its GUI control in Automations, linked from the builder.

Every setting carries `key`, `group`, `title`, `description`, `type` (`Integer`, `Number`, `String`, `Enum`, `StringList`),
`nullable`, `minimum`/`maximum` (numbers), `maximumLength` (text), `allowedValues` (enum value, label and
description), `unit`, `default`, `readRole` and `writeRole`, `safety`, `application`, `appliesAfterRestart`, `secret`
and, for a settings-file setting, its host `configurationKey`.

- **Roles.** The local owner and an OIDC browser `Admin` can read and write settings. An OIDC browser `Viewer`
  can read settings and run compute-only previews. Viewer reads report `canWrite: false` and withhold the
  owner contact if it contains the owner sign-in address. The site settings API does not return a settings file path.
  API keys grant their configured `Read` or `ReadWrite` rights. Keycloak bearer authorization uses the
  read and write scopes independently, with the existing `Admin` override.
- **Safety.** `Descriptive` (labels and what a page shows; capture never reads it), `CaptureOutput` (changes what future
  captures record) or `CaptureGeometry` (changes the location and time basis future captures are stamped with).
  Captures already taken never change.
- **Application.** `Immediate`, `NextCaptureBoundary` or `Restart`; `appliesAfterRestart` is true only for `Restart`.
- **Secret.** No setting is secret today. A secret setting would be write-only and never returned.
- An `Enum` whose catalogue `allowedValues` is null lists its current values with each read of the values
  (`schedule.activeRevision` lists the active, draft and recent revisions).

The installer owns deployment paths, listeners and credentials.

## Values

`GET /api/v1/operations/settings` returns every group; `GET /api/v1/operations/settings/{group}` returns one. A group
carries its opaque `version`, `canWrite` and `readOnlyReason`. Each setting carries `value` (the value in effect),
`isSet`, `source`, `sourceDetail`, `canWrite`, `readOnlyReason`, `pendingValue` (saved but not in effect yet), `problem`
(a stored value the host cannot use) and, for a state-dependent enum, `allowedValues`.

`source` is one of `SettingsFile`, `Environment`, `SecretsDirectory` (installer key-per-file), `CommandLine`,
`AppSettings` (the image's `appsettings*.json`), `Host`, `Installation` (the installer-configured camera name, shown
until the settings file has a site profile), `Default`, `DeploymentLocation`, `RigRevision`, `ScheduleRevision` or
`Unavailable`. A settings-file setting that an environment variable, secrets file, command line or other source above
the settings file supplies is read-only here, with the reason naming that source: saving it in the file would have no
effect.

## Writes

`PUT /api/v1/operations/settings/{group}` with `{ "expectedVersion": "<the group's version>", "values": { "<key>":
<value> }, "reason": "<optional, at most 512 characters>" }`. Settings left out keep their value; `null` clears a
nullable setting, so its default or fallback applies. A location change may send any of its four values; the rest
keep the coordinates that govern the next start. The reason and an optional `Idempotency-Key` header (at most 128
characters) are recorded with a location or schedule change; a settings-file change records the actor and keys.

Every value is validated against the catalogue before any store sees it, and the group's store then checks the
caller's version atomically, so a change made in between — including a hand edit of the settings file — is never
overwritten. For location and schedule commands, retrying the original request with its original `expectedVersion`
and `Idempotency-Key` resolves the durable replay before checking for a fresh version conflict. Omitted location
fields keep the coordinates resolved for the original command, even after later changes. Reusing the key with
different durable content is refused by the store. A successful replay returns the successful status with the group
as it is now and never reapplies the old state. The location store's replay window is its 500 retained commands.

| Result | Status | `code` |
| --- | --- | --- |
| Saved and in effect, unchanged, or saved for the next start | 200, `status` `Applied`, `Unchanged` or `PendingRestart`, the group, and `recorded` steps | |
| A value or the request is invalid | 400 validation problem, `errors` keyed by setting | `settings.invalid` |
| The group changed since `expectedVersion` was read, or its state refused the change | 409, the group as it is now | `settings.conflict` |
| A setting cannot be changed here (overridden, not applicable, a change awaiting restart) | 409, `settings` reasons | `settings.readOnly` |
| No such group | 404 | `settings.notFound` |
| The store could not be read or written | 503 | `settings.unavailable` |

Refusals never echo a submitted value. A browser session must send an antiforgery token with a write; an API key
needs none, because it travels only in the `Authorization` header, which a browser never adds to a cross-site
request.

## Scene content

The shared editor is available in the builder's Projected scene and Scene layer
inspectors and at **Pipeline → Scene settings** (`/operations/pipeline/scene-settings`).
Write it with `PUT /api/v1/operations/settings/sceneContent`. Use the group
version from a read. A write resolves one profile and records it atomically in
the operator settings file. The configuration provider loads it as one
JSON-encoded string so a reload replaces the whole profile, including explicit
empty lists.

| Key suffix under `sceneContent` | JSON type and meaning |
| --- | --- |
| `depthPreset` | `Fast`, `Standard`, `Deep`, `Exhaustive`, `Custom` |
| `skyMapMaximumObjects` | Integer, 1–5000 |
| `virtualSkySelection` | `Ranked` or `Exhaustive` |
| `virtualSkyMaximumMagnitude` | Number, −30 to 30 |
| `virtualSkyMaximumCandidates` | Integer, 1–100000 |
| `projectedSceneMaximumMagnitude` | Number, −30 to 30 |
| `projectedSceneMaximumResults` | Integer, 1–10000 |
| `maximumLabelMagnitude` | Number, −30 to 30 |
| `constellationPreset` | `None`, `Installer`, `Northern`, `All`, `Custom` |
| `constellationIds` | JSON array of unique IAU abbreviations, case insensitive on input |
| `presentationConstellationIds` | JSON array of unique IAU abbreviations, or null to use the active set |

A named preset fills its related fields. Explicit values in the same request
override the preset fields. Reads identify presets by their resolved values.
`Custom` keeps the advanced values supplied or already saved. The active ID
list also drives VirtualSky. The presentation layer draws the intersection of
the active set and its optional subset. An empty intersection draws zero
figures. An explicit empty active list selects None.

`POST /api/v1/operations/settings/sceneContent/preview` accepts a JSON object
keyed by full setting names and returns the resolved limits, installed catalog
matches, eligible figure IDs, relative cost, and whether the proposal changes a
restart-bound value. An empty object previews the saved or running profile.
Catalog counts are estimates before geometry, horizon and exposure sensitivity.

The group includes `sceneContent` metadata with the running pipeline and
VirtualSky constellation IDs, the running and saved presentation subset, and
`restartRequired`. Before the first save, it identifies values read from
legacy configuration. The two legacy groups stay readable for existing clients.
A successful receipt includes the latest group and the recorded profile step.
If capture settings differ from the running profile, the group reports a
pending restart. An unchanged repeat can still report an existing pending
restart in the group. New captures after restart bind the effective processing
settings to their graph revision.

## API keys

The signed-in site owner creates, lists and revokes keys at `/Account/Manage/ApiKeys`. A key has one access level:

- `Read` satisfies the operations read policy.
- `ReadWrite` satisfies the operations read and mutate policies.

A key never satisfies owner bootstrap, key management, the account pages, the web UI, the Blazor circuit or
`/api/internal/*`. There is no key-management API; a key cannot create, list or revoke keys.

- **Format.** `hvo_sky_` + a 16-character public key identifier + `_` + 256 random bits in base64url (68 characters).
  The identifier is safe to show and log; the prefix lets secret scanners recognise a leaked key.
- **Transport.** Only `Authorization: Bearer <key>`, and only under `/api/v1/operations`. A key in a query string,
  another header or another scheme is never accepted. Elsewhere the header is ignored and the session decides.
  Under the operations path, the literal, case-sensitive `hvo_sky_` prefix at the start of an `Authorization`
  value or after any character outside the token alphabet counts as presenting a key, under any scheme. Token
  characters are ASCII letters, digits, `-`, `.`, `_`, `~`, `+` and `/`; a prefix embedded in an unrelated token,
  such as `abc.hvo_sky_x.def`, does not count. Quoting, `=`, `:` and `;` do count as boundaries.
  A presented key decides the request alone: a session cookie on the same request is ignored. Exactly one
  `Authorization` value containing a valid `Bearer <key>` credential is required; embedded whitespace, trailing
  junk, quoted keys, malformed separators, comma-coalesced values, duplicate values and a key under another scheme
  or raw in the header receive the same generic 401 as a bad key. Basic credentials and unrelated bearer tokens
  without a key-prefixed token are left to the session as before.
- **Storage.** The local identity database keeps each key as an authentication token of the owner account: the
  identifier, the SHA-256 of the whole key, the access level, the label and the creation time. The key itself is shown
  once, in the response that creates it (`Cache-Control: no-store`), and is never stored or logged. The identity
  schema already has this table, so keys add no migration.
- **Validation.** A presented key must have the exact format before it is looked up; the stored hash is compared in
  constant time. An unknown identifier, a wrong secret and a revoked key are refused alike with `401` and
  `WWW-Authenticate: Bearer error="invalid_token"`. The key's principal is its owner account with the account's current
  security stamp, so the same site-owner checks apply as for the session: a key stops working while the owner must
  replace a temporary password, and when the account stops being the configured owner.
- **Audit.** Creation and revocation are logged with the key identifier and owner (events 4190 and 4191). A rejected
  key is logged at Warning with the reason, the key identifier when the key is well formed, the remote address and the
  path, never the key (4193). A key-authenticated change is logged at Information with the identifier, access, method
  and path (4194); a read at Debug (4195). `camera_agent.api_key.authentications` counts keys by outcome.
- **Limits.** At most 20 keys per owner; labels are 1 to 64 characters without control characters.
- **Revocation and rotation.** Revoking deletes the record; the key fails at its next request. Rotation is
  make-before-break: create a new key, move each client to it, then revoke the old one. Owner password recovery
  through `owner.sock` revokes every key in the same transaction (event 4192), because recovery answers a lost or
  exposed password.
