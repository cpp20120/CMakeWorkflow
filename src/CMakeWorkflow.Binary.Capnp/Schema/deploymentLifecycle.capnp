@0xf4bba6a871af0c67;

# An exact stopped-workspace inventory. The same frame can be approved
# before upgrading epoch 9 and then retained with the pre-upgrade backup.
struct DeploymentManifest {
  version @0 :UInt16;
  workspace @1 :Text;
  workspaceId @2 :Text;
  ledgerFormat @3 :Text;
  catalogVersion @4 :UInt16;
  upgradeTargetEpoch @5 :UInt16;
  entries @6 :List(Entry);
  unixModes @7 :Bool;
  sourceRoot @8 :Text;
  toolingRoot @9 :Text;
  historyRoot @10 :Text;
  experimentRoot @11 :Text;
  actionCacheRoot @12 :Text;
  environmentStateRoot @13 :Text;
  runtimeId @14 :Text;
  externalRoots @15 :List(StorageRoot);
}

struct Entry {
  path @0 :Text;
  directory @1 :Bool;
  length @2 :UInt64;
  sha256 @3 :Text;
  mode @4 :UInt16;
  linkTarget @5 :Text;
}

struct StorageRoot {
  path @0 :Text;
  entries @1 :List(Entry);
}
