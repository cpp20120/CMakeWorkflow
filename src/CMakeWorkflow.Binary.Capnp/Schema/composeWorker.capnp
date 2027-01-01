@0xcda27de0756d2e31;

# One invocation per supervised worker. Framed, unpacked Cap'n Proto v2.
# Go generation adds package/import annotations only; the schema layout is shared.
struct WorkerRequest {
  protocol @0 :UInt16;
  sdk @1 :Text;
  kind @2 :UInt16;
  project @3 :Text;
  endpoint @4 :Text;
  daemonId @5 :Text;
  service @6 :Text;
  files @7 :List(Text);
  profiles @8 :List(Text);
  environmentFiles @9 :List(Text);
  arguments @10 :List(Text);
  authorizeRemoval @11 :Bool;
}

struct WorkerResponse {
  protocol @0 :UInt16;
  sdk @1 :Text;
  kind @2 :UInt16;
  exitCode @3 :UInt16;
  output @4 :Data;
}
