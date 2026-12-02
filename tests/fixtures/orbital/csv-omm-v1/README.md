# Retained ISS CSV/OMM capture fixture

The orbital elements for NORAD 25544 come from US Space Force / Space-Track
public GP data distributed by CelesTrak. The source is the ISS row in the
[retained October 2026 snapshot](../../orbital-prediction-v1/virtual-camera/snapshots/six-facts/manifest.json).
The fixture transcribes its OMM fields to `source.csv` offline. The UTC in
the manifest records the original retrieval. Coverage is limited to this row.

`manifest.json` pins the fixture CSV bytes and the normalized `records.json`.
The fixture parser and normalizer identities describe this offline mapping.
CameraAgent's archive integration test installs all three files, predicts
the five-second exposure from the local store and checks the replay checksum
after restart with a changed rig and site.

## Active-group sample

`active-sample.csv` transcribes the approved `six-facts` and `two-starlinks`
subsets of the same retained CelesTrak active-group response from
2026-10-19T17:28:18.8642600Z. Credit US Space Force / Space-Track and CelesTrak.
The 1,430-byte sample has SHA-256
`A785D7D4372B7F38F6B8B14B372CBB6A43C2AA6626F914090D22481F86E90F75`.
It retains eight distinct catalog IDs, spanning near-Earth and deep-space
periods, several inclinations, and a six-digit ID. Other active-group rows
are outside its coverage. The component test normalizes these CSV/OMM fields
through CameraAgent's CelesTrak GP normalizer. The original source and terms
are pinned in the two manifests.
[Six-facts manifest](../../orbital-prediction-v1/virtual-camera/snapshots/six-facts/manifest.json)
· [Two-Starlinks manifest](../../orbital-prediction-v1/virtual-camera/snapshots/two-starlinks/manifest.json)
