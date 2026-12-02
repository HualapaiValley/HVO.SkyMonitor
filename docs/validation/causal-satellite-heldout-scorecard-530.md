# Causal satellite held-out scorecard for #530

## Frozen protocol

Cohort `530-s8-heldout-v1` has 20 declared evaluation rows. The scoring unit is one shutter under one specified forecast. The rows include deliberately shared captures to isolate the effect of changing a forecast. The target is a one-second, 512 × 512 native linear Mono16 frame starting at 2026-10-23 03:00:00 UTC. The two preceding shutters start at −10 and −5 seconds. Camera, exposure, seeded sensor noise, injected signals and independent forecast paths are fixed in the test manifest. Slice 3 and the exploratory Processing fixtures use other acquisitions. The inherited camera geometry and production extraction profile are shared infrastructure. All sensitivity and association settings used by production predate this cohort.

The cohort fingerprint is SHA-256 of the UTF-8 output of `OrbitalContract.SerializeCanonical` over the cohort ID, start, exposure, rig, clock, dataset, ordered case specifications (including the private scoring key) and ordered N−2, N−1, N raw payload SHA-256 triples. Results and execution times are outside this identity.

## Predeclared endpoints

Each rate has one opportunity per eligible row. The four acceptance gates apply to the point estimates. The fixed per-stratum counts and individual expected outcomes also gate the evaluation.

| Endpoint | Numerator k | Denominator n | Acceptance |
| --- | --- | --- | --- |
| Detection recall | Rows with a measured candidate whose two endpoints fall within 2 sensor pixels of the two injected endpoints, in either order | All injected optical streaks, including meteors, aircraft and the below-floor injection | ≥ 15/16 |
| End-to-end match recall | Rows with that measured streak assessed as LikelySatellite and the top plausible track pinned to its true catalog identity | All optical satellite injections, including detector misses, ambiguous alternatives, bad geometry and unavailable predictions | ≥ 5/12 |
| False-match rate | Rows with any plausible satellite alternative on any detected candidate | All meteor, aircraft-like and control rows, including empty extractions | 0/8 |
| Meteor-misclassification rate | Rows with any measured candidate classified LikelySatellite | All injected meteors, regardless of extraction success | 0/3 |

For each marginal scenario, brightness and coverage stratum, report the eligible count and two-sided 95% Wilson score interval. With p = k/n and z = 1.959963984540054, the endpoints are (p + z²/(2n) ± z √(p(1−p)/n + z²/(4n²))) / (1 + z²/n). Use the exact endpoint 0 for k = 0 and 1 for k = n. For n = 0, report 0/0 and an undefined interval. Display endpoints as proportions to four decimal places. The intervals describe this designed set of trials. Shared captures and the selected difficulty mix limit inference to field prevalence or physical sensitivity.

The bright stratum uses peak injected streak signal of at least 3000 ADU. The nominal stratum spans 200 through 2999 ADU. Faint-boundary spans 1 through 199 ADU. Controls have no optical streak brightness and form their own stratum. A persistent hot pixel is a sensor artifact. Coverage is declared from the supplied snapshot, track and astrometric support. The private source key and scorecard categories stay with the evaluator. The association receives catalog IDs from retained predicted-track evidence.

The baseline includes three successful ISS matches and one below-floor ISS miss, a resolved and an ambiguous Starlink pair, a Vanguard 1 match and near miss, three meteor geometries, one brightness-modulated aircraft-like streak, four matched controls and four reasoned unknowns. The aircraft evidence comes entirely from the image. The orbital identities and controlled trajectories are for virtual qualification. Physical passes and on-sky sensitivity require separate observations.
