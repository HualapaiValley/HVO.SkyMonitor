# Opt-in measured stellar associations

`MeasuredStellarAssociations` measures retained **linear raw** Mono16/CFA
samples against that capture's own projected scene and emits compact typed
Metadata. It does not fit a calibration. The explicit downstream
[measured astrometry recipe](measured-astrometry.md) consumes the retained product
for bounded post-admission fitting. Shipped profiles do not enable either recipe.
The [#1541 protocol](../validation/issue-1541-producer-protocol.md) defines the
bounded software acceptance, configuration and exclusions.

An explicitly selected graph can add the node after `ProjectedScene`:

```json
{
  "steps": [
    { "type": "ProjectedScene", "id": "scene", "order": 15, "dependsOn": ["$raw"] },
    { "type": "MeasuredStellarAssociations", "id": "measured", "order": 16, "dependsOn": ["scene"] }
  ]
}
```

This is a fragment, not a complete profile. Label consumers must explicitly
depend on scene and measured product. Missing, mismatched or ineligible facts
suppress stellar labels. Expected-position diagnostics are separate opt-in;
their complete marker is retained or the diagnostic label is suppressed.
Catalog predictions never assert detections. Solar-system and curated catalog
presentation retain their own semantics.

Products bind raw capture/artifact/descriptor/recipe/layout, scene identity,
projection geometry identity hash (covering observer, refraction, coordinate
convention, optical projection, and image transform) and scene effective UTC
epoch (so cross-scene reuse enforces matching static projection geometry plus a
physically grounded 0.5 px worst-case sidereal sky-motion epoch tolerance),
catalog version/checksum, calibration/projection/astronomy
algorithms, measurement settings/reconstruction and association/label-policy
settings. CameraAgent publication and replay preserve these facts. Scene payload
checksum and scene content identity are distinct. Replay rejects a mismatched
checksum or identity.

## Scene-overlay labels

The current scene layer is `SceneStylePresentationLayerV1`. Its label policy
suppresses unmeasured stars and point-source planets when expected-position
diagnostics are off. Resolved Sun and Moon discs keep their labels according
to their own presentation rules. Retained products record their producer
and algorithm identities.

## Acceptance source map

#1540 merged the implementation. #1541 verified acceptance on the revisions
recorded in its results.

| Boundary | Current owners and executable acceptance |
| --- | --- |
| Compact schema/identity/recipe, linear producer | Processing contracts/recipe; `MeasuredStellarAssociationRecipeTests`, identity tests |
| Policy, labels and expected markers | Processing associator/policy and Imaging formatter; `StellarLabelPolicyTests`, `ExpectedPositionLabelOutputTests`, `PresentationResolvedFootprintTests` |
| Actual final pixels and durable edge publication/replay | CameraAgent.Common step/adapter/store; `MeasuredAssociationDurabilityTests`, `MeasuredStellarAssociationAcceptanceTests` |
| v1/v2 scene, measured star outside resolved disk | CameraAgent adapter and pixel output, `ResolvedSceneMeasuredLabelTests` |

> Historical acceptance for the retired LogicHost ingest, runner services, and
> SQL graph is recorded in the [pre-retirement source map](https://github.com/HualapaiValley/HVO.SkyMonitor/blob/66e6aa237b40c70342815af6e2511122daa56bb6/docs/runbooks/measured-stellar-associations.md#acceptance-source-map).

The [results](../validation/issue-1541-producer-results.md) retain exact revisions,
commands, receipts, coverage and separate PR1190/PR1549 finding histories.
This candidate does not qualify physical/native targets or wider #526 accuracy.
