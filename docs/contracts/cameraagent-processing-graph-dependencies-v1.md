# CameraAgent processing graph dependency policy

Explicit CameraAgent capture pipelines use schema `cameraagent-capture-pipeline-v2` and
`dependencyPolicy: "reject-enabled-hard-dependent-v1"`. Set the new policy ID
in v2 module configurations and local capture profiles sent to the API.
Installer defaults generation `installer-defaults-3` writes this policy and
requires a CameraAgent image that declares support for that generation.

The node catalog resolves each declared edge from the consumer's configured
input contract and the producer's advertised outputs. The classification can
depend on node options. A node's own `required` setting controls failure
handling during execution. An edge's `required` value controls whether its
producer may be disabled. Edges that cannot be resolved as optional remain
required. The reserved `$raw` source stays available.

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
      "id": "Annotation",
      "alias": "Annotation",
      "enabled": true,
      "dependencies": [
        {"producerId": "Preview", "required": true},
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
      "disabledNodeId": "Preview",
      "blockingDependents": ["Annotation", "LocalStorage", "Telemetry"]
    }
  ]
}
```
