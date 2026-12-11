# Node.js project inspection and tooling

Use one Workspace Catalog entry for a source tree containing CMake projects, Node.js packages, or both. Pass the same checkout root when discovering and inspecting that Workspace. The local CLI resolves the Workspace ID through its catalog. Use the existing storage registration command to bind a managed tool store. With one registered `ManagedTooling` domain, Node.js commands use that binding. Without a binding, they use the existing default managed tool store, including `CMAKEWORKFLOW_TOOL_STORE` when configured. Multiple managed tooling bindings require an unambiguous placement before Node.js tooling can run.

## Commands

```text
CMakeWorkflow workspace [--catalog DIR] projects ID ROOT [node] [--json]
CMakeWorkflow tooling node [--catalog DIR] plan ID ROOT PROJECT [OPTIONS] [--json]
CMakeWorkflow tooling node [--catalog DIR] setup ID ROOT PROJECT [OPTIONS] --yes --selection-sha SHA256 [--json]
CMakeWorkflow tooling node [--catalog DIR] verify ID --lock SHA256 --offline [--json]
```

`PROJECT` is relative to `ROOT`, with `.` selecting the root package. `OPTIONS` accepts exact `--runtime-version VERSION`, `--manager npm|pnpm|yarn`, exact `--manager-version VERSION`, and `--lock SHA256` for a previously published selection in the same store. The version and manager options also apply to `workspace projects ID ROOT node`.

Each command prints JSON. Discovery emits provider project IDs and capabilities. The `node` view includes manifest declarations, typed imports and exports, script inventory, workspace membership, package graph, lockfile provenance, TypeScript settings and diagnostics. Inspect its exit status and diagnostics together. An invalid manifest or an inspection error returns 1 for the Node.js view with usable observations still present. A tooling plan returns a selection SHA-256 for an admitted pair and reports whether its payloads verify in the local store. Setup rechecks the selection against the project and catalog. It runs only with explicit approval.

## Discovery and requirements

- Discovery scans the selected checkout root in deterministic order. It excludes package caches, common generated directories, configured CMake build trees and filesystem links. Metadata reads use the existing confined file handles and enforce size limits. Use a single authorized checkout root consistently for stable Workspace-relative project identities.
- npm and Yarn read `workspaces` arrays or `workspaces.packages`. pnpm reads the `packages` list in `pnpm-workspace.yaml` and supports roots that contain just that configuration. Directory patterns support literal paths, `*`, `**`, and ordered exclusions. Inspection reports unsupported patterns. A package that matches several workspace ancestors uses its nearest declared ancestor. A package that declares its own workspace is its own root.
- Requirements consider explicit Workspace selections, the root declaration and lockfiles, then the member declarations. `pnpm-workspace.yaml` provides pnpm evidence. npm is the default when manager evidence is absent. Evidence from different managers produces a conflict. An npm shrinkwrap takes precedence over a sibling package lock. Both fingerprints remain visible.
- `engines.node`, manager-specific `engines`, `.nvmrc` and `.node-version` constrain the exact managed selection. npm-style ranges support comparators, unions, whitespace intersections, partial versions, wildcards, caret, tilde, hyphen ranges and prerelease rules. Aliases such as `lts/*` produce an unsupported-expression diagnostic. An empty requirement list represents an unspecified version. Workspace selections and an existing toolchain lock must satisfy declared constraints.
- Local graph edges distinguish explicit workspace references, relative package directory references, and compatible same-workspace name and range candidates. Lockfile evidence includes identity, owner, format and content hash. Registry resolutions and lifecycle commands are outside inspection. `.npmrc` and `.yarnrc.yml` appear in the configuration file inventory. The toolchain selector does not apply their registry or execution settings.
- TypeScript inspection follows `tsconfig.json`, relative `extends` paths and local project references. It handles JSON comments, trailing commas, inheritance order, declared and inherited output/root directories, and selected compiler flags. External package inheritance and unsafe or missing references produce diagnostics. Inspection operates on declarations and does not run the TypeScript compiler.

## Admitted toolchains

| Component | Admitted versions | Distribution |
| --- | --- | --- |
| Node.js | 24.13.0 | Official Linux x64 and ARM64, macOS x64 and ARM64 tarballs, and Windows x64 and ARM64 ZIPs |
| Bundled npm | 11.6.2 | Node.js distribution |
| Independent npm | 11.8.0 | npm registry tarball |
| pnpm | 10.28.2 | npm registry tarball |
| Yarn Classic | 1.22.22 | `yarn` npm registry tarball |
| Yarn Modern | 4.12.0 | `@yarnpkg/cli-dist` npm registry tarball |

Linux distributions require glibc 2.28 or later. Musl, x86, and other OS/architecture pairs have no admitted payload. For Yarn, detected Classic or Modern lock format constrains the corresponding selection. Without a flavor constraint, catalog order applies. npm selects its bundled release first when it satisfies all requirements. Package manager tarballs require a compatible Node.js runtime and are verified against pinned archive and expanded tree digests. Catalog ingestion compared the tarballs to the registry's published SHA-512 SRI. Manifest SHA-256 or SHA-512 integrity suffixes constrain registry distribution selection. An integrity value with no matching catalog evidence is unsatisfied. [Pinned official Node.js checksums](https://nodejs.org/dist/v24.13.0/SHASUMS256.txt) · [npm metadata](https://registry.npmjs.org/npm/11.8.0) · [pnpm metadata](https://registry.npmjs.org/pnpm/10.28.2) · [Yarn Classic metadata](https://registry.npmjs.org/yarn/1.22.22) · [Yarn Modern metadata](https://registry.npmjs.org/@yarnpkg/cli-dist/4.12.0)

The shared managed-store installer verifies archives before extraction, probes in staging, and publishes completed trees atomically. It acquires each release by digest and reuses an existing verified tree on repeated requests. The manager runs its pinned JavaScript entry point through the pinned Node executable, including on Windows. The binding uses a minimal child environment. Verification checks the locked runtime version and architecture, and package manager version. It performs no package lifecycle or bootstrap install.

## Runnable qualification

From the repository root, build and run the offline suite.

```sh
dotnet build CMakeWorkflow.slnx -c Release -warnaserror
dotnet msbuild eng/Architecture.proj -t:Validate -m
dotnet run --project tests/CMakeWorkflow.Tooling.Tests -c Release --no-build -- --node-foundation
dotnet run --project tests/CMakeWorkflow.Tooling.Tests -c Release --no-build
```

On each target machine, install the .NET 10 SDK, its NativeAOT prerequisites, CMake, Ninja, and a C compiler. Publish for that machine's RID and run the mixed Workspace smoke and optional live provisioning. These examples use Linux x64. Substitute `linux-arm64`, `osx-x64`, `osx-arm64`, `win-x64`, or `win-arm64` and use `CMakeWorkflow.exe` on Windows.

```sh
dotnet publish src/CMakeWorkflow -c Release -r linux-x64 -o out/node-qualification -p:TreatWarningsAsErrors=true
dotnet run --project tests/CMakeWorkflow.IntegrationTests -c Release --no-build -- out/node-qualification/CMakeWorkflow --node-foundation
dotnet run --project tests/CMakeWorkflow.IntegrationTests -c Release --no-build -- out/node-qualification/CMakeWorkflow --node-live
```

The live command provisions official Node.js and the admitted manager flavors into a disposable tool store, verifies offline, and checks reuse and Workspace graph evidence. It requires network access to the pinned Node.js and npm registry URLs.
