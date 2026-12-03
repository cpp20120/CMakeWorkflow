@0xa5a02b85a3d65ef7;

# Immutable description of an admitted measurement set. Publication and journal
# verification are separate responsibilities of the owning store.
struct Seal {
  version @0 :UInt16;
  scheduleDocument @1 :Text;
  scheduleBlob @2 :Text;
  measurementSetSha256 @3 :Text;
  journalSha256 @4 :Text;
  expectedObservations @5 :UInt32;
  batches @6 :List(Batch);
  ordinalBatchIndices @7 :List(UInt32);
}

struct Batch {
  document @0 :Text;
  blob @1 :Text;
  canonical @2 :Text;
  storedLength @3 :UInt64;
}
