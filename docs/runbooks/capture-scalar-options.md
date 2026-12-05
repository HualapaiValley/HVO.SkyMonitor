# Image quality, telemetry and simulated cloud options

In CameraAgent, open **Operations → Pipeline → Named graphs**. Open a retained
revision and choose **Draft a new revision from this one** to edit the graph.
To edit a single node, choose **Configure** next to it in the revision detail.

| Registered alias | Exact graph step version | Controls and defaults |
| --- | --- | --- |
| `ImageQuality` | `integer-image-statistics-v1` | Enable image quality (`true`), Quality output variant (`image-quality-v1`) |
| `Telemetry` | `cameraagent-step-v2:Telemetry` | Enable telemetry (`true`) |
| `VirtualSkyCloudObservation` | `cameraagent-step-v2:VirtualSkyCloudObservation` | Enable simulated cloud observations (`true`) |

In v2 graphs, the panel's enable switch edits the top-level `enabled` field,
also shown as **Enabled** in the full graph editor. An enabled dependent
requires an enabled producer. To disable a producer, also disable its dependent
nodes or update their inputs in the full graph editor before previewing the plan.

The quality output variant routes the image statistics metadata. Use a trimmed
graph identifier of 1–128 characters without control characters. Update any
variant-specific dependent inputs separately.

Telemetry reports capture samples, metrics and completion logs. A simulated
cloud observation requires valid cloud-scenario provenance matching the
configured VirtualSky scenario and is marked as simulated. Both steps suppress
publication during archived replay.

The editor preserves unknown JSON members and the formatting of untouched
options. An absent option stays omitted when set back to its default. Saving
requires a graph change.

Use **Preview plan** to check the proposed graph, then **Save immutable draft**
to create the draft revision. In **Named graphs**, choose **Validate** and
**Confirm validate** on the draft. On the validated revision, choose
**Review activate** and **Confirm activate**. To restore an eligible retained
revision, choose **Review rollback** and **Confirm rollback** on its row.
Activation and rollback use the expected registry version shown in the
confirmation and take effect at a capture boundary.

Retained captures keep their original graph and product identities.

This covers #1563 as part of #1386.
