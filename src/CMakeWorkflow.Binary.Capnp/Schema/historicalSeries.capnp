@0xe40e6d355395fb73;

struct Admission {
  version @0 :UInt16;
  sourceDirectory @1 :Text;
  algorithm @2 :Text;
  strategy @3 :Text;
  scope @4 :Text;
  timingTrials @5 :UInt32;
  statTrials @6 :UInt32;
  jobs @7 :UInt32;
  seeds @8 :List(UInt32);
}

struct Child {
  seed @0 :UInt32;
  document @1 :Text;
  blob @2 :Text;
}

struct Completion {
  version @0 :UInt16;
  admissionDocument @1 :Text;
  admissionBlob @2 :Text;
  sourceIdentity @3 :Text;
  children @4 :List(Child);
}

struct Migration {
  version @0 :UInt16;
  approval @1 :Text;
  sourceHash @2 :Text;
  legacyCompletion @3 :Text;
  admissionDocument @4 :Text;
  admissionBlob @5 :Text;
  backup @6 :Text;
}
