using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Tooling.Provisioning;

internal static class WindowsSdkProvider
{
    internal static ManagedArchiveProvider Create(IToolingRuntime runtime, VerifiedCMakeInstaller? installer,
        string store,
        IReadOnlyDictionary<string, ArtifactSource>? sources = null)
    {
        ProvisioningProviderId id = new("windows-sdk-nuget");
        return new(runtime, installer, store, ManagedComponentCatalog.Components
            .Where(component => component.Provider == id.Value).Select(component => component.Release), id, sources);
    }
}