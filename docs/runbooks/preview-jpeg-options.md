# Preview and JPEG scalar settings

In CameraAgent, open **Operations → Pipeline → Named graphs**. Open a retained
revision and choose **Draft a new revision from this one** to edit the graph.
To edit a single node, choose **Configure** next to it in the revision detail.

`Preview`, `CalibratedPreview`, and `CombinedPreview` produce packed previews.
The panel shows the recipe implementation selected by the draft options.
**Enable preview** defaults to `true` and edits the v2 node's top-level
`enabled` field. **Artifact recipe label** (`recipeVersion`) defaults to
`mono16-asinh-v2` and labels the retained artifact. The **Preview output variant**
defaults to `default`, `calibrated-preview`, or `combined-preview`, respectively.
Use a trimmed graph identifier of 1–128 characters without control characters.
Update any variant-specific dependent inputs separately.

When `fixedTransfer` is absent or null, the `encoded-preview-v1` implementation
uses **Black percentile** (default 0.5, range 0–0.999999), **White percentile**
(default 0.9999, range 0.000001–1), and **Asinh strength** (default 4, range
0.01–1000). Percentiles are fractions, and black must be less than white.
The stretch applies to `Mono16` and `BayerRggb16` inputs. The recipe copies
`Mono8` and `Rgb24` inputs into packed output.

A `fixedTransfer` object selects the `fixed-preview-v1` implementation. The
panel edits the nested **Fixed black level**, **Fixed white level**, and
**Fixed gamma**. Black and white levels range from 0 to 65535, with black less
than white. Gamma ranges from 0.1 to 10. These values are finite numbers.
Omitted members use the defaults of 64, 4095, and 2.2, respectively. Use the
input's native sample scale, such as 0–255 for 8-bit input. The existing JSON
selects the transfer mode, and the panel edits only the fields for that mode.

`JpegEncoding` uses `packed-jpeg-v1` to encode a packed `Preview` or
`AnnotatedPreview` dependency. Its source role defaults to `AnnotatedPreview`.
**JPEG quality** defaults to 80 and accepts integers 1–100. The
**JPEG output variant** defaults to `annotated-final-jpeg` and follows the same
graph identifier rules as preview variants.

**Maximum JPEG dimension** (`maximumDimension`) defaults to no limit. Enter an
integer from 1 to 16384 pixels to downsample images whose longest side exceeds
the limit before encoding. To clear an existing limit, blank the field or
choose **Use original dimensions**. Clearing a numeric limit writes explicit
JSON null. Clearing an already null or omitted limit preserves its original
JSON representation. All three shared recipes have semantic version `1.0.0`.

The editor preserves unknown members, including nested members, and the
spelling and formatting of unedited values. Returning an absent value to its
default leaves the member omitted. Saving requires a graph change.

Use **Preview plan** to check the proposed graph, then **Save immutable draft**
to create the draft revision. In **Named graphs**, choose **Validate** and
**Confirm validate** on the draft. On the validated revision, choose
**Review activate** and **Confirm activate**. To restore an eligible retained
revision, choose **Review rollback** and **Confirm rollback** on its row.
Activation and rollback use the expected registry version shown in the
confirmation and take effect at a capture boundary.

Silo retention governs the availability of inputs for reconstructing prior
products.

This covers #1567, #1622, and #1625 as part of #1386.
