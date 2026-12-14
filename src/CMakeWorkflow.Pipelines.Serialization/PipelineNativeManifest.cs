using System.Collections.ObjectModel;
using Capnp.Managed;
using CMakeWorkflow.Binary.Capnp;
using Wire = Capnp.Generated.PipelineEvidence;

namespace CMakeWorkflow.Pipelines;

/// <summary>Versioned, canonical detached representation of an admitted pipeline manifest.</summary>
public static class PipelineNativeManifest
{
    private static readonly MessageLimits
        Limits = MessageLimits.Default with { MaxSegments = 1, MaxTextBytes = 65_536 };

    public static byte[] Encode(PipelineDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        _ = PipelinePlanner.Plan(document);
        MessageBuilder message = new(Limits);
        Wire.Manifest.Builder root = Wire.Manifest.InitRoot(message);
        root.SetFormatVersion(1);
        root.SetPublicSchemaVersion((ushort)document.SchemaVersion);
        root.SetName(document.Name);
        Wire.Manifest.StagesListBuilder stages = root.InitStages(document.Stages.Count);
        for (int i = 0; i < stages.Count; i++)
        {
            PipelineStage stage = document.Stages[i];
            Wire.Stage.Builder entry = stages[i];
            entry.SetId(stage.Id);
            Wire.Stage.DependsOnListBuilder dependencies = entry.InitDependsOn(stage.DependsOn.Count);
            for (int j = 0; j < stage.DependsOn.Count; j++)
            {
                dependencies.Set(j, stage.DependsOn[j]);
            }

            if (stage.Workflow is { } workflow)
            {
                entry.SetWorkflowManifest(workflow.Manifest);
            }
            else
            {
                WriteGitHub(entry.InitGithub(), stage.GitHubActions!);
            }
        }

        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    private static void WriteGitHub(Wire.GitHub.Builder wire, PipelineGitHubActionsStage source)
    {
        wire.SetRepository(source.Repository);
        wire.SetWorkflow(source.Workflow);
        wire.SetExpectedHeadSha(source.ExpectedHeadSha);
        if (source.Mode == "attach")
        {
            Wire.Attach.Builder attach = wire.InitAttach();
            attach.SetRunId(source.RunId);
            attach.SetRunAttempt(source.RunAttempt);
        }
        else
        {
            Wire.Dispatch.Builder dispatch = wire.InitDispatch();
            dispatch.SetRef(source.Ref);
            if (source.Inputs is { } inputs)
            {
                Wire.Dispatch.InputsListBuilder entries = dispatch.InitInputs(inputs.Count);
                int i = 0;
                // Preserve admission order for the public JSON projection and its historical exact digest.
                foreach ((string key, string value) in inputs)
                {
                    entries[i].SetKey(key);
                    entries[i++].SetValue(value);
                }
            }
        }
    }

    public static PipelineDocument Decode(ReadOnlySpan<byte> frame)
    {
        Wire.Manifest.Reader root = Wire.Manifest.ReadRoot(FrameCodec.Read(frame, Limits));
        if (root.FormatVersion != 1 || root.PublicSchemaVersion != 1 || root.Stages.Count is < 1 or > 256)
        {
            throw new InvalidDataException("Unsupported native pipeline manifest or stage count.");
        }

        List<PipelineStage> stages = new(root.Stages.Count);
        foreach (Wire.Stage.Reader wire in root.Stages)
        {
            if (wire.DependsOn.Count > 256)
            {
                throw new InvalidDataException("Invalid pipeline prerequisite count.");
            }

            string[] dependencies = new string[wire.DependsOn.Count];
            for (int i = 0; i < dependencies.Length; i++)
            {
                dependencies[i] = Required(wire.DependsOn.Decode(i));
            }

            string id = Required(wire.DecodeId());
            stages.Add(wire.Which switch
            {
                Wire.Stage.Variant.WorkflowManifest => new()
                {
                    Id = id,
                    Kind = "workflow",
                    DependsOn = Array.AsReadOnly(dependencies),
                    Workflow = new() { Manifest = Required(wire.DecodeWorkflowManifest()) }
                },
                Wire.Stage.Variant.Github => new()
                {
                    Id = id,
                    Kind = "github.actions",
                    DependsOn = Array.AsReadOnly(dependencies),
                    GitHubActions = ReadGitHub(wire.Github)
                },
                _ => throw new InvalidDataException("Unknown native pipeline stage kind.")
            });
        }

        PipelineDocument document = new()
        {
            Name = Required(root.DecodeName()),
            SchemaVersion = root.PublicSchemaVersion,
            Stages = stages.AsReadOnly()
        };
        try
        {
            if (!frame.SequenceEqual(Encode(document)))
            {
                throw new InvalidDataException("Noncanonical pipeline manifest.");
            }
        }
        catch (ArgumentException error)
        {
            throw new InvalidDataException("Invalid native pipeline graph.", error);
        }

        return document;
    }

    private static PipelineGitHubActionsStage ReadGitHub(Wire.GitHub.Reader wire)
    {
        bool attach = wire.Which switch
        {
            Wire.GitHub.Variant.Attach => true,
            Wire.GitHub.Variant.Dispatch => false,
            _ => throw new InvalidDataException("Unknown native GitHub pipeline binding.")
        };
        IReadOnlyDictionary<string, string>? inputs = null;
        if (!attach && wire.Dispatch.HasInputs)
        {
            if (wire.Dispatch.Inputs.Count > 24)
            {
                throw new InvalidDataException("Too many native GitHub inputs.");
            }

            Dictionary<string, string> entries = new(StringComparer.Ordinal);
            foreach (Wire.Input.Reader entry in wire.Dispatch.Inputs)
            {
                if (!entries.TryAdd(Required(entry.DecodeKey()), Required(entry.DecodeValue())))
                {
                    throw new InvalidDataException("Duplicate native GitHub input.");
                }
            }

            inputs = new ReadOnlyDictionary<string, string>(entries);
        }

        return new()
        {
            Mode = attach ? "attach" : "dispatch",
            Repository = Required(wire.DecodeRepository()),
            Workflow = Required(wire.DecodeWorkflow()),
            ExpectedHeadSha = Required(wire.DecodeExpectedHeadSha()),
            RunId = attach ? wire.Attach.RunId : 0,
            RunAttempt = attach ? wire.Attach.RunAttempt : 0,
            Ref = attach ? null : Required(wire.Dispatch.DecodeRef()),
            Inputs = inputs
        };
    }

    private static string Required(string? value) =>
        value ?? throw new InvalidDataException("Missing native pipeline text.");
}