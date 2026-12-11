# ADR 0030. Typed Node.js workflows in the durable process domain

Node.js operations use the existing process workflow scheduler and durable ledger. The immutable input includes a typed provider descriptor alongside the process-domain DAG. The Host materializes this descriptor only after dispatch authorization. It opens the verified toolchain, checks declared inputs, selects the package or workspace root and constructs a platform-specific argument vector. The Host uses the same process backend for cancellation, resource sampling and termination.

Node.js descriptors, published output identities and Action Cache hits use additive Cap'n Proto fields. Literal process graphs remain readable. Node-only manifests cannot contain literal process steps. A cache hit records a typed cache key and verified artifact, and carries no child-process resource evidence. Admission and recovery keep the existing request, run reservation and operation identities. A known interrupted process retains its existing recovery rules.

Provider packages depend on shared project modeling and tool provisioning. The Host composes Node.Tooling, and only the base contract package is needed by Client and Scripting. Finalized Node.js runs are projected into the existing History writer and can refer to retained report, coverage and diagnostic artifacts. The CMake and Node.js authoring front ends remain independently usable.

Two Microsoft VS Code releases are pinned by publisher-provided archive digests and locally computed managed extraction tree hashes. The Host does not redistribute those files. Linux x64 is the supported Electron provisioning catalog. Display prerequisites are evaluated independently of archive verification.
