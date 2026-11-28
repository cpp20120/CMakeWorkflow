# Native experiment controller plans

The experiment CLI explicitly selects schema 4 with `experiment plan --native-controller`. Schema 4 publishes a canonical Cap’n Proto plan alongside the source ZIP. A distinct approval domain binds the exact plan bytes. The plan identifies the retained workflow by document, blob and canonical digest and also binds the source snapshot, ZIP, selected Host, placement and optional dependency plan. The workflow descriptor binds the environment policy carried in the workflow. The controller verifies the frame and reopens the verified workflow before contacting the Host.

The existing pipeline database owns controller approval, dependency approval and receipt identity. Approval commits before any run staging. The existing pending stage can resume upload and publication after an interruption. The existing coordinator owns child request intent, Host lookup, observation and terminal evidence. Dependency and experiment approvals remain independent. The exact public pipeline manifest, Git ZIP, public controller inspection and result export formats remain supported.

Schema 3 remains the format for `experiment plan --binary`. Its exact-byte approval domain is preserved. A schema-4 frame requires approval under its own identity.

## Retained terminal result

Pipeline SQLite schema 4 records the child operation, the historical public
report SHA-256, the ordered artifact catalog, the observed History status and a
reference to an execution report. The referenced evidence uses the existing
Cap’n Proto `ExecutionReport` schema 1 and its Document Store codec. The
controller verifies the Host catalog, downloads the bounded native artifact,
checks the operation, source snapshot, manifest and projected report identity,
then publishes the canonical document under `experiment-report/<plan-id>`.
SQLite commits the result and descriptor reference after publication. An
interrupted commit can reuse the verified document on the next observation.
A missing or inconsistent committed document makes report retrieval fail.

The pipeline schema fence advances on the first new result. Schema-3 rows retain
their original exact JSON bytes and original SHA-256. Schema-4 plan approval
and Host operation identity are independent of the pipeline database version.
For schema-4 plans, report retrieval and comparison use retained evidence.
A terminal plan predating local retention can obtain the evidence again from the
original Host through `experiment report`. The controller can regenerate
`run.json`, `result.json` and HTML from a verified result.
