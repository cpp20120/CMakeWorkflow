@0xf2bc208442e4054d;

struct PortableEnvironment {
  formatVersion @0 :UInt16;
  hostOs @1 :Text;
  hostArchitecture @2 :Text;
  targetOs @3 :Text;
  targetArchitecture @4 :Text;
  targetAbi @5 :Text;
  targetTriple @6 :Text;
  compiler @7 :Text;
  deploymentTarget @8 :Text;
  components @9 :List(ComponentIdentity);
}

struct ComponentIdentity {
  id @0 :Text;
  provider @1 :Text;
  version @2 :Text;
  origin @3 :Text;
  archiveSha256 @4 :Text;
  treeSha256 @5 :Text;
}

struct ExecutionLock {
  formatVersion @0 :UInt16;
  portable @1 :PortableEnvironment;
  executionFingerprint @2 :Text;
  visualStudioInstance @3 :Text;
  msvcToolset @4 :Text;
  developerDirectory @5 :Text;
  standaloneCompiler @6 :Text;
  sdkVersion @7 :Text;
  managedCompiler @8 :Bool;
  managedSdk @9 :Bool;
  managedBuildTools @10 :Bool;
}
