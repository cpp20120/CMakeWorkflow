# Native toolchain provisioning verification

Verification ran on Linux x86-64 on 2026-12-04 with .NET SDK 10.0.114.

## Strict Release build and NativeAOT

`dotnet build CMakeWorkflow.slnx -c Release -warnaserror --no-restore` succeeded with zero warnings and errors. `dotnet publish src/CMakeWorkflow/CMakeWorkflow.csproj -c Release -r linux-x64 -warnaserror` published a Linux x64 ELF NativeAOT executable. The executable listed all 23 catalog entries, verified the Linux Clang binary lock as ready, and installed Ninja 1.13.1 from a reviewed local artifact source in an isolated store.

## Catalog artifacts

Downloaded the real CMake, Ninja, vcpkg-tool, vcpkg registry, Chromium LLVM and Microsoft Windows SDK artifacts. A .NET helper checked archive and extracted payload SHA-256 for all 17 new catalog entries, including the shared universal macOS payloads. An independent GNU tar extraction of CMake.app produced the same tree SHA-256 as the managed extractor. The SDK packages were also checked for the expected headers, x64 import libraries, resource compiler and manifest tool. These are payload checks on Linux.

The in-process XZ decoder reproduced the catalog archive and extracted-tree identities for all five pinned TAR.XZ payloads. These are Linux LLVM, the Linux sysroot, and LLVM for Windows x64, macOS ARM64 and macOS x64. The check ran with `CMAKEWORKFLOW_XZ` pointing to an absent executable.

## Deterministic fixtures

The strict Release build of `CMakeWorkflow.Tooling.Tests` completed with zero warnings and errors. Its executable passed platform selection, conflicting SDK constraints, archive traversal and collision rejection, tampered local acquisition, child environment isolation, concurrent typed lock publication, historical Linux lock identity, Visual Studio cancellation and reconciliation, and managed Linux tooling checks.

## Linux publication and recovery

The existing managed provisioning fault harness passed using a disposable copy of the Linux store and a strict Release CLI with fault injection. It interrupted publication of a real managed tool, the binary environment lock and the vcpkg receipt. The approved retries completed, and the harness checked that interrupted publications were absent from the installed inventory. It also checked typed plan approval and reuse of the installed Ninja binding.

## Linux integration

The existing `CMakeWorkflow.IntegrationTests` executable passed all 41 checks against the Release test CLI. Coverage included typed provisioning approval, CMake configure and build, process cancellation, recovery and replay protection, and toolchain provenance.

## Live platform acceptance

The dedicated [Toolchain provisioning workflow](../../../.github/workflows/provisioning.yml) runs Linux NativeAOT and recovery checks alongside the Windows and macOS matrix. The live CI jobs use `--install-managed` to approve the pinned archives in a temporary store. Windows has an additional lane for managed clang-cl and the NuGet SDK with the runner’s MSVC CRT. Visual Studio and Xcode come from the runner image.

| Host | Harness argument | Result |
| --- | --- | --- |
| Windows x64 | `--live-native win-x64` | Exit 77 on Linux. Required host unavailable. |
| Windows x64 with clang-cl and NuGet SDK | `--live-native win-x64-managed-sdk --install-managed` | Awaiting a Windows runner result. |
| macOS ARM64 | `--live-native osx-arm64` | Exit 77 on Linux. Required host unavailable. |
| macOS x64 | `--live-native osx-x64` | Exit 77 on Linux. Required host unavailable. |

Use the host-specific argument with the .NET harness built from `tests/CMakeWorkflow.Tooling.Tests`.

```text
dotnet run --project tests/CMakeWorkflow.Tooling.Tests -c Release -- --live-native win-x64
dotnet run --project tests/CMakeWorkflow.Tooling.Tests -c Release -- --live-native osx-arm64
dotnet run --project tests/CMakeWorkflow.Tooling.Tests -c Release -- --live-native osx-x64
```

The harness prints a plan and approval hash if managed build tools are missing. Run it with the same host argument and `--plan-sha SHA256` to approve the reviewed archive effects. Exit 77 means the OS or native architecture differs. On the required host, exit 0 requires a verified native executable and CMake/CTest smoke with both Ninja generators. The default live profiles use installed MSVC or Apple Clang and an installed SDK. Use a separate [native request](native-toolchain-provisioning.md#cli) to exercise managed LLVM, the NuGet SDK or an explicit Xcode or VS instance.

## Drift, admission timing and supervised CLT

The native acceptance harness publishes a lock and times three invocations of the same revalidation path used by workflow admission. Results appear as `lock-reverification` lines with the runner architecture, sample number and elapsed milliseconds. Run `tooling provision native verify-lock SHA256` before and after an actual Xcode, VS or SDK update to test drift on a real host. The deterministic fixtures also edit and remove sampled SDK files in place.

On the Linux x64 development host, three consecutive `WorkflowToolchainProvider.ResolveAsync` calls for the published `linux-managed-clang` lock took 1,623.43 ms, 1,258.39 ms and 1,263.10 ms in the clean-store NativeAOT recovery run. This measures toolchain resolution and revalidation under the existing Linux profile. The Windows and macOS samples will measure their native lock path independently.

On a disposable Mac without a compatible Xcode or CLT installation, create an Apple Clang request with no version or developer-directory pins, review its `apple-clt` plan and apply with the reviewed SHA-256. Cancel the Apple installer UI and reconcile the original plan. A missing receipt or SDK layout leaves the external outcome unknown, and reusing the operation ID must leave the installer untouched. Repeat with a fresh approved operation and complete the Apple UI to verify successful reconciliation. The .NET fixture exercises these transitions with a simulated installer and a temporary receipt and SDK layout. Actual user interaction and Apple authorization require a supervised macOS session.

## Remaining platform work

The managed clang-cl and NuGet SDK compile/link lane and admission timing need results from the Windows and macOS runners. System SDK drift after an actual vendor update and Apple’s installer UI require supervised hosts. Portable MSVC and Apple SDK registration use locally supplied, reviewed payloads. Validate specific licensed bundles on their native hosts before relying on them for builds.
