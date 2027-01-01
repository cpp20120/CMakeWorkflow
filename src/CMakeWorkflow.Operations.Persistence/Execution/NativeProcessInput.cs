using CMakeWorkflow.Contracts.Docker;
using System.Text.Json;
using Capnp.Managed;
using CMakeWorkflow.Binary.Capnp;
using Wire = Capnp.Generated.ProcessEvidence;

namespace CMakeWorkflow.Host.Execution;

internal static class NativeProcessInput
{
    private static readonly MessageLimits Limits = CapnpWire.Limits with { MaxTextBytes = 2 * 1024 * 1024 };

    internal static byte[] Encode(ProcessWorkflowManifest manifest, string sourceSha) =>
        EncodeCore(manifest, sourceSha, false);

    // A staged source cannot contain its own hash. Admission binds the source SHA into a new frame.
    internal static byte[] EncodeDockerSubmission(ProcessWorkflowManifest manifest) =>
        manifest.Nodes.Any(node => node.Docker is not null)
            ? Encode(manifest, string.Empty)
            : throw new InvalidDataException("Expected a Docker process manifest.");

    internal static ProcessWorkflowManifest DecodeDockerSubmission(byte[] frame)
    {
        ProcessWorkflowManifest manifest = Decode(frame, string.Empty);
        return manifest.Nodes.Any(node => node.Docker is not null) &&
               frame.AsSpan().SequenceEqual(EncodeDockerSubmission(manifest))
            ? manifest
            : throw new InvalidDataException("Expected a typed Docker submission frame.");
    }

    private static byte[] EncodeCore(ProcessWorkflowManifest manifest, string sourceSha, bool legacyDocker)
    {
        MessageBuilder message = new(Limits);
        Wire.ProcessInput.Builder root = Wire.ProcessInput.InitRoot(message);
        root.SetVersion(!legacyDocker && manifest.Nodes.Any(node => node.Docker is not null) ? (ushort)2 : (ushort)1);
        root.SetSourceSha256(sourceSha);
        Wire.ProcessInput.NodesListBuilder nodes = root.InitNodes(manifest.Nodes.Count);
        for (int i = 0; i < nodes.Count; i++)
        {
            WriteNode(nodes[i], manifest.Nodes[i], legacyDocker);
        }

        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    private static void WriteNode(Wire.ProcessInputNode.Builder wire, ProcessWorkflowNode node, bool legacyDocker)
    {
        wire.SetId(node.Id);
        wire.SetCmakeBuildDirectory(node.CMakeBuildDirectory);
        if (node.Docker is { } docker)
        {
            if (legacyDocker)
            {
                // Re-encode a historical draft v1 frame only to verify its exact canonical bytes.
                wire.SetDockerSpec(JsonSerializer.Serialize(docker, DockerWorkflowJson.Default.DockerExecutionSpec));
            }
            else
            {
                NativeDockerOperation.Write(wire.InitDocker(), docker);
            }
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
        if (root.Version is not (1 or 2) || root.Nodes.Count is < 1 or > 128 ||
            !string.Equals(root.DecodeSourceSha256(), sourceSha, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Native process input does not match its admission.");
        }

        List<ProcessWorkflowNode> nodes = [];
        foreach (Wire.ProcessInputNode.Reader node in root.Nodes)
        {
            if ((root.Version == 1 && node.HasDocker) || (root.Version == 2 && node.HasDockerSpec))
            {
                throw new InvalidDataException("Native Docker field does not match process input version.");
            }

            nodes.Add(ReadNode(node));
        }

        ProcessWorkflowManifest manifest = new(1, "process", nodes);
        return frame.AsSpan().SequenceEqual(EncodeCore(manifest, sourceSha, root.Version == 1))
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
            node.HasDocker ? NativeDockerOperation.Read(node.Docker) : node.HasDockerSpec
                ? JsonSerializer.Deserialize(node.DockerSpecUtf8, DockerWorkflowJson.Default.DockerExecutionSpec)
                  ?? throw new InvalidDataException("Invalid historical Docker provider payload.") : null,
            node.DecodeCmakeBuildDirectory());
    }

    private static string RequireText(string? value) =>
        value ?? throw new InvalidDataException("Missing native process input field.");
}