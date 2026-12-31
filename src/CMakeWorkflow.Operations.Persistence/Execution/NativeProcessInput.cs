using CMakeWorkflow.Contracts.Docker;
using System.Text.Json;
using Capnp.Managed;
using CMakeWorkflow.Binary.Capnp;
using Wire = Capnp.Generated.ProcessEvidence;

namespace CMakeWorkflow.Host.Execution;

internal static class NativeProcessInput
{
    private static readonly MessageLimits Limits = CapnpWire.Limits with { MaxTextBytes = 2 * 1024 * 1024 };

    internal static byte[] Encode(ProcessWorkflowManifest manifest, string sourceSha)
    {
        MessageBuilder message = new(Limits);
        Wire.ProcessInput.Builder root = Wire.ProcessInput.InitRoot(message);
        root.SetVersion(1);
        root.SetSourceSha256(sourceSha);
        Wire.ProcessInput.NodesListBuilder nodes = root.InitNodes(manifest.Nodes.Count);
        for (int i = 0; i < nodes.Count; i++)
        {
            WriteNode(nodes[i], manifest.Nodes[i]);
        }

        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    private static void WriteNode(Wire.ProcessInputNode.Builder wire, ProcessWorkflowNode node)
    {
        wire.SetId(node.Id);
        wire.SetCmakeBuildDirectory(node.CMakeBuildDirectory);
        if (node.Docker is { } docker)
        {
            wire.SetDockerSpec(JsonSerializer.Serialize(docker, DockerWorkflowJson.Default.DockerExecutionSpec));
        }

        wire.SetExecutable(node.Executable);
        wire.SetDirectory(node.WorkingDirectory);
        wire.SetExclusive(node.Exclusive);
        wire.SetTimeoutSeconds((uint)(node.TimeoutSeconds ?? 0));
        if (node.Node is { } provider)
        {
            NativeNodeOperation.Write(wire.InitNode(), provider);
        }

        if (node.DotNet is { } dotNet)
        {
            NativeDotNetOperation.Write(wire.InitDotNet(), dotNet);
        }

        if (node.Arguments is { } arguments)
        {
            Wire.ProcessInputNode.ArgumentsListBuilder list = wire.InitArguments(arguments.Count);
            for (int i = 0; i < list.Count; i++)
            {
                list.Set(i, arguments[i]);
            }
        }

        if (node.Dependencies is { } dependencies)
        {
            Wire.ProcessInputNode.DependenciesListBuilder list = wire.InitDependencies(dependencies.Count);
            for (int i = 0; i < list.Count; i++)
            {
                list.Set(i, dependencies[i]);
            }
        }

        if (node.Resources is { } resources)
        {
            Wire.ProcessInputNode.ResourcesListBuilder list = wire.InitResources(resources.Count);
            for (int i = 0; i < list.Count; i++)
            {
                list.Set(i, resources[i]);
            }
        }

        if (node.Environment is { } environment)
        {
            Wire.ProcessInputNode.EnvironmentListBuilder entries = wire.InitEnvironment(environment.Count);
            int i = 0;
            foreach ((string key, string value) in environment)
            {
                entries[i].SetKey(key);
                entries[i++].SetValue(value);
            }
        }
    }

    internal static ProcessWorkflowManifest Decode(byte[] frame, string sourceSha)
    {
        Wire.ProcessInput.Reader root = Wire.ProcessInput.ReadRoot(FrameCodec.Read(frame, Limits));
        if (root.Version != 1 || root.Nodes.Count is < 1 or > 128 ||
            !string.Equals(root.DecodeSourceSha256(), sourceSha, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Native process input does not match its admission.");
        }

        List<ProcessWorkflowNode> nodes = [];
        foreach (Wire.ProcessInputNode.Reader node in root.Nodes)
        {
            nodes.Add(ReadNode(node));
        }

        ProcessWorkflowManifest manifest = new(1, "process", nodes);
        return frame.AsSpan().SequenceEqual(Encode(manifest, sourceSha))
            ? manifest
            : throw new InvalidDataException("Noncanonical native process input.");
    }

    private static ProcessWorkflowNode ReadNode(Wire.ProcessInputNode.Reader node)
    {
        List<string>? arguments = node.HasArguments ? [] : null;
        for (int i = 0; i < node.Arguments.Count; i++)
        {
            arguments!.Add(RequireText(node.Arguments.Decode(i)));
        }

        List<string>? dependencies = node.HasDependencies ? [] : null;
        for (int i = 0; i < node.Dependencies.Count; i++)
        {
            dependencies!.Add(RequireText(node.Dependencies.Decode(i)));
        }

        List<string>? resources = node.HasResources ? [] : null;
        for (int i = 0; i < node.Resources.Count; i++)
        {
            resources!.Add(RequireText(node.Resources.Decode(i)));
        }

        Dictionary<string, string>? environment = node.HasEnvironment ? new(StringComparer.Ordinal) : null;
        foreach (Wire.EnvironmentEntry.Reader item in node.Environment)
        {
            if (!environment!.TryAdd(RequireText(item.DecodeKey()), RequireText(item.DecodeValue())))
            {
                throw new InvalidDataException("Duplicate native process environment key.");
            }
        }

        return new(RequireText(node.DecodeId()), node.DecodeExecutable(), arguments, dependencies,
            node.DecodeDirectory(), environment, resources, node.Exclusive,
            node.TimeoutSeconds == 0 ? null : checked((int)node.TimeoutSeconds),
            node.HasNode ? NativeNodeOperation.Read(node.Node) : null,
            node.HasDotNet ? NativeDotNetOperation.Read(node.DotNet) : null,
            node.HasDockerSpec ? JsonSerializer.Deserialize(node.DockerSpecUtf8,
                DockerWorkflowJson.Default.DockerExecutionSpec) ?? throw new InvalidDataException() : null,
            node.DecodeCmakeBuildDirectory());
    }

    private static string RequireText(string? value) =>
        value ?? throw new InvalidDataException("Missing native process input field.");
}