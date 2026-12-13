using System.Diagnostics.CodeAnalysis;
using CMakeWorkflow.CMake.Planning;
using CMakeWorkflow.Contracts.Workflows;

namespace CMakeWorkflow.CMake.Toolchains;

public static class WorkflowToolchainAdmission
{
    internal const string FingerprintProperty = "CMAKEWORKFLOW_TOOLCHAIN_FINGERPRINT";

    public static async Task<IReadOnlyDictionary<string, WorkflowToolchainRuntime>> ResolveAsync(
        WorkflowPlan plan, IWorkflowToolchainProvider? provider, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        Dictionary<string, WorkflowToolchainRuntime> selected = new(WorkflowPlanner.PathComparer);
        foreach (IGrouping<string, PlannedNode> tree in plan.Nodes
                     .Where(n => n.Definition.Kind != "inspect" && n.Toolchain is not null)
                     .GroupBy(n => n.Target.BuildDirectory, WorkflowPlanner.PathComparer))
        {
            if (provider is null)
            {
                throw new InvalidOperationException(
                    "An explicit toolchain requires a platform execution environment provider.");
            }

            WorkflowToolchainBinding binding = tree.First().Toolchain!;
            if (tree.Any(x => x.Requested.ConfigurePreset is not null))
            {
                throw new InvalidOperationException(
                    "Selected toolchain cannot override configurePreset; use a separately configured tree.");
            }

            if (tree.Any(x => x.Toolchain != binding))
            {
                throw new InvalidDataException("One build tree has conflicting toolchain bindings.");
            }

            ct.ThrowIfCancellationRequested();
            WorkflowToolchainRuntime resolved = await provider.ResolveAsync(binding, ct);
            if (resolved.Generator != binding.Generator || string.IsNullOrWhiteSpace(resolved.Fingerprint)
                                                        || !Path.IsPathFullyQualified(resolved.CMake) ||
                                                        !Path.IsPathFullyQualified(resolved.Compiler)
                                                        || (resolved.Ninja is not null &&
                                                            !Path.IsPathFullyQualified(resolved.Ninja)))
            {
                throw new InvalidDataException("Toolchain provider returned an invalid or incompatible selection.");
            }

            if (resolved.Vcpkg is { } vcpkg && tree.Any(x => x.Requested.SourceDirectory is { } source &&
                                                             !WorkflowPlanner.PathComparer.Equals(
                                                                 Path.TrimEndingDirectorySeparator(source),
                                                                 vcpkg.ManifestRoot)))
            {
                throw new InvalidOperationException(
                    "The vcpkg dependency plan belongs to a different project directory.");
            }

            if (resolved.Vcpkg is { } packages && tree.Any(node => node.VariantBinding?.KitLockSha256 is not null))
            {
                resolved = resolved with { Vcpkg = packages with { NativeKit = true } };
            }

            selected.Add(tree.Key, resolved);
        }

        return selected;
    }

    [SuppressMessage("Design", "CA1002",
        Justification =
            "Produces the owned List assigned to WorkflowReport.Toolchains by WorkflowRunner; this is an internal report-building result.")]
    public static List<WorkflowToolchainIdentity> Identities(
        IReadOnlyDictionary<string, WorkflowToolchainRuntime> selected) =>
    [
        .. selected.OrderBy(p => p.Key, WorkflowPlanner.PathComparer).Select(pair =>
            new WorkflowToolchainIdentity(pair.Key, pair.Value.CMake, pair.Value.Ninja,
                pair.Value.Compiler, pair.Value.Sdk, pair.Value.EnvironmentProfileId,
                pair.Value.Generator, pair.Value.Fingerprint)
            {
                Linux = pair.Value.Linux
            })
    ];

