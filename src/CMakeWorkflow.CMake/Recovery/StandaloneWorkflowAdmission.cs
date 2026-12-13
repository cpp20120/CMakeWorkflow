using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.CMake.Planning;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.CMake.Toolchains;

namespace CMakeWorkflow.CMake.Recovery;

// Planning/admission stays with the executor; the store never resolves toolchains or plans.
internal static class StandaloneWorkflowAdmission
{
    internal static Task<WorkflowPlan> LoadPlanAsync(StandaloneWorkflowEvidence.Input input, WorkflowReport checkpoint,
        CancellationToken ct) =>
        WorkflowPlanner.LoadDocumentAsync(input.Source, StandaloneWorkflowEvidence.DecodeManifest(input.Manifest),
            input.SourceSha, checkpoint.Nodes.Select(node => node.Id).ToArray(), input.Controller, ct);

    internal static async Task PublishAsync(string directory, string? controller, WorkflowPlan plan, int jobs,
        byte[] manifest, IReadOnlyDictionary<string, WorkflowToolchainRuntime> toolchains, CancellationToken ct)
    {
        StandaloneWorkflowEvidence.Input input = new(Guid.NewGuid().ToString("N"), plan.File, plan.ManifestHash,
            manifest, [],
            controller is null ? null : Path.GetFullPath(controller), jobs);
        Dictionary<string, CompilerCacheProfile> cache = await CompilerCacheProfile.ResolveAsync(plan, ct);
        byte[] dispatch = EncodePlan(input, directory, plan, toolchains, cache);
        ct.ThrowIfCancellationRequested();
        StandaloneWorkflowEvidence.Publish(directory, input with { Plan = dispatch });
    }

    internal static async Task VerifyPlanAsync(StandaloneWorkflowEvidence evidence,
        StandaloneWorkflowEvidence.Input input, WorkflowPlan plan,
        IReadOnlyDictionary<string, WorkflowToolchainRuntime> toolchains, CancellationToken ct)
    {
        Dictionary<string, CompilerCacheProfile> cache = await CompilerCacheProfile.ResolveAsync(plan, ct);
        if (!input.Plan.AsSpan().SequenceEqual(EncodePlan(input, evidence.DirectoryPath, plan, toolchains, cache)))
        {
            throw new InvalidDataException("Standalone workflow dispatch plan changed.");
        }
    }

    private static byte[] EncodePlan(StandaloneWorkflowEvidence.Input input, string directory, WorkflowPlan plan,
        IReadOnlyDictionary<string, WorkflowToolchainRuntime> toolchains,
        IReadOnlyDictionary<string, CompilerCacheProfile> cache) =>
        WorkflowDispatchBinding.Encode(input.Operation, input.Operation,
            StandaloneWorkflowEvidence.RequestDigest(input), StandaloneWorkflowEvidence.DocumentId(input),
            StandaloneWorkflowEvidence.Hex(input.Manifest),
            StandaloneWorkflowEvidence.CanonicalManifestDigest(input.Manifest), input.Source,
            directory, input.Jobs, plan, toolchains, cache, null, documentPlan: true);
}