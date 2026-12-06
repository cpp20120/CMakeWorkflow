@0xf65a7564ab984b82;

struct ExecutionIntent {
  version @0 :UInt16;
  capability @1 :Text;
  operation @2 :Text;
  catalog @3 :Text;
  plan @4 :Text;
  approval @5 :Text;
  approvalOperation @6 :Text;
  principal @7 :Text;
  unchangedGraph @8 :Text;
  units @9 :List(UnitProof);
}

struct UnitProof {
  descriptors @0 :Text;
  blob @1 :Text;
}

struct ExecutionProgress {
  version @0 :UInt16;
  intent @1 :Text;
  position @2 :Int32;
  phase @3 :UInt16;
  status @4 :UInt16;
  detail @5 :Text;
}
