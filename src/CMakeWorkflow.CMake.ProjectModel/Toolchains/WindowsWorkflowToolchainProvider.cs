using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Core;
using CMakeWorkflow.Tooling.Toolchains;

namespace CMakeWorkflow.CMake.Toolchains;

// Opt-in runtime resolver. Discovery is authoritative for candidate IDs; the
// requested environment is captured once per workflow (not once per node).
// None of the captured values ever enters the RPC protocol or persistent report.
public sealed class WindowsWorkflowToolchainProvider : IWorkflowToolchainProvider
{
    public async Task<WorkflowToolchainRuntime> ResolveAsync(WorkflowToolchainBinding binding, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Explicit Windows toolchains require Windows.");
        }

        // Discovery currently verifies only Hostx64/x64 MSVC and the x64 SDK libs.
        // A future architecture-aware candidate model must precede cross-target execution.
        if (binding.HostArchitecture != "x64" || binding.TargetArchitecture != "x64")
        {
            throw new NotSupportedException("Executable toolchain binding currently supports x64 -> x64 only.");
        }

        bool requireMsvc = binding.EnvironmentProfileId == "windows-msvc";
        if (requireMsvc && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture !=
            System.Runtime.InteropServices.Architecture.X64)
        {
            throw new PlatformNotSupportedException("The MSVC Kit requires a Windows x64 Host.");
        }

        ToolchainInventory inventory = await WindowsToolchains.DiscoverAsync(ct);
        ToolchainResolution selected = WindowsToolchains.Resolve(inventory, new ToolchainSelection(
            binding.CMakeCandidateId, binding.NinjaCandidateId, binding.CompilerCandidateId,
            binding.SdkCandidateId, requireMsvc ? null : binding.EnvironmentProfileId, binding.Generator));
        if (selected.Status != "resolved" || selected.CMake is null || selected.Compiler is null)
        {
            throw new InvalidOperationException("Cannot activate requested toolchain: " +
                                                string.Join("; ", selected.Diagnostics));
        }

        if (requireMsvc && (selected.Compiler.Flavor != "msvc" || selected.Sdk is null ||
                            selected.EnvironmentProfileId is null))
        {
            throw new InvalidOperationException(
                "The MSVC Kit requires an MSVC toolset, Windows SDK and VS developer environment.");
        }

        // This execution adapter supports Ninja. VS generators also need an
        // instance/architecture-specific project-system binding, not just PATH.
        if (binding.Generator is not ("Ninja" or "Ninja Multi-Config"))
        {
            throw new NotSupportedException(
                "Visual Studio generator execution binding is not yet supported; use Ninja.");
        }

        Dictionary<string, string> variables = new(StringComparer.OrdinalIgnoreCase);
        if (selected.EnvironmentProfileId is not null)
        {
            DeveloperEnvironmentSnapshot snapshot = await WindowsToolchains.InspectEnvironmentAsync(inventory,
                new DeveloperEnvironmentRequest(selected.EnvironmentProfileId,
                    binding.HostArchitecture, binding.TargetArchitecture,
                    selected.Sdk?.Version, selected.Compiler.Flavor == "msvc" ? selected.Compiler.Version : null), ct);
            foreach ((string? key, string? value) in snapshot.VisibleVariables)
            {
                variables[key] = value;
            }

            if (selected.Sdk?.Version is { } sdkVersion &&
                (!variables.TryGetValue("WindowsSDKVersion", out string? actualSdk) ||
                 !string.Equals(actualSdk.TrimEnd('\\', '/'), sdkVersion.TrimEnd('\\', '/'),
                     StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("VsDevCmd activated a different Windows SDK than selected.");
            }

            if (selected.Compiler.Flavor == "msvc")
            {
                if (!variables.TryGetValue("VCToolsInstallDir", out string? vcRoot) ||
                    !Path.GetFullPath(selected.Compiler.Path).StartsWith(
                        Path.GetFullPath(vcRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("VsDevCmd activated another MSVC toolset than selected.");
                }

                if (!string.Equals(variables.GetValueOrDefault("VSCMD_ARG_TGT_ARCH"),
                        binding.TargetArchitecture, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("VsDevCmd target architecture mismatch.");
                }
            }
        }
        else if (selected.Compiler.Flavor is "msvc" or "clang-cl" or "clang")
        {
            throw new InvalidOperationException("MSVC ABI compilation needs a developer environment.");
        }

        // Select exact executables. CMake is invoked by absolute path; selected
        // Ninja and compiler directories take precedence over ambient PATH.
        IEnumerable<string?> dirs = new[]
            {
                Path.GetDirectoryName(selected.Compiler.Path),
                selected.Ninja is null ? null : Path.GetDirectoryName(selected.Ninja.Path),
                Path.GetDirectoryName(selected.CMake.Path)
            }
            .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase);
        string inheritedPath = variables.TryGetValue("PATH", out string? activatedPath)
            ? activatedPath
            : Environment.GetEnvironmentVariable("PATH") ?? "";
        variables["PATH"] = string.Join(Path.PathSeparator.ToString(), dirs.Append(inheritedPath));
        foreach (string? executable in new[] { selected.CMake.Path, selected.Compiler.Path, selected.Ninja?.Path })
        {
            if (executable is not null && !File.Exists(executable))
            {
                throw new FileNotFoundException("Toolchain executable disappeared after discovery.", executable);
            }
        }

        // Bind exact tool executables, not just their installation paths. This
        // prevents a replaced binary from silently matching the same candidate ID.
        List<string> executableHashes = [];
        foreach (string? executable in new[] { selected.CMake.Path, selected.Compiler.Path, selected.Ninja?.Path })
        {
            if (executable is not null)
            {
                executableHashes.Add(await CommandExecution.Sha256Async(executable, ct));
            }
        }

        string fingerprintText = string.Join("\n", selected.CMake.Id, selected.Ninja?.Id,
            selected.Compiler.Id, selected.Sdk?.Id, selected.EnvironmentProfileId, binding.Generator,
            binding.HostArchitecture, binding.TargetArchitecture,
            string.Join(";", executableHashes),
            string.Join("\n", variables.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.Key.ToUpperInvariant() + "=" + x.Value)));
        string fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprintText)));
        return new(selected.CMake.Path, selected.Ninja?.Path, selected.Compiler.Path,
            selected.Sdk?.Path, requireMsvc ? binding.EnvironmentProfileId : selected.EnvironmentProfileId,
            binding.Generator,
            fingerprint, variables)
        {
            RequireConfiguredFingerprint = requireMsvc,
            CCompiler = requireMsvc ? selected.Compiler.Path : null,
            CTest = requireMsvc ? Path.Combine(Path.GetDirectoryName(selected.CMake.Path)!, "ctest.exe") : null
        };
    }
}