@0xc29d772d251de63f;

struct WorkspaceEvidence {
  version @0 :UInt16;
  kind @1 :UInt16;
  descriptor @2 :Descriptor;
  adoption @3 :Adoption;
  receipt @4 :Receipt;
}

struct Descriptor {
  id @0 :Text;
  tenant @1 :Text;
  owner @2 :Text;
  name @3 :Text;
  revision @4 :Int64;
}

struct Adoption {
  operation @0 :Text;
  workspace @1 :Text;
  revision @2 :Int64;
  deployment @3 :Text;
  legacyId @4 :Text;
  epoch @5 :UInt16;
  fingerprint @6 :Text;
  bindings @7 :List(Binding);
  catalog @8 :Text;
}

struct Binding {
  id @0 :Text;
  domain @1 :Text;
  kind @2 :UInt16;
  location @3 :Text;
  schema @4 :Text;
  capabilities @5 :UInt16;
}

struct Receipt {
  operation @0 :Text;
  workspace @1 :Text;
  revision @2 :Int64;
  intent @3 :Text;
  descriptor @4 :Text;
  plan @5 :Text;
  kind @6 :UInt16;
}
