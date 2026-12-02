@0xb8136e33d84b6000;

struct Definition @0xb8136e33d84b6001 {
  version @0 :UInt16;
  cases @1 :Int32;
  steps @2 :Int32;
  timeoutSeconds @3 :Int32;
  sourceDirectory @4 :Text;
  compiler @5 :Text;
  seed @6 :Text;
  catalogSha256 @7 :Text;
  sourceTextSha256 @8 :Text;
}

struct Observation @0xb8136e33d84b6002 {
  name @0 :Text;
  status @1 :Text;
  output @2 :Text;
}

struct Result @0xb8136e33d84b6003 {
  version @0 :UInt16;
  compileTimedOut @1 :Bool;
  compileExitCode @2 :Int32;
  trialJournal @3 :Text;
  definitionDocumentId @4 :Text;
  status @5 :Text;
  reportSha256 @6 :Text;
  observations @7 :List(Observation);
  compileFailedVariant @8 :Text;
  compileOutput @9 :Text;
}
