# Weather and cloud overlay options

In the ordinary **Current sky** view, find **Edit weather and cloud overlay**
under **Scene evidence → Diagnostics**. The shortcut
`/operations/pipeline/graphs/new?section=weather-cloud-overlay#weather-cloud-overlay`
starts a draft from the active graph. If that graph lacks an overlay node, the
editor shows the inputs required to add it. To start from a retained revision,
open **Operations → Pipeline → Named graphs**, open the revision, and choose
**Draft a new revision from this one**.

The shared Processing catalog describes registered alias `WeatherCloudOverlay`
at exact graph step version `weather-cloud-overlay-v1`. The shared recipe is
`weather-cloud-overlay`, semantic version `1.0.0`, implementation
`weather-cloud-overlay-v1`.

| Control | Default | Bounds and meaning |
| --- | --- | --- |
| Enable weather and cloud overlay | `true` | Edits the v2 node's top-level `enabled` field. |
| Artifact recipe label (`recipeVersion`) | `weather-cloud-overlay-v1` | Non-whitespace text stored as the artifact's recipe label. The step uses the implementation above. |
| Overlay output variant | `weather-cloud-overlay-v1` | Trimmed graph identifier of 1–128 characters without control characters. Update variant-specific dependent inputs separately. |
| Cloud boundary thickness | `1` px | Integer, 1–8 px. Applies to the borders of cloudy tiles marked in the assessment mask. |
| Show weather and cloud labels | `true` | Draws cloud coverage or unavailability, assessment quality, and precipitation status. |
| Maximum label length | `32` characters | Integer, 0–128 per label. The recipe truncates each status label to this limit before rendering. Zero hides text. |

An enabled overlay requires an explicit `Preview` or `AnnotatedPreview` input
and metadata from `CloudAssessment`. Its output is a packed `AnnotatedPreview`.
Keep both input producers enabled while the overlay is enabled.

The overlay applies these display controls to a copy of the input preview using
the assessment's grid and status. The editor preserves unknown JSON members and
the formatting of untouched options. An absent option stays omitted when set
back to its default. Saving requires a graph change.

Use **Preview plan** to check the proposed graph, then **Save immutable draft**
to create the draft revision. In **Named graphs**, choose **Validate** and
**Confirm validate** on the draft. On the validated revision, choose
**Review activate** and **Confirm activate**. To restore an eligible retained
revision, choose **Review rollback** and **Confirm rollback** on its row.
Activation and rollback use the expected registry version shown in the
confirmation and take effect at a capture boundary.

Silo retention governs the availability of inputs for reconstructing prior
products.

This covers #1564 as part of #1386.
