# Campaign native evidence infrastructure (P1)

P1 shares the immutable publication and verified read mechanics already used by
fuzz completion v4 and historical schedules. It does not change their persisted
formats or public projections and introduces no new catalog codec or writer.

## Ownership and identity

- Fresh non-fuzz invocation: reserve a GUID before publishing the definition.
  The existing per-output campaign lease must cover publication, journal
  admission, subprocess dispatch, and terminal commit.
- `CampaignEvidenceDocuments.TrialStorePath(output, id.ToString("N"))`
  selects `campaign.native/<trial-id>/documents`. Repeated invocations must use
  distinct IDs, even when they share the report path.
- Publish the typed domain definition through the campaign catalog using the
  immutable `definition` reference. Supply its exact logical document ID and
  framed blob ID to `CampaignTrialEvidence.Begin` in the existing journal binding
  fields, with the reserved `trialId`. Do not dispatch before journal admission.
- The domain result must be published before its terminal completion marker.
  Terminal and journal evidence, not the catalog's mutable location or a report
  projection, determine which document is expected.
- A read checks the expected codec, document identity and blob identity against
  the retained descriptor, verifies stored bytes and canonical content through
  Document Store, then runs the domain decoder. Domain decoders still own semantic
  validation. Readers must additionally validate definition/result agreement and
  journal/terminal agreement. A missing or invalid native binding must not fall
  back to JSON.
- Fuzz keeps `campaign.native/documents`; historical scheduling keeps
  `historical.documents`. The helper changes neither existing reference names
  nor their logical digests.

## Next increments

P2–P4 must introduce their specific schemas, generated codecs, catalog version
fence, terminal format and typed History adapters. P1 intentionally does not
advertise acceptance of those formats, retire legacy readers, or add a generic
key/value result format. P1 does not change migration, recovery, GC, or epoch
promotion policy. The reserved journal identity is not a resume token.

## Focused acceptance

```sh
dotnet build CMakeWorkflow.slnx -c Release -p:TreatWarningsAsErrors=true
dotnet run --project tests/CMakeWorkflow.Storage.Documents.Tests -c Release --no-build -- --campaign-evidence-tests
dotnet run --project tests/CMakeWorkflow.Campaigns.Tests -c Release --no-build
dotnet run --project tests/CMakeWorkflow.Profiling.Tests -c Release --no-build -- --schedule-tests
```

The shared-storage fixture also runs in the existing full Document Store suite.
It checks immutable retention, independent invocation roots, exact binding,
wrong codec, missing reference, path guard, and corrupt content rejection. The
existing campaign trial regression checks that preallocated identity survives
admission and sealing. These are test requirements, not a record of acceptance.
