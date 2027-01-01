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
  artifacts @10 :List(ProcessArtifact);
  actionCacheKey @11 :Text;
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
  node @9 :NodeOperation;
  dotNet @10 :DotNetOperation;
  # Legacy P14 draft inputs only; no new admission writes this field.
  dockerSpec @11 :Text;
  cmakeBuildDirectory @12 :Text;
  docker @13 :DockerOperation;
}

# Typed provider payload. Keep field numbers independent of JSON names.
struct DockerOperation {
  kind @0 :UInt16;
  backend @1 :UInt16;
  cleanupOnExit @2 :Bool;
  daemonId @3 :Text;
  context @4 :Text;
  endpoint @5 :Text;
  image @6 :Text;
  service @7 :Text;
  directory @8 :Text;
  compose @9 :ComposeProject;
  inspectOperationId @10 :Text;
  composeLabels @11 :Bool;
  authorizeRemoval @12 :Bool;
}

struct ComposeProject {
  files @0 :List(Text);
  profiles @1 :List(Text);
  environmentFiles @2 :List(Text);
}

struct EnvironmentEntry {
  key @0 :Text;
  value @1 :Text;
}

# Typed provider payload. Zero-width/default fields preserve old process frames.
struct NodeOperation {
  project @0 :Text;
  toolchainLock @1 :Text;
  kind @2 :UInt16;
  entry @3 :Text;
  lifecycle @4 :UInt16;
  network @5 :UInt16;
  profile @6 :UInt16;
  inputs @7 :List(NodeInput);
  artifacts @8 :List(NodeArtifact);
  authorizePublication @9 :Bool;
  registry @10 :Text;
  vsCode @11 :VsCodeOperation;
  cache @12 :Bool;
}

struct NodeInput {
  path @0 :Text;
  sha256 @1 :Text;
}

struct DotNetOperation {
  project @0 :Text;
  toolchainLock @1 :Text;
  kind @2 :UInt16;
  configuration @3 :Text;
  platform @4 :Text;
  framework @5 :Text;
  runtimeIdentifier @6 :Text;
  selfContained @7 :UInt16;
  nativeAot @8 :Bool;
  trimmed @9 :Bool;
  readyToRun @10 :Bool;
  singleFile @11 :Bool;
  noRestore @12 :Bool;
  lockedRestore @13 :Bool;
  forceEvaluate @14 :Bool;
  staticGraphRestore @15 :Bool;
  offline @16 :Bool;
  maxCpuCount @17 :UInt32;
  entry @18 :Text;
  outputDirectory @19 :Text;
  nuGetConfig @20 :Text;
  packageSources @21 :List(Text);
  globalProperties @22 :List(EnvironmentEntry);
  targets @23 :List(Text);
  inputs @24 :List(NodeInput);
  artifacts @25 :List(NodeArtifact);
  testRunner @26 :UInt16;
  testFilter @27 :Text;
  listTests @28 :Bool;
  binlog @29 :Text;
  profile @30 :UInt16;
  cache @31 :Bool;
  noBuild @32 :Bool;
  restoreCredentials @33 :List(DotNetNuGetCredentialReference);
  binlogRetention @34 :UInt16;
}

struct DotNetNuGetCredentialReference {
  sourceName @0 :Text;
  bindingKey @1 :Text;
}

struct NodeArtifact {
  name @0 :Text;
  path @1 :Text;
  required @2 :Bool;
  reportFormat @3 :UInt16;
}

struct VsCodeOperation {
  distributionLock @0 :Text;
  testWorkspace @1 :Text;
  testEntry @2 :Text;
  display @3 :UInt16;
}

struct ProcessArtifact {
  name @0 :Text;
  leaf @1 :Text;
  sha256 @2 :Text;
  length @3 :Int64;
}
