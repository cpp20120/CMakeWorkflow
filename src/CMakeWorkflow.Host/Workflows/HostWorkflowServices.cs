using CMakeWorkflow.CMake.Toolchains;
using CMakeWorkflow.Core;
using CMakeWorkflow.Profiling.Workflows;

namespace CMakeWorkflow.Host.Workflows;

internal delegate ValueTask<HostProfileLease> HostProfileFactory(bool nativeEvidence, bool nativeAnalysis,
    CancellationToken cancellationToken);

// The composition boundary owns the extension scope, not the scheduler. The
// runner borrows the typed extension for one admitted operation and drains it
// before the owner is released.
internal sealed class HostProfileLease(IWorkflowOperationExecutor executor, IAsyncDisposable? owner = null)
    : IAsyncDisposable
{
    private IAsyncDisposable? owner = owner;
    internal IWorkflowOperationExecutor Executor { get; } = executor;

    // Owned by one coordinator execution. Explicit disposal before terminal
    // publication and the enclosing await using execute on that same lifetime.
    public async ValueTask DisposeAsync()
    {
        if (owner is not null)
        {
            try
            {
                await owner.DisposeAsync();
            }
            finally
            {
                owner = null;
            }
        }
    }
}

internal sealed class HostWorkflowServices(Func<string?, string?, IWorkflowToolchainProvider> createToolchain,
    IWorkflowToolchainProvider inspectionToolchains, HostProfileFactory createProfile)
{
    internal static HostWorkflowServices Default { get; } = new(CreateBoundToolchain, new WorkflowToolchainProvider(),
        (nativeEvidence, nativeAnalysis, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new HostProfileLease(new ProfileWorkflowExecutor(
                recordNativeEvidence: nativeEvidence, recordNativeAnalysis: nativeAnalysis)));
        });

    internal IWorkflowToolchainProvider InspectionToolchains { get; } = inspectionToolchains;
    internal IWorkflowToolchainProvider ToolchainFor(string? sourceId, string? sourceRoot) => createToolchain(sourceId, sourceRoot);
    internal ValueTask<HostProfileLease> ProfileForAsync(bool nativeEvidence, bool nativeAnalysis, CancellationToken ct) =>
        createProfile(nativeEvidence, nativeAnalysis, ct);

    // Source identity and root are operation inputs, not root services.
    internal static IWorkflowToolchainProvider CreateBoundToolchain(string? sourceId, string? sourceRoot) =>
        new WorkflowToolchainProvider(sourceId, sourceRoot);

    internal static IWorkflowToolchainProvider CreateBoundToolchain(string? sourceId, string? sourceRoot,
        IEnumerable<IWorkflowToolchainProfileProvider> extensions) =>
        new WorkflowToolchainProvider(sourceId, sourceRoot, extensions);
}
