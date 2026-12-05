@0xc8be9ac942f23dc5;

struct RetentionMutation {
  version @0 :UInt16;
  action @1 :UInt16;
  catalog @2 :Text;
  workspace @3 :Text;
  operation @4 :Text;
  subjectId @5 :Text;
  workspaceRevision @6 :Int64;
  expectedRevision @7 :Int64;
  expectedActive @8 :Int64;
  owner @9 :Text;
  target @10 :Resource;
  binding @11 :Resource;
  reason @12 :Text;
  duration @13 :Int64;
  rules @14 :List(Rule);
}

struct Resource {
  domain @0 :Text;
  kind @1 :UInt16;
  identity @2 :Text;
}

struct Rule {
  family @0 :UInt16;
  mode @1 :UInt16;
  target @2 :Resource;
  duration @3 :Int64;
}

struct RetentionReceipt {
  version @0 :UInt16;
  intent @1 :Text;
  status @2 :UInt16;
  revision @3 :Int64;
  activeRevision @4 :Int64;
  acquired @5 :Text;
  created @6 :Int64;
  observed @7 :Int64;
  expires @8 :Int64;
  detail @9 :Text;
}
