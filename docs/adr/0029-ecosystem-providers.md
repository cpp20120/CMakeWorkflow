# ADR 0029 — Ecosystem providers and managed Node.js tooling

A Workspace is the existing logical authority over identity, storage, and execution. A project has the Workspace ID, a provider ID, and a normalized project directory within the authorized source scope. Multiple providers can report projects at the same directory. The local administrative CLI uses the chosen Workspace Catalog and an explicit checkout root. An initialized Host can use its existing trusted source root when a future RPC exposes this operation. The logical descriptor retains its path-independent identity.

## Boundary audit

| Boundary | Classification | Decision |
| --- | --- | --- |
| Workspace initialization and discovery | Mixed | Workspace Authority and Host initialization are reusable. SDK discovery in Developer intentionally looks for CMake SDK manifests. The new bounded source discovery scope invokes explicitly registered provider adapters. |
| Workspace Authority and Reference Graph | Reusable with a reader extension | Catalog and ownership stay shared. The managed tooling graph recognizes the new typed environment lock and its archive and installation edges. |
| Project models | Provider-specific | CMake File API, presets and variants remain in their current modules. Node.js manifests, workspaces, declarations and TypeScript metadata live in Node.ProjectModel and compile without the CMake project model. |
| Workflow contracts and node descriptors | Mixed | The existing CMake manifest vocabulary and canonical identities remain in use. No Node.js node kind enters current manifest parsing or durable admission. |
| Planning and validation | Mixed | The existing scheduling graph, dependencies and resource control are shared. Configured tree and target validation remain CMake-specific. Node.js package cycles describe dependency declarations. |
| Toolchain and environment resolution | Provider extension | Node.Tooling matches npm semantic ranges and packages to admitted releases, then submits exact component requirements to the existing provisioning engine. Provider archive layouts define release shape, probes and binding contributions. |
| Execution dispatch | Mixed | The CMake adapter continues to dispatch existing CMake kinds. A later phase can introduce typed Node.js descriptors at admission and bind the selected provider at the existing operation executor boundary. |
| Process supervision and cancellation | Reusable | Tool version and architecture probes use the existing bounded process launcher. No project package script participates in probing. |
| Durable admission and recovery | Reusable | Operation persistence, checkpointing and scheduling keep their current contracts. Tool installation reuses the per-release lease, private staging and atomic publication. |
| Artifact discovery and publication | Mixed | CMake target output discovery remains provider-specific. Artifact IDs, path confinement and verification, CAS and Action Cache stay shared. |
| History and provenance | Reusable with a reader extension | History and execution records are unchanged. Inspection reports SHA-256 evidence for observed lockfiles, while the managed tooling graph indexes installed tool lock provenance. |
| Client SDK and Host RPC | Existing protocol | The Client/Contracts package boundary and Host wire vocabulary continue to carry their existing types. Local Node.js discovery and provisioning use a versioned CLI projection. |
| Scripting and composition | Mixed | Existing orchestration and composition stay in place. Node.js DSL builders and mixed execution wait for typed admission contracts. |
| CLI services and NativeAOT composition | Provider extension | The CLI explicitly registers CMake and Node.js source discovery. Source-generated JSON metadata covers the new results. Architecture checks prevent shared infrastructure from depending on Node.js and enforce shared provisioning use. |

## Storage and compatibility

Existing CMake manifest and lock encodings, approval digests, workflow recovery, and legacy storage readers retain their identities. The managed tool store adds a canonical Cap’n Proto root for ecosystem environment locks under `manifests/<sha256>.ecosystem.capnp`. Its version and hash domain are independent of CMake lock formats. The same Workspace `ManagedTooling` domain and schema recognize both formats. Inspecting a store that contains ecosystem locks requires a reader aware of the new document root. The lock binds host architecture, catalog revision, artifact URLs and digests, expanded trees, exact versions and relative entry points. Absolute installation paths are derived from the selected store. The verified published releases and environment lock serve as installation evidence.

The catalog and platform adapters are compiled in. Candidate selection and version probing use pinned distribution entries and absolute executables. Plans and inspections leave installation to the separately approved setup command. Verifying a persisted lock revalidates the catalog, archive identity, installed tree and observed tool versions offline. A corrupt published release fails verification and requires explicit repair under the existing managed-store rules.

Provider IDs and capability flags leave room for .NET/MSBuild and other ecosystems. Node.js typed build, test, run and restore nodes, remote Node.js RPC, scripting helpers, and mixed execution DAGs remain deferred. The package graph contains declared relationships and matching workspace candidates. Package manager dependency solving remains with npm, pnpm and Yarn.

See the [Node.js CLI and toolchain guide](../en/toolchains/nodejs.md) and [implementation API inventory](../api/implementation-api.md#ecosystem-provider-apis).
