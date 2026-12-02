@0xe4338a982a624a25;

struct Result {
  version @0 :UInt16;
  publicSchema @1 :Int32;
  projectionVersion @2 :Int32;
  hasProjectionVersion @3 :Bool;
  layer @4 :Text;
  backend @5 :Text;
  buildDirectory @6 :Text;
  target @7 :Text;
  executable @8 :Text;
  executableSha256 @9 :Text;
  sourceCorpus @10 :Text;
  startedUtcTicks @11 :Int64;
  startedOffsetMinutes @12 :Int16;
  finishedUtcTicks @13 :Int64;
  finishedOffsetMinutes @14 :Int16;
  initialInputs @15 :Int32;
  finalInputs @16 :Int32;
  finalCorpusSha256 @17 :Text;
  replayedInputs @18 :Int32;
  failedInputs @19 :List(Text);
  newInputs @20 :List(Text);
  crashArtifacts @21 :List(Text);
  artifactSha256 @22 :List(ArtifactDigest);
  replayOnly @23 :Bool;
  replayMechanism @24 :Text;
  durationSeconds @25 :Int32;
  inputTimeoutSeconds @26 :Int32;
  maxLength @27 :Int32;
  buildArguments @28 :List(Text);
  campaignTool @29 :Text;
  campaignArguments @30 :List(Text);
  campaignExitCode @31 :Int32;
  hasCampaignExitCode @32 :Bool;
  campaignTimedOut @33 :Bool;
  infrastructureError @34 :Bool;
  status @35 :Text;
  error @36 :Text;
}

struct ArtifactDigest {
  path @0 :Text;
  sha256 @1 :Text;
}

struct Definition {
  version @0 :UInt16;
  buildDirectory @1 :Text;
  sourceDirectory @2 :Text;
  layer @3 :Text;
  backend @4 :Text;
  requestedBackend @5 :Text;
  sourceCorpus @6 :Text;
  explicitCorpus @7 :Bool;
  configuration @8 :Text;
  target @9 :Text;
  durationSeconds @10 :Int32;
  inputTimeoutSeconds @11 :Int32;
  maxLength @12 :Int32;
  replayOnly @13 :Bool;
}
