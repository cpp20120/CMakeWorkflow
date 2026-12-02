@0xfc605d1528f82869;

# Immutable snapshot of a verified Host operation artifact catalog.
# A mutable pin is held separately in SQLite.
struct ArtifactManifest {
  formatVersion @0 :UInt16;
  workspaceId @1 :Text;
  operationId @2 :Text;
  hostId @3 :Text;
  reportBlob @4 :Text;
  entries @5 :List(Artifact);
  nativeReportDocumentId @6 :Text;
  nativeReportBlob @7 :Text;
  reportProjectionBlob @8 :Text;
}

struct Artifact {
  id @0 :Text;
  role @1 :Text;
  logicalPath @2 :Text;
  blob @3 :Text;
  size @4 :UInt64;
  mediaType @5 :Text;
}

# Completion binding for a connection-scoped campaign and its external report.
struct CampaignTerminal {
  formatVersion @0 :UInt16;
  campaign @1 :Text;
  report @2 :Text;
  reportSha256 @3 :Text;
  startedUtcTicks @4 :Int64;
  finishedUtcTicks @5 :Int64;
  status @6 :Text;
  trialJournal @7 :Text;
  trialEvidenceSha256 @8 :Text;
  finalCorpusInventorySha256 @9 :Text;
  resultDocumentId @10 :Text;
  resultBlobId @11 :Text;
  finalCorpusDocumentId @12 :Text;
  historicalTerminalSha256 @13 :Text;
  definitionDocumentId @14 :Text;
  definitionBlobId @15 :Text;
}

struct CorpusInventory {
  formatVersion @0 :UInt16;
  entries @1 :List(CorpusInput);
}

struct CorpusInput {
  name @0 :Text;
  sha256 @1 :Text;
}
