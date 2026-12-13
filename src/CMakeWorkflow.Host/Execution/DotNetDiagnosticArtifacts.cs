using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CMakeWorkflow.Contracts.DotNet;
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
            throw new InvalidDataException("The selected MSBuild binary log destination already exists or contains a logger argument separator.");
        }

        string directory = Path.GetDirectoryName(path)!;
        if (spec.BinlogRetention == DotNetBinlogRetention.SanitizedEvidence && !OperatingSystem.IsWindows())
        {
            _ = Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        else
        {
            _ = Directory.CreateDirectory(directory);
        }
        return path;
    }

    internal static async Task<ProcessArtifactEvidence?> CollectBinlogAsync(DotNetExecutionSpec spec, WorkspaceReadPaths paths,
        string output, string log, bool succeeded, CancellationToken cancellationToken)
    {
        if (spec.Binlog is null)
        {
            return null;
        }
        string name = Path.GetFileNameWithoutExtension(log);
        string runInput = paths.Require(Path.Combine(output, name + ".inputs"));
        string binlog = BinlogPath(spec, paths, runInput);
        if (!File.Exists(binlog) && !succeeded)
        {
            return null;
        }

        DotNetToolchainInstallation tools = await new DotNetToolchainService().VerifyAsync(spec.ToolchainLock, cancellationToken);
        using DurableAcceptanceStore store = new(paths.WorkspaceDirectory, readOnly: true);
        EcosystemWorkspace workspace = new(Guid.Parse(store.WorkspaceId), paths.WorkspaceDirectory);
        string cliHome = paths.Require(Path.Combine(output, "dotnet-cli-home"));
        string packages = paths.Require(Path.Combine(paths.WorkspaceDirectory, ".cmakeworkflow", "dotnet-packages"));
        DotNetBinlogInspection inspection = await DotNetBinlogInspector.InspectAsync(workspace, binlog,
            tools.DotNetExecutable, tools.CreateEnvironment(cliHome, packages), tools.SdkVersion, cancellationToken);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(inspection, DotNetWorkflowJson.Default.DotNetBinlogInspection);
        return await WriteAsync(paths, output, name + ".msbuild.json", "dotnet.diagnostics.msbuild", bytes, cancellationToken);
    }

    internal static async Task<ProcessArtifactEvidence> CollectNativeAsync(DotNetNativeCapture capture,
        WorkspaceReadPaths paths, string output, string log, CancellationToken cancellationToken)
    {
        string leaf = Path.GetFileNameWithoutExtension(log) + ".native-profile.json";
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(capture, DotNetDiagnosticArtifactJson.Default.DotNetNativeCapture);
        return await WriteAsync(paths, output, leaf, "dotnet.diagnostics.native", bytes, cancellationToken);
    }

    internal static void DeleteTemporaryBinlog(DotNetExecutionSpec? spec, WorkspaceReadPaths paths, string output, string log)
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

    private static async Task<ProcessArtifactEvidence> WriteAsync(WorkspaceReadPaths paths, string output, string leaf,
        string name, byte[] bytes, CancellationToken cancellationToken)
    {
        await using FileStream file = new(paths.Require(Path.Combine(output, leaf)), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await file.WriteAsync(bytes, cancellationToken);
        return new(name, leaf, Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length);
    }
}

internal sealed record DotNetNativeCapture(int SchemaVersion, WorkflowProfileEvidence Evidence,
    WorkflowProfileAnalysis? Analysis, string ProcessResourceScope);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DotNetNativeCapture))]
internal partial class DotNetDiagnosticArtifactJson : JsonSerializerContext;
