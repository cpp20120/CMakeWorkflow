@0xfcbc5cf6e8451b29;

struct LifecyclePlan {
  version @0 :UInt16;
  kind @1 :UInt16;
  catalog @2 :Text;
  workspace @3 :Text;
  revision @4 :Int64;
  state @5 :UInt16;
  operation @6 :Text;
  archive @7 :Text;
  archiveSha @8 :Text;
  runtime @9 :Text;
  retention @10 :Text;
  bindings @11 :Text;
  descriptor @12 :Data;
  roots @13 :List(Root);
  deployment @14 :Data;
  history @15 :Text;
  vacant @16 :List(Text);
  domainBindings @17 :List(Binding);
  destinations @18 :List(Text);
  evidence @19 :List(Evidence);
}

struct Root {
  path @0 :Text;
  files @1 :List(File);
}

struct File {
  path @0 :Text;
  directory @1 :Bool;
  length @2 :Int64;
  sha @3 :Text;
  mode @4 :UInt16;
}

struct LifecycleReceipt {
  version @0 :UInt16;
  operation @1 :Text;
  workspace @2 :Text;
  plan @3 :Text;
  revision @4 :Int64;
  kind @5 :UInt16;
  state @6 :UInt16;
}

struct Binding {
  id @0 :Text;
  domain @1 :Text;
  kind @2 :UInt16;
  path @3 :Text;
  schema @4 :Text;
  capabilities @5 :UInt32;
  tenant @6 :Text;
  authority @7 :Text;
}

struct Evidence {
  document @0 :Text;
  blob @1 :Text;
  length @2 :Int64;
}
