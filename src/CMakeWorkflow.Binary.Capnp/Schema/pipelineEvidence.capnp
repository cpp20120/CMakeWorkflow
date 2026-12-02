@0xe40c2610df7dd658;

struct Manifest {
  formatVersion @0 :UInt16;
  publicSchemaVersion @1 :UInt16;
  name @2 :Text;
  stages @3 :List(Stage);
}

struct Stage {
  id @0 :Text;
  dependsOn @1 :List(Text);
  union {
    workflowManifest @2 :Text;
    github @3 :GitHub;
  }
}

struct GitHub {
  repository @0 :Text;
  workflow @1 :Text;
  expectedHeadSha @2 :Text;
  union {
    attach @3 :Attach;
    dispatch @4 :Dispatch;
  }
}

struct Attach {
  runId @0 :Int64;
  runAttempt @1 :Int32;
}

struct Dispatch {
  ref @0 :Text;
  inputs @1 :List(Input);
}

struct Input {
  key @0 :Text;
  value @1 :Text;
}