    public static void RequireSameIdentity(IReadOnlyList<WorkflowToolchainIdentity> recorded,
        IReadOnlyDictionary<string, WorkflowToolchainRuntime> selected)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        List<WorkflowToolchainIdentity> current = Identities(selected);
        if (recorded.Count != current.Count || recorded.Where((a, i) => a != current[i]).Any())
        {
            throw new InvalidDataException(
                "Toolchain/environment changed since the checkpoint. Resume is unsafe; reconcile explicitly.");
        }
    }

    // An existing configured CMake tree cannot be silently rebound to a different compiler,
    // generator or Ninja executable, including when somebody edited the tree after preflight.
    public static void ValidateBuildTree(string buildDirectory, WorkflowToolchainRuntime? selected)
    {
        string cache = Path.Combine(buildDirectory, "CMakeCache.txt");
        if (!File.Exists(cache))
        {
            return;
        }

        Dictionary<string, string> properties = new(StringComparer.Ordinal);
        foreach (string line in File.ReadLines(cache))
        {
            if (line.Length == 0 || line[0] is '/' or '#')
            {
                continue;
            }

            int split = line.IndexOf('=', StringComparison.Ordinal);
            int colon = line.IndexOf(':', StringComparison.Ordinal);
            if (split > colon && colon > 0)
            {
                properties[line[..colon]] = line[(split + 1)..];
            }
        }

        if (properties.TryGetValue(FingerprintProperty, out string? fingerprint) ||
            selected?.RequireConfiguredFingerprint == true)
        {
            if (selected?.RequireConfiguredFingerprint != true || fingerprint != selected.Fingerprint ||
                !properties.TryGetValue("CMAKE_COMMAND", out string? cmake) ||
                !EqualPath(cmake, selected.CMake))
            {
                throw new InvalidOperationException(
                    "Configured CMake tree has a different toolchain identity. Use the original binding or a new build tree.");
            }
        }

        if (selected is null)
        {
            return;
        }

        if (selected.LinuxCompiler is { } linux &&
            (properties.GetValueOrDefault("CMAKE_SYSROOT") != linux.Sysroot ||
             properties.GetValueOrDefault("CMAKE_LINKER") != linux.Linker ||
             properties.GetValueOrDefault("CMAKE_C_COMPILER_TARGET") != linux.TargetTriple ||
             properties.GetValueOrDefault("CMAKE_CXX_COMPILER_TARGET") != linux.TargetTriple))
        {
            throw new InvalidOperationException(
                "Configured Linux SDK, linker or target differs from the managed selection.");
        }

        if ((selected.AppleArchitecture is not null || selected.EnvironmentProfileId == "macos-appleclang") &&
            (properties.GetValueOrDefault("CMAKE_OSX_SYSROOT") != selected.Sdk ||
             properties.GetValueOrDefault("CMAKE_OSX_ARCHITECTURES") != (selected.AppleArchitecture ?? "arm64") ||
             (selected.AppleDeploymentTarget is not null &&
              properties.GetValueOrDefault("CMAKE_OSX_DEPLOYMENT_TARGET") != selected.AppleDeploymentTarget)))
        {
            throw new InvalidOperationException(
                "Configured macOS SDK or architecture differs from the AppleClang Kit.");
        }

        if (selected.Vcpkg is { } vcpkg &&
            (properties.GetValueOrDefault("VCPKG_INSTALLED_DIR") != vcpkg.InstalledDirectory ||
             properties.GetValueOrDefault("VCPKG_TARGET_TRIPLET") != vcpkg.Triplet ||
             properties.GetValueOrDefault("VCPKG_HOST_TRIPLET") != vcpkg.Triplet ||
             properties.GetValueOrDefault("VCPKG_MANIFEST_DIR") != vcpkg.ManifestRoot ||
             properties.GetValueOrDefault("CMAKE_TOOLCHAIN_FILE") != vcpkg.VcpkgToolchain ||
             properties.GetValueOrDefault("VCPKG_CHAINLOAD_TOOLCHAIN_FILE") != vcpkg.ChainloadToolchain ||
             properties.GetValueOrDefault("VCPKG_MANIFEST_INSTALL") != "OFF"))
        {
            throw new InvalidOperationException(
                "Configured vcpkg package selection differs from the approved project dependencies.");
        }

        if (selected.Vcpkg is { NativeKit: true } &&
            (!properties.TryGetValue("CMAKE_PROJECT_INCLUDE", out string? hook) ||
             !EqualPath(hook, NativeVcpkgProjectHook.Verify(buildDirectory))))
        {
            throw new InvalidOperationException("Configured native vcpkg project hook differs from the admitted Kit.");
        }

        if (properties.TryGetValue("CMAKE_GENERATOR", out string? generator) && generator != selected.Generator)
        {
            throw new InvalidOperationException("Configured generator differs from selected toolchain.");
        }

        static bool EqualPath(string observed, string selected) =>
            WorkflowPlanner.PathComparer.Equals(Path.GetFullPath(observed), Path.GetFullPath(selected));

        if (properties.TryGetValue("CMAKE_CXX_COMPILER", out string? compiler) &&
            !EqualPath(compiler, selected.Compiler))
        {
            throw new InvalidOperationException(
                "CMake cache compiler differs from selected toolchain; use a new build tree.");
        }

        if (selected.CCompiler is not null &&
            properties.TryGetValue("CMAKE_C_COMPILER", out string? cc) && !EqualPath(cc, selected.CCompiler))
        {
            throw new InvalidOperationException(
                "CMake cache C compiler differs from selected toolchain; use a new build tree.");
        }

        if (selected.Ninja is not null && properties.TryGetValue("CMAKE_MAKE_PROGRAM", out string? ninja)
                                       && !EqualPath(ninja, selected.Ninja))
        {
            throw new InvalidOperationException(
                "CMake cache build tool differs from selected Ninja; use a new build tree.");
        }
    }
}