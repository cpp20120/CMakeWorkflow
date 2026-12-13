namespace CMakeWorkflow.Contracts.DotNet;

/// <summary>Controls the retention and publication of an explicitly collected MSBuild binary log.</summary>
public enum DotNetBinlogRetention
{
    /// <summary>Publish only the bounded structured projection and delete the temporary binary log.</summary>
    SanitizedEvidence,

    /// <summary>Retain the binary log at a Workspace-local path and exclude it from the operation artifact catalog.</summary>
    LocalOnly,

    /// <summary>Publish the declared binary log as a verified operation artifact. The binary log may contain sensitive data.</summary>
    PublishRaw
}
