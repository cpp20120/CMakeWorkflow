using System.Reflection;
using CMakeWorkflow.CMake;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.CMake.Planning;
using CMakeWorkflow.CMake.Recovery;
using CMakeWorkflow.CMake.Toolchains;
using CMakeWorkflow.Contracts.Workflows;

namespace CMakeWorkflow.Host.Tests.Durability;

internal static class DispatchBindingBoundaryTests
{
    internal static void Run()
    {
        Assembly executor = typeof(WorkflowCommand).Assembly;
        Require(!executor.GetReferencedAssemblies().Any(static reference => reference.Name is { } name &&
                                                                            (name == "CMakeWorkflow.Binary.Capnp" ||
                                                                             name.StartsWith("Capnp.",
                                                                                 StringComparison.Ordinal) ||
                                                                             name.StartsWith("Microsoft.Data.Sqlite",
                                                                                 StringComparison.Ordinal) ||
                                                                             name.StartsWith("SQLitePCLRaw",
                                                                                 StringComparison.Ordinal))),
            "CMake executor still references a binary or SQLite implementation assembly.");
        Assembly persistence = typeof(WorkflowDispatchBindingCodec).Assembly;
        Require(persistence.GetName().Name == "CMakeWorkflow.Execution.Persistence" &&
                typeof(StandaloneWorkflowEvidence).Assembly == persistence &&
                typeof(IncrementalCheckpointRows).Assembly == persistence &&
                typeof(WorkflowCheckpoint).Assembly == persistence && typeof(RecoveryFaults).Assembly == persistence &&
                !persistence.GetReferencedAssemblies().Any(static reference => reference.Name == "CMakeWorkflow.CMake"),
            "Execution checkpoint or dispatch codec ownership is incorrect.");
        Require(typeof(WorkflowCommandDispatcher).Assembly.GetName().Name == "CMakeWorkflow.Profiling",
            "Historical ordered dispatcher belongs to the profiling adapter.");

        WorkflowToolSelection tool = new("system", "1", null, new string('a', 64));
        WorkflowToolchainRuntime runtime = new("cmake", "ninja", "clang++", "sdk", "profile", "Ninja",
            "runtime-fingerprint",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Z"] = "last", ["A"] = "first" })
        {
            Linux = new(tool, tool, tool, "clang", new string('b', 64), new string('c', 64), "x86_64-linux-gnu")
            {
                EnvironmentLockSha256 = new string('d', 64),
                VcpkgProjectSha256 = new string('e', 64)
            },
            Vcpkg = new("manifest", "installed", "vcpkg.cmake", "chainload.cmake", "x64-linux"),
            VcpkgReceiptIdentity = new string('f', 64)
        };
        Dictionary<string, WorkflowToolchainRuntime> toolchains = new(WorkflowPlanner.PathComparer)
        {
            ["build"] = runtime
        };
        Dictionary<string, CompilerCacheProfile> cache = new(StringComparer.Ordinal)
        {
            ["cache"] = new("cache", "ccache", "ccache", "ccache.conf", null, null, false, "cache-fingerprint")
        };
        PlannedNode configure = new(new WorkflowNode { Id = "configure", Kind = "configure" },
            new("build", "all", "Debug"),
            "work", [], new("build", "Debug", "preset", "source", "strict", "managed", "Ninja"), new(), [])
        {
            CompilerCacheProfile = "cache",
            ManifestArtifacts = new("snapshot", "inputs/", "source", "outputs", new Dictionary<string, string>(),
                static _ => { })
        };
        PlannedNode build = configure with
        {
            Definition = new() { Id = "build", Kind = "build" },
            Dependencies = ["configure"],
            CompilerCacheProfile = "absent",
            ManifestArtifacts = null
        };
        PlannedNode run = new(new WorkflowNode { Id = "run", Kind = "run" }, new("other-build", "test", null),
            "other-work", ["build"], new("other-build"), new(), []);
        Verify(new("workflow", "manifest", [configure, build, run]), toolchains, cache);
        Verify(new("workflow", "manifest", [run]), toolchains, cache);
        Verify(new("workflow", "manifest", []), toolchains, cache);
        Console.WriteLine("Dispatch binding bytes and execution persistence assembly boundaries passed.");
    }

    private static void Verify(WorkflowPlan plan, IReadOnlyDictionary<string, WorkflowToolchainRuntime> toolchains,
        IReadOnlyDictionary<string, CompilerCacheProfile> cache)
    {
        ReadOnlySpan<bool> modes = [false, true];
        foreach (bool documentPlan in modes)
        {
            string? canonical = documentPlan ? "canonical" : null;
            string? snapshot = documentPlan ? "snapshot" : null;
            byte[] expected = LegacyDispatchBinding.Encode("operation", "workspace", "request", "document", "blob",
                canonical, "manifest", "results", 3, plan, toolchains, cache, snapshot, documentPlan);
            byte[] actual = WorkflowDispatchBinding.Encode("operation", "workspace", "request", "document", "blob",
                canonical, "manifest", "results", 3, plan, toolchains, cache, snapshot, documentPlan);
            Require(actual.AsSpan().SequenceEqual(expected), "Dispatch binding canonical bytes changed.");
            Require(
                WorkflowDispatchBinding.Identity(actual, documentPlan) ==
                LegacyDispatchBinding.Identity(expected, documentPlan),
                "Dispatch binding identity changed.");
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidDataException(message);
        }
    }
}