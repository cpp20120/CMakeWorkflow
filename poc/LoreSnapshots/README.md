# Lore-backed source snapshots: isolated POC

This is **P1 only**. It is deliberately **not** referenced by `CMakeWorkflow.slnx`, the Host,
CLI, or durable execution. It tests whether Epic's standalone Lore Storage API is usable
as an immutable blob backend without modifying the user's Git/Lore repository.

## Run

The project targets .NET 10 and references `LoreVcs` 0.10.0 as an **unverified initial
package pin**. Confirm the version available on NuGet and adjust the project before
running; do not blindly update production dependencies. The native Lore runtime is
selected by the runtime identifier and is needed even for `self-test`.

```bash
# Linux x64
 dotnet restore poc/LoreSnapshots/LoreSnapshots.csproj -r linux-x64
 dotnet run --project poc/LoreSnapshots/LoreSnapshots.csproj -r linux-x64 -- self-test

# Windows x64: replace linux-x64 with win-x64
# macOS ARM64: replace linux-x64 with osx-arm64
```

Example:

```bash
 dotnet run --project poc/LoreSnapshots/LoreSnapshots.csproj -r linux-x64 -- \
   capture /tmp/cmwf-source-store /path/to/DagFlow CMakeLists.txt src/scheduler.cpp include/dagflow/pool.hpp
 dotnet run --project poc/LoreSnapshots/LoreSnapshots.csproj -r linux-x64 -- \
   inspect /tmp/cmwf-source-store <snapshot-id>
 dotnet run --project poc/LoreSnapshots/LoreSnapshots.csproj -r linux-x64 -- \
   restore /tmp/cmwf-source-store <snapshot-id> /tmp/replay-source
```

## Contract

- `Capture` takes **explicitly selected regular files**, relative to a source root. There is
  no implicit untracked-file discovery: secrets and ignored files must not be collected
  unintentionally. Git selection is a later milestone.
- The logical manifest is canonical JSON sorted by relative path. Its **SHA-256** is the
  public snapshot ID. Lore addresses live in a separate `.lore.json` binding file, so
  changing storage backend cannot change content identity.
- Each source file has its own SHA-256 and Lore address (hash + context). Restore rejects
  corrupt file bytes, malformed paths, and unexpected content sizes.
- Capture closes the disk-backed Lore storage handle **before** publishing the manifest.
- Materialization uses a sibling staging directory and renames into a **nonexistent**
  destination only when all files have been restored and verified.
- Source symlinks/reparse points are rejected. Relative paths are normalized to `/` and
  must not contain `..`, `.git`, absolute paths, colons or backslashes. Filenames that are
  Windows device names are not yet explicitly rejected; portability checks are incomplete.
- The prototype limits individual files to 128 MiB because the current SDK usage
  materializes byte arrays; stream/chunk support is required for large assets.
- The disk-backed Lore API requires an internal repository container: on the first capture,
  `StorageSession` initializes `<store>/lore/.lore` using an **offline** Lore repository.
  This is private storage metadata, not a conversion of the user's Git repository or
  a dependency on Lore version-control commands for snapshots. Restore never initializes
  a missing store. Existing manifests without `.lore` are treated as data loss and refused.
- The POC assumes a single writer and no automatic Lore cache GC. Blob retention/pinning,
  parallel stores, crash-durability of the underlying packfiles, and multiprocess access
  need explicit verification before binding snapshots to durable operations.
- This is **not** a transactional, point-in-time capture across all selected files. The
  runner must build from the materialized snapshot, never from the live source directory.

## Next milestones

1. Confirm NuGet version, run the POC on Linux, Windows and macOS, exercise NativeAOT.
2. Add the Git-aware file-selection policy and protect special filesystem names on Windows.
3. Replace the isolated POC with a `CMakeWorkflow.Sources` abstraction. Store manifest
   references in durable admission and materialize *before* any execution authorization.
4. Add reference lifetime / retention, remote transfer, journal repair and replay tests.
