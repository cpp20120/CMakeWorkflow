@0xb8136e33d84b7000;

struct Definition @0xb8136e33d84b7001 {
  version @0 :UInt16;
  timeoutSeconds @1 :Int32;
  sourceDirectory @2 :Text;
  protocol @3 :Text;
  relacyDirectory @4 :Text;
  compiler @5 :Text;
  mutant @6 :Text;
  plan @7 :List(PlannedCheck);
}

struct Expected @0xb8136e33d84b7002 {
  value @0 :Text;
}

struct Source @0xb8136e33d84b7003 {
  path @0 :Text;
  sha256 @1 :Text;
}

struct Check @0xb8136e33d84b7004 {
  matched @0 :Bool;
  exitCode @1 :Int32;
  executions @2 :Int32;
  contextBound @3 :Int32;
  depth @4 :Int32;
  timedOut @5 :Int32;
  key @6 :Text;
  kind @7 :Text;
  status @8 :Text;
  search @9 :Text;
  adapter @10 :Text;
  output @11 :Text;
  expected @12 :List(Expected);
}

struct Result @0xb8136e33d84b7005 {
  version @0 :UInt16;
  buildTimedOut @1 :Bool;
  trialJournal @2 :Text;
  definitionDocumentId @3 :Text;
  status @4 :Text;
  reportSha256 @5 :Text;
  relacyRevision @6 :Text;
  compilerVersion @7 :Text;
  sources @8 :List(Source);
  checks @9 :List(Check);
  buildVariant @10 :Text;
  buildOutput @11 :Text;
  infrastructureError @12 :Text;
}

struct PlannedCheck @0xb8136e33d84b7006 {
  key @0 :Text;
  expected @1 :List(Expected);
}
