# Native toolchain provisioning

`CMakeWorkflow.Tooling` exposes provisioning independently of the CMake execution layer. The same `ProvisioningEngine` handles component selection, read-only inspection, reviewed plans, approval digests, resource leases, installation, verification and read-only reconciliation. The .NET API can return a `ProvisioningBinding` for any child process.

## Platform support

| Execution host and target | Compiler and runtime | SDK |
| --- | --- | --- |
| Linux x64 and GNU x64 | Existing pinned Chromium Clang, LLD and GNU runtime | Existing pinned Debian Bullseye sysroot and environment lock |
| Windows x64 and MSVC x64 | MSVC from Visual Studio or Build Tools, installed clang-cl, or pinned Chromium clang-cl with installed MSVC STL/CRT | Installed Windows SDK, or Microsoft NuGet SDK headers, x64 libraries and SDK tools with clang-cl |
| macOS ARM64 or x64, targeting ARM64 or x64 | Apple Clang, installed upstream Clang, or pinned Chromium Clang with Apple linker and libc++ | Xcode or Command Line Tools SDK in the selected developer directory |

The managed catalog has CMake 4.1.2, Ninja 1.13.1, Chromium LLVM 21.0.0, vcpkg-tool 2025-12-05 and the pinned vcpkg registry for the listed hosts. The macOS CMake bundle and universal Ninja and vcpkg releases retain the publisher's layouts. Windows SDK packages are pinned to 10.0.26100.1742 and provide SDK 10.0.26100.0. These packages require a separately installed compatible MSVC runtime. TAR.XZ extraction uses the in-process SharpCompress decoder. The first extraction sets a minimum process-wide SharpCompress LZMA2 history limit of 256 MiB for the pinned Linux sysroot. The provisioner checks the pinned archive before decoding, bounds the expanded output, and checks the published payload against the same tree identity.

Catalog assets carry archive and expanded tree SHA-256 identities. The store verifies both in staging before publishing into a side-by-side installation directory. The store verifies published content on reuse. A .NET caller can pass a digest-to-`ArtifactSource` map for explicitly trusted HTTPS mirrors or absolute local artifacts. Set `CMAKEWORKFLOW_ARTIFACT_SOURCES` to a JSON file for the CLI's `tooling provision` commands. Each key is the catalog archive digest and each value contains `kind` and `location`, for example `{"kind":"TrustedMirror","location":"https://mirror.example/tool.zip"}`. Acquisition changes the reviewed plan, while the expected archive and payload digests remain the same. [CMake release](https://github.com/Kitware/CMake/releases/tag/v4.1.2) · [Ninja release](https://github.com/ninja-build/ninja/releases/tag/v1.13.1) · [vcpkg-tool release](https://github.com/microsoft/vcpkg-tool/releases/tag/2025-12-05) · [Chromium Clang updater](https://chromium.googlesource.com/chromium/src/+/refs/tags/138.0.7204.49/tools/clang/scripts/update.py) · [Windows SDK headers and tools](https://www.nuget.org/packages/Microsoft.Windows.SDK.CPP/10.0.26100.1742) · [Windows SDK x64 libraries](https://www.nuget.org/packages/Microsoft.Windows.SDK.CPP.x64/10.0.26100.1742)

## CLI

Save a request as `native.json`. This example selects Apple Clang on Apple Silicon with an installed macOS SDK and provisions managed CMake and Ninja when required.

```json
{
  "operationId": "c0fc15c2-7604-4a2f-adc2-fd3cf27a93ec",
  "target": {
    "operatingSystem": "macos",
    "architecture": "arm64",
    "abi": "darwin",
    "triple": "arm64-apple-darwin"
  },
  "compiler": "AppleClang",
  "sdkRange": { "minimumInclusive": "14.0", "maximumExclusive": null },
  "sdkPolicy": "SystemOnly",
  "deploymentTarget": "13.0",
  "includeManagedBuildTools": true
}
```

For Intel macOS use `x64` and `x86_64-apple-darwin`. Set `developerDirectory` to an absolute Xcode app or developer directory to select an instance. `Clang` accepts an absolute `standaloneCompiler` or `useManagedCompiler: true`.

For Windows use `windows`, `x64`, `msvc` and `x86_64-pc-windows-msvc`. Set `compiler` to `Msvc` or `ClangCl`. Select an exact SDK with `sdkVersion`, an installed VS instance with `visualStudioInstance`, and an exact MSVC toolset with `msvcToolset`. For clang-cl, set `useManagedCompiler: true` to select the pinned archive. `ManagedOnly` selects the NuGet SDK for clang-cl. `PreferInstalled` with `allowManagedSdkFallback: true` permits explicit fallback to that SDK. An explicit `visualStudioInstance` or `visualStudioBootstrapper` and `visualStudioInstallDirectory` allows creation of a Visual Studio installer plan when eligible. Select the Build Tools edition with `visualStudioBuildTools: true`.

