# Cloud assessment options

In CameraAgent, open **Operations → Pipeline → Named graphs**. Open a retained
revision, then choose **Draft a new revision from this one**. Open the
**Cloud assessment** panel. The direct link
`/operations/pipeline/graphs/new?section=cloud-assessment#cloud-assessment` starts
from the active graph. If the node is absent, the editor prompts you to add
`CloudAssessment` with an explicit `Raw` or `Calibrated` image dependency.

The shared Processing catalog describes CameraAgent's registered alias
`CloudAssessment` at exact step version `comparative-tiled-transmission-v1`.
The shared recipe is `cloud-assessment`, semantic version `1.0.0`,
implementation `comparative-tiled-transmission-v1`.

| Control | Default | Bounds and meaning |
| --- | --- | --- |
| Enable cloud assessment | `true` | Edits the v2 node's top-level `enabled` field. Enabled dependents require an enabled producer. |
| Assessment output variant | `cloud-assessment-v1` | Trimmed graph identifier of 1–128 characters without control characters. Update variant-specific dependent inputs separately. |
| Grid columns | `16` | Integer, 1–64. Columns must fit the input image width. |
| Grid rows | `12` | Integer, 1–64. Rows must fit the input image height. The grid supports up to 4096 tiles. |
| Transmission threshold | `850000` millionths | Integer, 1–999999. A valid tile is cloudy when its transmission is below the threshold. The default corresponds to 0.85. |
| Minimum reference signal | `64` ADU | Integer, 0–65535. Minimum clear-reference signal above black level. |
| Minimum samples per tile | `16` | Integer, 1–2147483647. A valid tile needs at least this many accepted samples and nonzero reference variance. Coverage is unavailable when no tile is valid. |
| Maximum saturated fraction | `100000` millionths | Integer, 0–1000000. Exceeding this fraction of all considered samples marks the assessment contaminated. The default corresponds to 10 percent. |
| Include cloud tile mask | `true` | Includes the row-major tile mask for quantified assessments. Region evidence is recorded regardless of this setting. |

Configure `options.clearReferenceManifestPath` in the graph JSON. CameraAgent
resolves the configured name to retained Silo evidence. See the
[clear-reference provisioning runbook](cameraagent-cloud-profile.md#clear-reference-provisioning).
Comparison requires compatible linear `Mono16` or `BayerRggb16` layouts, valid
matching black and white levels, matching integration, and matching capture
compatibility identities. Missing or incompatible references yield null
coverage with `cloud.missing-clear-reference` or
`cloud.incompatible-clear-reference`. A corrupt manifest or payload fails the
node. Excess saturation or detected precipitation marks the assessment
contaminated. Daylight or insufficient support leaves coverage unavailable.
When coverage is quantified, missing, stale, or contradictory precipitation
evidence sets assessment quality to degraded.

These controls affect assessment metadata. The editor preserves JSON members
outside these controls and the formatting of untouched values. An absent
option stays omitted when set back to its default. Saving requires a graph
change.

Use **Preview plan** to check the proposed graph, then **Save immutable draft**
to create the draft revision. In **Named graphs**, choose **Validate** and
**Confirm validate** on the draft. On the validated revision, choose
**Review activate** and **Confirm activate**. To restore an eligible retained
revision, choose **Review rollback** and **Confirm rollback** on its row.
Activation and rollback use the expected registry version shown in the
confirmation and take effect at a capture boundary.

Silo retention governs the availability of inputs for reconstructing prior
products.

This covers #1565 as part of #1386.
