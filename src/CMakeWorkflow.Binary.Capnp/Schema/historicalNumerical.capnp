@0x9e8102d4cfc00502;

struct Batch {
  version @0 :UInt16;
  scheduleDocument @1 :Text;
  scheduleBlob @2 :Text;
  observations @3 :List(Observation);
}

struct Observation {
  ordinal @0 :UInt32;
  rawSha256 @1 :Text;
  union {
    timing @2 :Timing;
    counters @3 :List(Counter);
  }
}

struct Timing {
  timeUs @0 :Float64;
  maxUs @1 :Float64;
  minUs @2 :Float64;
  p99Us @3 :Float64;
  mtasksS @4 :Float64;
  # Bits 0, 1, 2 indicate minUs, p99Us, mtasksS respectively.
  present @5 :UInt8;
}

enum CounterKind {
  cycles @0;
  instructions @1;
  branches @2;
  branchMisses @3;
  cacheReferences @4;
  cacheMisses @5;
  pageFaults @6;
}

struct Counter {
  kind @0 :CounterKind;
  value @1 :Float64;
  hasRunningPct @2 :Bool;
  runningPct @3 :Float64;
}