```text
CMakeWorkflow tooling provision native plan native.json > plan.json
CMakeWorkflow tooling provision native apply native.json plan.json --plan-sha SHA256
CMakeWorkflow tooling provision native reconcile native.json plan.json --plan-sha SHA256
CMakeWorkflow tooling provision native verify native.json
CMakeWorkflow tooling provision native lock native.json
CMakeWorkflow tooling provision native verify-lock SHA256
```

Read the reviewed plan and its approval SHA-256 before applying. Preserve the request, plan, approval, and operation ID for reconciliation. The Apple CLT installer can return `RequiresUserAction`; complete the Apple UI and reconcile the same plan. To request Apple's elevated `softwareupdate` path, specify the exact Command Line Tools label in `appleCltUpdateLabel`. Replan after system provisioning to select the installed compiler and SDK. Xcode is selected with a child-local `DEVELOPER_DIR`. The user chooses Xcode installation, licensing and first-launch authorization at the OS level. [Apple Command Line Tools documentation](https://developer.apple.com/documentation/xcode/installing-the-command-line-tools)

## .NET and workflow binding

Call `NativeToolchainProvisioning.DiscoverAsync`, then `PlanAsync`. Call `ApplyAsync` with the reviewed plan and `ProvisioningEngine.ApprovalSha256(plan)` for a deliberate provisioning step. `VerifyInstalledAsync` returns the verification evidence and a binding when successful. Apply that binding to the caller's `ProcessStartInfo` with `ApplyTo`. C/C++ compile and link probes exercise SDK headers and the standard library, inspect the output architecture and run it when it matches the execution host. Including managed build tools also checks configure and build with both Ninja generators, and runs CTest for a native target.

Independent callers can use `ProvisioningRequirement` for exact pins, numerical version ranges, origin constraints, preferred providers and explicit fallback. `ProvisioningRequest.PreferInstalled` ranks eligible installed candidates. Dependencies are resolved together, including exact SDK and runtime companions.

`native lock` publishes a typed Cap'n Proto lock after verification. The portable identity records component names, versions, origins, target and managed content identities. The execution lock carries selected machine-local inputs and the verified fingerprint. Installed SDK evidence is machine-bound. Execution fingerprints include selected system SDK metadata, headers and libraries, alongside compiler, linker and Visual Studio/Xcode identity. Revalidate an existing lock after an SDK or toolset update with `native verify-lock`. Publish a fresh native lock to adopt the changed environment and fingerprint inputs. Historical Linux identities and their lock reader remain available through `tooling lock` and `tooling verify`.

An explicit workflow can set `environmentProfileId` to `native-provisioned`, pass `executionLockSha256` from the receipt as `environmentLockSha256`, and specify host/target architecture and Ninja generator. Admission resolves the locked environment again and re-runs verification using installed components. Build tools must be included in the lock. For CMake, the binding supplies compiler paths, SDK root, target architecture and an optional deployment target. Activation is scoped to child processes.

## Reference designs

Platform discovery and child-local overrides were reviewed against [Xmake](https://xmake.io/guide/basic-commands/switch-toolchains.html) and [setup-cpp](https://github.com/aminya/setup-cpp). The separation of SDK payload, runtime and compiler was reviewed against [windows_support](https://github.com/hermeticbuild/windows_support), [hermetic-llvm](https://github.com/hermeticbuild/hermetic-llvm) and [PortableBuildTools](https://github.com/Data-Oriented-House/PortableBuildTools). Catalog verification and approval boundaries were reviewed against [Aqua](https://github.com/aquaproj/aqua), [Mise](https://mise.jdx.dev/dev-tools/backends/github.html) and [Epic's public Turnkey documentation](https://dev.epicgames.com/documentation/unreal-engine/using-the-platforms-dropdown-in-unreal-editor). Implementation code is original.


## Reviewed local MSVC and Apple SDK bundles

`PortableMsvcProvider.Register` and `ManagedAppleSdkProvider.Register` return registrations for the existing `ProvisioningEngine`. Supply a `VerifiedLocalNativeBundle` with an absolute local path, numerical version, archive SHA-256, extracted tree SHA-256 and a reference to the review authorizing that bundle and its intended use. The review reference is recorded in plan inputs. These providers are opt-in through the .NET API. Use a Windows x64 toolset ZIP with the standard VC toolset layout and an explicit Windows SDK dependency for MSVC. Use a TAR.GZ containing the macOS SDK root for Apple.

The repository supplies neither proprietary payloads nor mirrors. Microsoft’s redistribution lists cover identified files under edition-specific terms. An MSVC toolset bundle and the build device on which it is used require review against the applicable terms. Apple’s Xcode agreement sections 2.2 and 2.7 govern internal use on qualifying Apple-branded computers and restrict redistribution and hosting. Review the exact SDK source, authorized copying and use before registration. [Microsoft terms directory](https://visualstudio.microsoft.com/license-terms/) · [Visual Studio redistribution](https://learn.microsoft.com/en-us/visualstudio/releases/2022/redistribution) · [Xcode and Apple SDKs Agreement](https://www.apple.com/legal/sla/docs/xcode.pdf)
