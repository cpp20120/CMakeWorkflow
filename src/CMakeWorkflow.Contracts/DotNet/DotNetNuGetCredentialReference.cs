namespace CMakeWorkflow.Contracts.DotNet;

/// <summary>Requests a named NuGet source credential that is configured on the execution host.</summary>
/// <param name="SourceName">The source key in the selected NuGet configuration file.</param>
/// <param name="BindingKey">A non-secret identifier for the host's credential binding.</param>
public sealed record DotNetNuGetCredentialReference(string SourceName, string BindingKey);
