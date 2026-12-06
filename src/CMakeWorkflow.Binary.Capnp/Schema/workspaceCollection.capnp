@0xe40fa85049cf6ec1;

struct CollectionPlan {
  version @0 :UInt16;
  capability @1 :Text;
  catalog @2 :Text;
  graph @3 :Text;
  retention @4 :Text;
  evaluation @5 :Text;
  evaluatedTicks @6 :Int64;
  nativeInventory @7 :Text;
  workspaces @8 :List(Workspace);
  domain @9 :Text;
  family @10 :UInt16;
  resources @11 :Int32;
  references @12 :Int32;
  readBytes @13 :Int64;
  candidates @14 :Int32;
  effects @15 :List(Effect);
  bindings @16 :List(Binding);
  estimatedBytes @17 :Int64;
}

struct Workspace {
  id @0 :Text;
  revision @1 :Int64;
}

struct Effect {
  domain @0 :Text;
  blob @1 :Text;
  bytes @2 :Int64;
  documents @3 :List(Text);
  after @4 :List(Text);
}

struct Receipt {
  version @0 :UInt16;
  capability @1 :Text;
  operation @2 :Text;
  plan @3 :Text;
  catalog @4 :Text;
  principal @5 :Text;
}


struct Binding {
  id @0 :Text;
  workspace @1 :Text;
  domain @2 :Text;
  kind @3 :UInt16;
  nativeSchema @4 :Text;
  location @5 :Text;
  excluded @6 :Bool;
}
