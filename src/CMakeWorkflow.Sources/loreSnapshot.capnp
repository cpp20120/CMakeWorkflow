@0xc8b87c85423e44d1;

# Canonical, single-segment, unpacked frame. SnapshotId retains the v1 logical
# content digest; physical Lore addresses do not participate in the ID.
struct LoreSnapshot {
  formatVersion @0 :UInt16;
  snapshotId @1 :Text;
  files @2 :List(File);
  struct File {
    size @0 :UInt64;
    executable @1 :Bool;
    path @2 :Text;
    sha256 @3 :Text;
    loreHash @4 :Text;
    loreContext @5 :Text;
  }
}
