# P12.A–C implementation and qualification

P12.A adds a static ecosystem registry over the existing Workspace authority. P12.B adds a non-executing Node.js package and TypeScript model, including npm, pnpm and Yarn workspace membership and dependency graphs. P12.C uses the existing provisioning engine and managed archive store to resolve, install, bind, and verify Node.js with bundled npm, independent npm, pnpm, Yarn Classic, or Yarn Modern. The canonical ecosystem lock is recorded in the existing Workspace managed tooling domain.

The platform catalog admits Node.js 24.13.0 for Linux, macOS and Windows on x64 and ARM64. All six versioned archives matched the official SHA-256 manifest. The four independently provisioned manager tarballs matched the registry SHA-512 SRI values. The shared extractor produced the pinned expanded-tree hashes. See the [CLI and qualification commands](../en/toolchains/nodejs.md) and [boundary audit](../adr/0029-ecosystem-providers.md).

## Strict Release

The final `dotnet build CMakeWorkflow.slnx -c Release -warnaserror -m:6` completed with zero warnings and zero errors. The complete tooling executable suite passed, including the Node.js offline fixtures and fault-injection cases.

## Architecture and compatibility

The architecture policy checks 40 production projects. The graph fixtures cover forbidden Node.js dependencies from shared tooling, the Node/CMake project model boundary, and the requirement for Node.Tooling to use shared provisioning. The Cap’n Proto generator check verifies the schema bindings. Existing canonical CMake lock and approval fixtures, toolchain verification, Developer boundaries, Workspace authority and graph inspection, and CMake workflow execution and recovery were exercised.

## Requirement evidence

| Requirement | Evidence |
| --- | --- |
| Provider registration, separate project identities, and Workspace filesystem boundaries | `VerifyMixedDiscoveryAsync` and `VerifyInvalidMetadataAsync` |
| Manifest scripts and declarations, owner-scoped lockfile fingerprints, and TypeScript JSONC, inheritance and project references | `VerifyStandaloneAsync` and `VerifyInvalidMetadataAsync` |
| npm, pnpm and Yarn membership, declaration categories, ambiguous names, cycles and deterministic graph output | `VerifyMonoreposAsync` and `VerifyInvalidMetadataAsync` |
| npm-style range matching, conflicting inputs and platform-specific catalog evidence | `VerifySemanticVersionsAndCatalog` and `VerifyInvalidMetadataAsync` |
| Read-only resolution, exact process binding, concurrent setup, typed lock replay, offline verification and drift detection | `VerifyInstallRecoveryAsync` |
| Integrity mismatch, malformed archive, missing executable, download interruption and cancellation after extraction | `VerifyInvalidArchivesAsync`, `VerifyInstallRecoveryAsync` and `VerifyStagedInterruptionAsync` |
| CLI discovery, standalone inspection, native CMake build and independent tooling plans in the same Workspace | `NodeWorkspaceTests.Run` with `--node-foundation` |
| Official distributions, all manager flavors, registered Workspace storage, managed CMake/Ninja, and offline verification | `NodeWorkspaceTests.Run` with `--node-live` |

## NativeAOT and live qualification

On 2026-12-12, the Linux x64 glibc host published the Release CLI with NativeAOT and warnings as errors. The resulting executable passed the mixed Workspace smoke, live provisioning, CMake workflow, artifact and Workspace graph regressions. Live provisioning used a disposable Workspace catalog and tool store. It installed and verified Node.js 24.13.0, bundled npm 11.6.2, independent npm 11.8.0, pnpm 10.28.2, Yarn Classic 1.22.22, and Yarn Modern 4.12.0. It also installed managed CMake and Ninja into that store, validated offline lock replay and reuse, and confirmed the registered Workspace tooling binding and graph evidence.

## Other platforms

Native installation and process probes on Linux ARM64, macOS x64 and ARM64, and Windows x64 and ARM64 require runners for those platforms. The [qualification commands](../en/toolchains/nodejs.md#runnable-qualification) can run independently on each target host. Archive digest and extraction checks alone establish artifact evidence for those targets.

## Inspection limits

The workspace discovery subset and TypeScript configuration diagnostics are documented in the [CLI guide](../en/toolchains/nodejs.md#discovery-and-requirements). Dependency graph evidence concerns manifests and workspace declarations. Typed execution admission, Node.js RPC, SDK workflow nodes and test reporting belong to subsequent milestones.
