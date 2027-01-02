using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Core;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.DotNet.ProjectModel;
using CMakeWorkflow.DotNet.Tooling;
using CMakeWorkflow.Ecosystems;
using CMakeWorkflow.Host.Workflows;

namespace CMakeWorkflow.Host.Execution;

internal static class DotNetDiagnosticArtifacts
{
    private const string PrivateDirectory = ".msbuild-capture";

    internal static string PrepareBinlog(DotNetExecutionSpec spec, WorkspaceReadPaths paths, string runInput)
    {
        string path = BinlogPath(spec, paths, runInput);
        if (path.AsSpan().ContainsAny(';', '"') || Path.Exists(path))
        {
            throw new InvalidDataException(
                "The selected MSBuild binary log destination already exists or contains a logger argument separator.");
        }

        string directory = Path.GetDirectoryName(path)!;
        _ = spec.BinlogRetention == DotNetBinlogRetention.SanitizedEvidence && !OperatingSystem.IsWindows()
            ? Directory.CreateDirectory(directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)
            : Directory.CreateDirectory(directory);

        return path;
    }

    internal static async Task<ProcessArtifactEvidence?> CollectBinlogAsync(DotNetExecutionSpec spec,
        WorkspaceReadPaths paths,
        string output, string log, bool succeeded, ImmutableArray<ProcessArtifactEvidence> artifacts,
        DotNetToolchainService toolchains, CancellationToken cancellationToken)
    {
        if (spec.Binlog is null)
        {
            return null;
        }

        string name = Path.GetFileNameWithoutExtension(log);
        string runInput = paths.Require(Path.Combine(output, name + ".inputs"));
        ProcessArtifactEvidence? raw = spec.BinlogRetention == DotNetBinlogRetention.PublishRaw
            ? artifacts.FirstOrDefault(evidence =>
                evidence.Name == spec.Artifacts.Single(artifact => artifact.Path == spec.Binlog).Name)
            : null;
        string binlog = raw is null ? BinlogPath(spec, paths, runInput) : paths.Require(Path.Combine(output, raw.Leaf));
        if (!File.Exists(binlog) && !succeeded)
        {
            return null;
        }

        (EcosystemWorkspace workspace, DotNetToolchainInstallation tools,
                IReadOnlyDictionary<string, string> environment) =
            await BindInspectorAsync(spec, paths, output, toolchains, cancellationToken);
        DotNetBinlogInspection inspection = await DotNetBinlogInspector.SummarizeAsync(workspace, binlog,
            tools.DotNetExecutable, environment, tools.SdkVersion, cancellationToken);
        if (raw is not null && (inspection.SourceBytes != raw.Length || inspection.SourceSha256 != raw.Sha256))
        {
            throw new InvalidDataException("MSBuild binlog changed since artifact publication.");
        }

        byte[] bytes =
            JsonSerializer.SerializeToUtf8Bytes(inspection, DotNetWorkflowJson.Default.DotNetBinlogInspection);
        return await WriteAsync(paths, output, name + ".msbuild.json", "dotnet.diagnostics.msbuild", bytes,
            cancellationToken);
    }

    internal static async Task<ProcessArtifactEvidence?> CollectEventPipeAsync(DotNetExecutionSpec spec,
        WorkspaceReadPaths paths, string output, string log, ImmutableArray<ProcessArtifactEvidence> artifacts,
        DotNetToolchainService toolchains, CancellationToken cancellationToken)
    {
        if (spec.Profile != DotNetDiagnosticProfile.EventPipe)
        {
            return null;
        }

        NodeExecutionArtifact trace = spec.Artifacts.Single(artifact =>
            artifact.Path.StartsWith("@run/", StringComparison.Ordinal) &&
            artifact.Path.EndsWith(".nettrace", StringComparison.OrdinalIgnoreCase));
        ProcessArtifactEvidence? raw = artifacts.FirstOrDefault(evidence => evidence.Name == trace.Name);
        if (raw is null)
        {
            return null;
        }

        (EcosystemWorkspace workspace, DotNetToolchainInstallation tools,
                IReadOnlyDictionary<string, string> environment) =
            await BindInspectorAsync(spec, paths, output, toolchains, cancellationToken);
        DotNetEventPipeInspection inspection = await DotNetEventPipeInspector.InspectAsync(workspace,
            paths.Require(Path.Combine(output, raw.Leaf)), tools.DotNetExecutable, environment, cancellationToken);
        if (inspection.SourceBytes != raw.Length || inspection.SourceSha256 != raw.Sha256)
        {
            throw new InvalidDataException("EventPipe trace changed since artifact publication.");
        }

        string leaf = Path.GetFileNameWithoutExtension(log) + ".eventpipe.json";
        byte[] bytes =
            JsonSerializer.SerializeToUtf8Bytes(inspection, DotNetWorkflowJson.Default.DotNetEventPipeInspection);
        return await WriteAsync(paths, output, leaf, "dotnet.diagnostics.eventpipe", bytes, cancellationToken);
    }

