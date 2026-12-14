using CMakeWorkflow.Contracts.Node;
using Wire = Capnp.Generated.ProcessEvidence;

namespace CMakeWorkflow.Host.Execution;

internal static class NativeNodeOperation
{
    internal static void Write(Wire.NodeOperation.Builder wire, NodeExecutionSpec node)
    {
        wire.SetProject(node.Project);
        wire.SetToolchainLock(node.ToolchainLock);
        wire.SetKind((ushort)node.Kind);
        wire.SetEntry(node.Entry);
        wire.SetLifecycle((ushort)node.Lifecycle);
        wire.SetNetwork((ushort)node.Network);
        wire.SetProfile((ushort)node.Profile);
        wire.SetCache(node.Cache);
        wire.SetAuthorizePublication(node.AuthorizePublication);
        wire.SetRegistry(node.Registry);
        Wire.NodeOperation.InputsListBuilder inputs = wire.InitInputs(node.Inputs.Length);
        for (int i = 0; i < inputs.Count; i++)
        {
            inputs[i].SetPath(node.Inputs[i].Path);
            inputs[i].SetSha256(node.Inputs[i].Sha256);
        }

        Wire.NodeOperation.ArtifactsListBuilder artifacts = wire.InitArtifacts(node.Artifacts.Length);
        for (int i = 0; i < artifacts.Count; i++)
        {
            NodeExecutionArtifact artifact = node.Artifacts[i];
            artifacts[i].SetName(artifact.Name);
            artifacts[i].SetPath(artifact.Path);
            artifacts[i].SetRequired(artifact.Required);
            artifacts[i].SetReportFormat(artifact.ReportFormat is { } format ? (ushort)((int)format + 1) : (ushort)0);
        }

        if (node.VsCode is { } vscode)
        {
            Wire.VsCodeOperation.Builder operation = wire.InitVsCode();
            operation.SetDistributionLock(vscode.DistributionLock);
            operation.SetTestWorkspace(vscode.TestWorkspace);
            operation.SetTestEntry(vscode.TestEntry);
            operation.SetDisplay((ushort)vscode.Display);
        }
    }

    internal static NodeExecutionSpec Read(Wire.NodeOperation.Reader wire)
    {
        if (wire.Inputs.Count > 256 || wire.Artifacts.Count > 32)
        {
            throw new InvalidDataException("Native Node.js payload exceeds its input or output limits.");
        }

        List<NodeExecutionInput> inputs = [];
        foreach (Wire.NodeInput.Reader item in wire.Inputs)
        {
            inputs.Add(new(Text(item.DecodePath()), Text(item.DecodeSha256())));
        }

        List<NodeExecutionArtifact> artifacts = [];
        foreach (Wire.NodeArtifact.Reader item in wire.Artifacts)
        {
            artifacts.Add(new(Text(item.DecodeName()), Text(item.DecodePath()), item.Required,
                item.ReportFormat == 0 ? null : (NodeTestReportFormat)(item.ReportFormat - 1)));
        }

        Wire.VsCodeOperation.Reader vscode = wire.VsCode;
        return new(Text(wire.DecodeProject()), Text(wire.DecodeToolchainLock()), (NodeOperationKind)wire.Kind)
        {
            Entry = wire.DecodeEntry(),
            Lifecycle = (NodeLifecyclePolicy)wire.Lifecycle,
            Network = (NodeNetworkPolicy)wire.Network,
            Profile = (NodeDiagnosticProfile)wire.Profile,
            Inputs = [.. inputs],
            Artifacts = [.. artifacts],
            Cache = wire.Cache,
            AuthorizePublication = wire.AuthorizePublication,
            Registry = wire.DecodeRegistry(),
            VsCode = wire.HasVsCode
                ? new(Text(vscode.DecodeDistributionLock()), Text(vscode.DecodeTestWorkspace()),
                    vscode.DecodeTestEntry(), (VsCodeDisplayPolicy)vscode.Display)
                : null
        };
    }

    private static string Text(string? value) =>
        value ?? throw new InvalidDataException("Missing native Node.js field.");
}