@0xc31be5a22b328fb2;

struct Reference {
  document @0 :Text;
  blob @1 :Text;
}

struct FileDigest {
  path @0 :Text;
  sha256 @1 :Text;
}

struct Admission {
  version @0 :UInt16;
  schedule @1 :Reference;
  schedulePublicSha256 @2 :Text;
  measurementSetSha256 @3 :Text;
  sourceIdentity @4 :Text;
  sourceFiles @5 :List(FileDigest);
  startedUtcTicks @6 :Int64;
  journalVersion @7 :UInt16;
  sourceDescription @8 :Text;
  buildDescription @9 :Text;
  allocator @10 :Text;
  pinThreads @11 :Bool;
  frequencyLocked @12 :Bool;
  counterEvents @13 :List(Text);
  recordEvent @14 :Text;
  callGraph @15 :Text;
  ordering @16 :Text;
}

struct Executable {
  profile @0 :Text;
  framePointers @1 :Bool;
  file @2 :FileDigest;
}

struct SamplingPeriod {
  label @0 :Text;
  framePointers @1 :Bool;
  period @2 :UInt32;
}

struct FramePointers {
  flags @0 :Text;
  callGraph @1 :Text;
  purpose @2 :Text;
}

struct Result {
  version @0 :UInt16;
  admission @1 :Reference;
  seal @2 :Reference;
  cpu @3 :Text;
  compiler @4 :Text;
  perf @5 :Text;
  executables @6 :List(Executable);
  samplingDescription @7 :Text;
  periods @8 :List(SamplingPeriod);
  framePointers @9 :FramePointers;
}

enum TerminalStatus {
  unknown @0;
  succeeded @1;
}

struct Completion {
  version @0 :UInt16;
  admission @1 :Reference;
  schedule @2 :Reference;
  seal @3 :Reference;
  result @4 :Reference;
  journalSha256 @5 :Text;
  measurementSetSha256 @6 :Text;
  observationCount @7 :UInt32;
  finishedUtcTicks @8 :Int64;
  status @9 :TerminalStatus;
}