    internal static async Task<ProcessArtifactEvidence> CollectNativeAsync(DotNetNativeCapture capture,
        WorkspaceReadPaths paths, string output, string log, CancellationToken cancellationToken)
    {
        string leaf = Path.GetFileNameWithoutExtension(log) + ".native-profile.json";
        byte[] bytes =
            JsonSerializer.SerializeToUtf8Bytes(capture, DotNetDiagnosticArtifactJson.Default.DotNetNativeCapture);
        return await WriteAsync(paths, output, leaf, "dotnet.diagnostics.native", bytes, cancellationToken);
    }

    internal static void DeleteTemporaryBinlog(DotNetExecutionSpec? spec, WorkspaceReadPaths paths, string output,
        string log)
    {
        if (spec is not { Binlog: not null, BinlogRetention: DotNetBinlogRetention.SanitizedEvidence })
        {
            return;
        }

        string runInput = paths.Require(Path.Combine(output, Path.GetFileNameWithoutExtension(log) + ".inputs"));
        string path = BinlogPath(spec, paths, runInput);
        string directory = Path.GetDirectoryName(path)!;
        if (Directory.Exists(directory))
        {
            File.Delete(path);
            Directory.Delete(directory);
        }
    }

    private static string BinlogPath(DotNetExecutionSpec spec, WorkspaceReadPaths paths, string runInput) =>
        paths.Require(spec.BinlogRetention == DotNetBinlogRetention.SanitizedEvidence
            ? Path.Combine(runInput, PrivateDirectory, "capture.binlog")
            : spec.Binlog!.StartsWith("@run/", StringComparison.Ordinal)
                ? Path.Combine(runInput, spec.Binlog[5..])
                : Path.Combine(paths.WorkspaceDirectory, spec.Binlog));

    private static async Task<(EcosystemWorkspace Workspace, DotNetToolchainInstallation Tools,
            IReadOnlyDictionary<string, string> Environment)>
        BindInspectorAsync(DotNetExecutionSpec spec, WorkspaceReadPaths paths, string output,
            DotNetToolchainService toolchains, CancellationToken cancellationToken)
    {
        DotNetToolchainInstallation tools =
            await toolchains.VerifyAsync(spec.ToolchainLock, cancellationToken);
        using DurableAcceptanceStore store = new(paths.WorkspaceDirectory, readOnly: true);
        EcosystemWorkspace workspace = new(Guid.Parse(store.WorkspaceId), paths.WorkspaceDirectory);
        string cliHome = paths.Require(Path.Combine(output, "dotnet-cli-home"));
        string packages = paths.Require(Path.Combine(paths.WorkspaceDirectory, ".cmakeworkflow", "dotnet-packages"));
        return (workspace, tools, tools.CreateEnvironment(cliHome, packages));
    }

    private static async Task<ProcessArtifactEvidence> WriteAsync(WorkspaceReadPaths paths, string output, string leaf,
        string name, byte[] bytes, CancellationToken cancellationToken)
    {
        // Generated summaries are durable process artifacts and must use the same
        // snapshot-leaf namespace as declared outputs and the checkpoint codec.
        leaf = "process-artifact-" + leaf;
        await using FileStream file = new(paths.Require(Path.Combine(output, leaf)), FileMode.CreateNew,
            FileAccess.Write, FileShare.None);
        await file.WriteAsync(bytes, cancellationToken);
        return new(name, leaf, Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length);
    }
}

internal sealed record DotNetNativeCapture(
    int SchemaVersion,
    WorkflowProfileEvidence Evidence,
    WorkflowProfileAnalysis? Analysis,
    string ProcessResourceScope);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DotNetNativeCapture))]
internal partial class DotNetDiagnosticArtifactJson : JsonSerializerContext;
