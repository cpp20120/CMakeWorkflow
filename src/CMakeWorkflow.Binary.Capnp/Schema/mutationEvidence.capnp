@0xb8136e33d84b5f00;

struct Definition @0xb8136e33d84b5f01 {
  version @0 :UInt16;
  cases @1 :Int32;
  steps @2 :Int32;
  timeoutSeconds @3 :Int32;
  sourceDirectory @4 :Text;
  suite @5 :Text;
  compiler @6 :Text;
  seed @7 :Text;
  catalogSha256 @8 :Text;
}

struct Baseline @0xb8136e33d84b5f02 {
  name @0 :Text;
  status @1 :Text;
  output @2 :Text;
}

struct Observation @0xb8136e33d84b5f03 {
  name @0 :Text;
  model @1 :Text;
  source @2 :Text;
  status @3 :Text;
  seconds @4 :Float64;
  output @5 :Text;
}

struct Result @0xb8136e33d84b5f04 {
  version @0 :UInt16;
  trialJournal @1 :Text;
  definitionDocumentId @2 :Text;
  status @3 :Text;
  reportSha256 @4 :Text;
  baseline @5 :List(Baseline);
  mutants @6 :List(Observation);
}
