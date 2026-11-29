@0xbfb26eaef4a28163;

using Report = import "executionReport.capnp";

struct ProcessCheckpoint {
  version @0 :UInt16;
  workspaceId @1 :Text;
  operationId @2 :Text;
  requestDigest @3 :Text;
  runDirectory @4 :Text;
  generation @5 :Int64;
  eventCursor @6 :Int64;
  snapshotSha256 @7 :Text;
  status @8 :Text;
  error @9 :Text;
  recoveryPhase @10 :Text;
  resumeCount @11 :Int32;
  recovery @12 :Recovery;
  finishedAt @13 :Report.Timestamp;
  nodes @14 :List(ProcessNode);
}

struct Recovery {
  note @0 :Text;
  confirmedAt @1 :Report.Timestamp;
  previousCheckpoint @2 :Data;
  dispatchCheckpoint @3 :Data;
}

struct ProcessNode {
  id @0 :Text;
  status @1 :Text;
  error @2 :Text;
  exitCode @3 :Report.OptionalInt32;
  resources @4 :Report.ProcessResourceUsage;
  startedAt @5 :Report.Timestamp;
  finishedAt @6 :Report.Timestamp;
  stdout @7 :Text;
  stderr @8 :Text;
  dependencies @9 :List(Text);
}

struct ProcessInput {
  version @0 :UInt16;
  sourceSha256 @1 :Text;
  nodes @2 :List(ProcessInputNode);
}

struct ProcessInputNode {
  id @0 :Text;
  executable @1 :Text;
  arguments @2 :List(Text);
  dependencies @3 :List(Text);
  directory @4 :Text;
  environment @5 :List(EnvironmentEntry);
  resources @6 :List(Text);
  exclusive @7 :Bool;
  timeoutSeconds @8 :UInt32;
}

struct EnvironmentEntry {
  key @0 :Text;
  value @1 :Text;
}
