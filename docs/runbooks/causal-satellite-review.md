# Review a causal satellite association

Open **Detected events**, select a candidate, and go to **Orbital match evidence**. Each entry belongs to the candidate measured in the raw shutter interval shown. Capture context can include earlier exposures and later centered refinements. The association uses the causal detector receipt and its reserved observation.

## Read an assessment

Select an assessment by its identity and recorded availability. Original availability reports the knowledge cutoff at raw admission. Retrospective availability reports the original cutoff, the selected assessment cutoff, and when its time data was available. An unknown availability pin stays unknown. Page order follows immutable identities and has no chronological meaning.

**Pending** means the extraction is queued. **Dropped** records admission at capacity. **Failed** records a failed job. **Absent** means there is no recorded work or assessment for the verified extraction. **Unavailable** means the required evidence could not be read or verified. A completed assessment can itself report unavailable inputs or an unidentified candidate. Disabling association preserves access to retained assessments and decisions.

Inspect the ranked catalog objects, plausible count, score separation, path and endpoint errors, relative length error, and uncertainty components. Scores use a millionths scale. An ambiguous result retains the competing tracks. Turn on **Measured streak** and **Predicted geometry** separately. The measured line uses the authenticated detector-to-raw transform. Prediction segments use topocentric samples projected through the pinned measured fit into the same exposure's readout pixels. The view identifies the raw preview or uses a labeled readout grid. A missing product, segment, snapshot or fit leaves the assessment readable and explains the unavailable layer.

**Likely satellite** describes geometric compatibility. Optical identification also depends on image evidence, timing, astrometry and orbital coverage. Direction and angular speed can remain unknown from an integrated streak. An orbital intersection supplies neither measured brightness nor demonstrated visibility. An unmatched streak is **unidentified within available coverage**. TLE and OMM elements describe an orbit at an epoch. Compare the selected record's epoch age across the shutter, its freshness, source validity and snapshot pin. A recent download can contain old elements. Stale records, incomplete coverage, illumination changes and unknown orbit error limit the conclusion. See the [association model](../contracts/causal-satellite-association-v1.md#capture-and-assessment-identity) and [retained prediction products](capture-satellites.md#products-and-presentation).

## Record or revisit a decision

Choose **Confirm** and a retained alternative, **Dispute**, or **Needs review**, then enter the reason. The server records the authenticated owner's identity and UTC. Choose a predecessor to supersede one specific decision. Independent decisions can coexist. Open an assessment again to see its decisions, including predecessors and track selections. Decisions append to history. The machine result, raw pixels, event classification and notification policy keep their original authority.

Production currently emits only `OriginalAvailability` prediction input packets. Production of retrospective reassessment packets is tracked in [#530](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/530).

When a retrospective input packet is available, supply its SHA-256 identity along with those of the retained prediction result and accepted solution for that capture. The host verifies the raw source, causal extraction, all ordered observation IDs, packet, snapshot, shutter, readout and fit before submitting the batch. A successful result opens its immutable assessment. Missing inputs produce an unavailable result. Review performs local reads of selected products. Provider refresh and full-hardware qualification are separate operations.

## Operations API

Use the base route `/api/v1/operations/transients/{candidateId}/causal-satellite`. Read routes use the existing operations-read policy. Writes require operations-mutate access. A browser session must include the valid antiforgery header configured by the host. An owner read-write API key can send its bearer credential directly.

| Method | Relative route | Result |
| --- | --- | --- |
| GET | `/assessments` | Work state, availability summaries, next cursor and whether new work is enabled |
| GET | `/assessments/{sha256}` | Exact candidate, ranked alternatives, residuals, provenance and layer availability |
| GET | `/assessments/{sha256}/corrections` | Candidate-specific decisions and predecessors |
| POST | `/assessments/{sha256}/corrections` | Recorded decision, including server-assigned time and actor |
| POST | `/assessments/{sha256}/reassessments` | Assessment SHA-256 for the selected retrospective inputs |

Both collections accept `pageSize` from 1 to 25 (default 10) and the returned opaque `cursor`. Each page scans a bounded number of journal entries. Follow `nextCursor` even after an empty page, until it is null. A cursor belongs to its candidate and collection. Send uppercase hexadecimal SHA-256 values.

For example, this decision requests further review of two plausible tracks.

```json
{
  "correctionId": "d8d17799-d65b-40dd-b012-cb96206c4af6",
  "decision": "needs-review",
  "reason": "Two retained tracks fit the streak.",
  "trackSha256": null,
  "supersedesCorrectionId": null
}
```

Reuse the correction ID and identical content when retrying. Changed content or a second successor to the same predecessor returns HTTP 409. Confirm requires a retained track on that candidate. A reassessment body has three string fields, `evidenceSha256`, `predictionSha256`, and `solutionSha256`. HTTP 400 identifies invalid input or failed session antiforgery, 401/403 identifies access failures, 404 identifies an unknown or mismatched candidate/assessment, and 503 reports unavailable evidence. Disabled writes and a busy reassessment return 409.
