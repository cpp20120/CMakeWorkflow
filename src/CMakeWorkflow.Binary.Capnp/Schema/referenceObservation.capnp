@0x91e8a77cd403b6cf;

# A compact envelope over domain-separated canonical inventory streams.
struct ReferenceObservation {
  version @0 :UInt16;
  scopeSha256 @1 :Text;
  providersSha256 @2 :Text;
  resourcesSha256 @3 :Text;
  referencesSha256 @4 :Text;
  rootsSha256 @5 :Text;
  ownershipSha256 @6 :Text;
  diagnosticsSha256 @7 :Text;
}
