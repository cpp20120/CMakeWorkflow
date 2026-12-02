@0xc8bc6bae00d05179;

struct Schedule {
  version @0 :UInt16;
  publicSha256 @1 :Text;
  sourceIdentity @2 :Text;
  algorithm @3 :Text;
  prngVersion @4 :Text;
  seed @5 :UInt32;
  strategy @6 :Text;
  scope @7 :Text;
  measurementSetSha256 @8 :Text;
  cpuSet @9 :Text;
  jobs @10 :Int32;
  timingTrials @11 :Int32;
  statTrials @12 :Int32;
  timeoutSeconds @13 :Int32;
  entries @14 :List(Measurement);
}

struct Measurement {
  kind @0 :Text;
  trial @1 :Int32;
  profile @2 :Text;
  workers @3 :Int32;
  scenario @4 :Text;
}
