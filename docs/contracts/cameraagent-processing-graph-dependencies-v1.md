# CameraAgent processing graph dependency policy

Explicit CameraAgent capture pipelines use schema `cameraagent-capture-pipeline-v2` and
`dependencyPolicy: "reject-enabled-hard-dependent-v1"`. Set the new policy ID
in v2 module configurations and local capture profiles sent to the API.
Installer defaults generation `installer-defaults-4` writes this policy and
requires a CameraAgent image that declares support for that generation.
CameraAgent can still load beta.1 configuration files and retained SQLite
revisions that carry `reject-enabled-dependent-v1`. It applies the
hard-dependent policy while preserving the stored bytes and verifying their
checksums. Plans loaded from older configurations report the applied policy
and omit retired presentation nodes and their unavailable inputs. The bound
pipeline's policy is part of the raw processing-profile
hash. Historical replay retains its original identity, while a capture bound
to a revision using the new policy hashes that policy ID. New pipeline previews,
graph revisions, and schedule proposals require `reject-enabled-hard-dependent-v1`.

The node catalog resolves each declared edge from the consumer's configured
input contract and the producer's advertised outputs. The classification can
depend on node options. A node's own `required` setting controls failure
handling during execution. An edge's `required` value controls whether its
producer may be disabled. Silo (`Storage`) and `Telemetry` treat inputs from
`MeasuredAstrometry` producers configured with `required: false` as
supplementary, so those edges are optional. Edges that cannot be resolved as
optional remain required. The reserved `$raw` source stays available.

## Preview

`POST /api/v1/operations/pipeline/preview` accepts a local capture `profile`
and its `basisRevisionId`. The response includes the applied policy ID and
a `nodeCatalog` describing declared edges by producer ID, including optional
edges whose producer is disabled. A successful preview also returns
`desiredNodes` and `effectiveNodes`. Desired configuration and the canonical
graph declaration retain the edge so it can be restored by re-enabling the
producer. The effective graph omits the disabled producer and its optional
edges. The consumer continues using its remaining inputs.

```json
{
  "dependencyPolicy": "reject-enabled-hard-dependent-v1",
  "nodeCatalog": [
    {
      "id": "ScenePresentation",
      "alias": "SceneStylePresentationLayerV1",
      "enabled": true,
      "dependencies": [
        {"producerId": "ProjectedScene", "required": true},
        {"producerId": "MeasuredStellarAssociations", "required": false}
      ]
    }
  ]
}
```

## Disable conflicts

Preview and graph revision creation return HTTP 422 when an enabled node
requires a disabled producer. Schedule preview and profile staging use the
same response for this conflict. Each `conflicts` entry names a disabled
producer and its enabled downstream dependents reached through required
edges. Optional edges end this traversal. Enable the producer or disable all
of its blocking dependents before submitting the candidate. A missing producer
ID remains a validation error even for an optional input.

```json
{
  "title": "Enabled processing nodes require disabled inputs.",
  "status": 422,
  "code": "processing-graph.disabled-required-dependency",
  "dependencyPolicy": "reject-enabled-hard-dependent-v1",
  "conflicts": [
    {
      "disabledNodeId": "Calibration",
      "blockingDependents": ["CalibratedPreview", "LocalStorage", "Preview", "RollingCombination", "Telemetry"]
    }
  ]
}
```
