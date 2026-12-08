# Pipeline builder browser evidence

The Playwright test opens the shipped pipeline builder in an isolated CameraAgent
Kestrel fixture with installer defaults version 5 and three enabled automation
definitions. The fixture pins the real `NightlyPreview` recipe, output variant,
and rig. The test checks the canvas links against
`GET /api/v1/operations/automations/usage` and follows a warning link to its
focused Automations card.

## Capture

Run from the repository root on Linux ARM64 with .NET SDK 10.0.402. The Kestrel
fixture uses the shipped durable Silo storage path, which requires Linux.
Use the test project's Playwright driver to install Chromium if its revision
is missing. The [screenshot receipt](screenshot-receipt.json) lists the 11
filenames, SHA-256 checksums, and viewport.

```bash
mkdir -p /tmp/hvo-s4
chmod 0700 /tmp/hvo-s4
export TMPDIR=/tmp/hvo-s4 MSBUILDDISABLENODEREUSE=1
project=tests/HVO.SkyMonitor.CameraAgent.AcceptanceTests/HVO.SkyMonitor.CameraAgent.AcceptanceTests.csproj
flock /tmp/hvo-heavy-gate.lock dotnet build "$project" -c Release -warnaserror -p:UseSharedCompilation=false
playwright=tests/HVO.SkyMonitor.CameraAgent.AcceptanceTests/bin/Release/net10.0/.playwright
"$playwright/node/linux-arm64/node" "$playwright/package/cli.js" install chromium
HVO_PIPELINE_BUILDER_SCREENSHOTS="$PWD/docs/validation/pipeline-builder-2396" \
  flock /tmp/hvo-heavy-gate.lock dotnet test "$project" --no-build -c Release \
    -p:UseSharedCompilation=false --filter 'FullyQualifiedName~PipelineBuilderUsesInstallerDefaultsAndRealAutomations'
```

The test writes PNGs only when `HVO_PIPELINE_BUILDER_SCREENSHOTS` is set.
The receipt checksums cover the committed PNG bytes. Two consecutive runs
produced identical PNGs on the capture platform. Fonts and rasterization can
differ between platforms.

## Acceptance audit

| # | Requirement | Evidence |
| --- | --- | --- |
| 1 | Builder replaces the old editor | The new route and escaped `from`, `node`, and `section` links are exercised. The source search found no old node routes. |
| 2 | New graphs use the current installer default | The test compares the embedded JSON with the version 5 fixture and checks the graph exported from the canvas. |
| 3 | Locked spine and six optional slot types | Builder tests verify spine order and slot restrictions. Shot 01 shows the default lanes. |
| 4 | Module palette, Splitter, and typed inspectors | Builder tests check palette membership, descriptors, and Splitter fan-out. Shots 02 and 04–07 show the palette and inspectors. |
| 5 | Presentation group and overlap validation | Shot 03 shows the prior layer connection. Playwright imports overlapping layers and checks that saving is disabled. Shot 09 shows the independently tested hard-dependency conflict. |
| 6 | Unsupported modules ignored on load | Shot 10 shows an ignored retired module and the restored spine. The operator must acknowledge the repair before saving. |
| 7 | Host modules save through settings | Playwright verifies the Orbital Elements settings PUT. Shot 07 shows its scalar settings and dependency hint. |
| 8 | Read-only scheduled product usage and links | Shots 01 and 08 show the three real usage links and the warning for disabling the pinned still source. Playwright also changes the output variant and follows the warning link. |
| 9 | Approximate overlay preview | Shots 05 and 06 show the label and rendered Canvas2D previews. The overlay test exercises all six preview kinds. |
| 10 | Exposure and cadence stay with Capture Schedule | Builder tests check the graph for capture controls. The Raw Frame inspector describes the schedule boundary. |
| 11 | CLI and F2 parity | CLI integration tests exercise graph export, preview, and the revision lifecycle against CameraAgent. The F2 test stages a host-module scalar through the settings API. Interactive terminal graph editing is tracked in [#2428]. |
| 12 | Eleven Playwright screenshots | The receipt records the Chromium captures at 1440 × 900 CSS pixels with device scale 1. |

[#2428]: https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2428
