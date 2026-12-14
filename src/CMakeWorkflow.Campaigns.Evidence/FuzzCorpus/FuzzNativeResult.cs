using Capnp.Managed;
using CMakeWorkflow.Binary.Capnp;
using Wire = Capnp.Generated.FuzzResult;

namespace CMakeWorkflow.Campaigns.FuzzCorpus;

internal static class FuzzNativeResult
{
    private static readonly MessageLimits Limits = MessageLimits.Default with
    {
        MaxSegments = 1,
        MaxListElements = 16_384
    };

    internal static byte[] Encode(FuzzRunReport report)
    {
        if (report.SchemaVersion != 1 || report.StartedAt > report.FinishedAt ||
            report.Status is not ("succeeded" or "failed" or "canceled") ||
            report.InitialInputs < 0 || report.FinalInputs < 0 || report.ReplayedInputs < 0)
        {
            throw new InvalidDataException("Invalid terminal fuzz result.");
        }

        MessageBuilder message = new(Limits);
        Wire.Result.Builder root = Wire.Result.InitRoot(message);
        root.SetVersion(1);
        root.SetLayer(report.Layer);
        root.SetBackend(report.Backend);
        root.SetBuildDirectory(report.BuildDirectory);
        root.SetTarget(report.Target);
        root.SetExecutable(report.Executable);
        root.SetExecutableSha256(report.ExecutableSha256);
        root.SetSourceCorpus(report.SourceCorpus);
        root.SetFinalCorpusSha256(report.FinalCorpusSha256);
        root.SetReplayMechanism(report.ReplayMechanism);
        root.SetCampaignTool(report.CampaignTool);
        root.SetStatus(report.Status);
        root.SetError(report.Error);
        root.SetPublicSchema(report.SchemaVersion);
        root.SetInitialInputs(report.InitialInputs);
        root.SetFinalInputs(report.FinalInputs);
        root.SetReplayedInputs(report.ReplayedInputs);
        root.SetDurationSeconds(report.DurationSeconds);
        root.SetInputTimeoutSeconds(report.InputTimeoutSeconds);
        root.SetMaxLength(report.MaxLength);
        root.SetReplayOnly(report.ReplayOnly);
        root.SetCampaignTimedOut(report.CampaignTimedOut);
        root.SetInfrastructureError(report.InfrastructureError);
        root.SetHasProjectionVersion(report.NativeEvidenceVersion.HasValue);
        root.SetProjectionVersion(report.NativeEvidenceVersion.GetValueOrDefault());
        root.SetHasCampaignExitCode(report.CampaignExitCode.HasValue);
        root.SetCampaignExitCode(report.CampaignExitCode.GetValueOrDefault());
        root.SetStartedUtcTicks(report.StartedAt.UtcTicks);
        root.SetStartedOffsetMinutes((short)report.StartedAt.Offset.TotalMinutes);
        root.SetFinishedUtcTicks(report.FinishedAt.UtcTicks);
        root.SetFinishedOffsetMinutes((short)report.FinishedAt.Offset.TotalMinutes);
        Wire.Result.FailedInputsListBuilder failedInputs = root.InitFailedInputs(report.FailedInputs.Count);
        for (int i = 0; i < report.FailedInputs.Count; i++)
        {
            failedInputs.Set(i, report.FailedInputs[i]);
        }

        Wire.Result.NewInputsListBuilder newInputs = root.InitNewInputs(report.NewInputs.Count);
        for (int i = 0; i < report.NewInputs.Count; i++)
        {
            newInputs.Set(i, report.NewInputs[i]);
        }

        Wire.Result.CrashArtifactsListBuilder crashArtifacts = root.InitCrashArtifacts(report.CrashArtifacts.Count);
        for (int i = 0; i < report.CrashArtifacts.Count; i++)
        {
            crashArtifacts.Set(i, report.CrashArtifacts[i]);
        }

        Wire.Result.BuildArgumentsListBuilder buildArguments = root.InitBuildArguments(report.BuildArguments.Count);
        for (int i = 0; i < report.BuildArguments.Count; i++)
        {
            buildArguments.Set(i, report.BuildArguments[i]);
        }

        Wire.Result.CampaignArgumentsListBuilder campaignArguments =
            root.InitCampaignArguments(report.CampaignArguments.Count);
        for (int i = 0; i < report.CampaignArguments.Count; i++)
        {
            campaignArguments.Set(i, report.CampaignArguments[i]);
        }

        Wire.Result.ArtifactSha256ListBuilder artifacts = root.InitArtifactSha256(report.ArtifactSha256.Count);
        int index = 0;
        foreach ((string path, string digest) in report.ArtifactSha256.OrderBy(entry => entry.Key,
                     StringComparer.Ordinal))
        {
            if (string.IsNullOrEmpty(path) || digest is not { Length: 64 } || !digest.All(char.IsAsciiHexDigitLower))
            {
                throw new InvalidDataException("Invalid fuzz artifact digest.");
            }

            artifacts[index].SetPath(path);
            artifacts[index++].SetSha256(digest);
        }

        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    internal static FuzzRunReport Decode(ReadOnlySpan<byte> frame)
    {
        Wire.Result.Reader root = Wire.Result.ReadRoot(FrameCodec.Read(frame, Limits));
        if (root.Version != 1 || root.PublicSchema != 1)
        {
            throw new InvalidDataException("Unknown native fuzz result.");
        }

        FuzzRunReport report = new()
        {
            Layer = root.DecodeLayer() ?? throw new InvalidDataException("Missing fuzz result text."),
            Backend = root.DecodeBackend() ?? throw new InvalidDataException("Missing fuzz result text."),
            BuildDirectory = root.DecodeBuildDirectory() ?? throw new InvalidDataException("Missing fuzz result text."),
            Target = root.DecodeTarget() ?? throw new InvalidDataException("Missing fuzz result text."),
            Executable = root.DecodeExecutable() ?? throw new InvalidDataException("Missing fuzz result text."),
            ExecutableSha256 = root.DecodeExecutableSha256() ??
                               throw new InvalidDataException("Missing fuzz result text."),
            SourceCorpus = root.DecodeSourceCorpus() ?? throw new InvalidDataException("Missing fuzz result text."),
            FinalCorpusSha256 = root.DecodeFinalCorpusSha256(),
            ReplayMechanism = root.DecodeReplayMechanism() ??
                              throw new InvalidDataException("Missing fuzz result text."),
            CampaignTool = root.DecodeCampaignTool(),
            Status = root.DecodeStatus() ?? throw new InvalidDataException("Missing fuzz result text."),
            Error = root.DecodeError(),
            SchemaVersion = root.PublicSchema,
            InitialInputs = root.InitialInputs,
            FinalInputs = root.FinalInputs,
            ReplayedInputs = root.ReplayedInputs,
            DurationSeconds = root.DurationSeconds,
            InputTimeoutSeconds = root.InputTimeoutSeconds,
            MaxLength = root.MaxLength,
            ReplayOnly = root.ReplayOnly,
            CampaignTimedOut = root.CampaignTimedOut,
            InfrastructureError = root.InfrastructureError,
            NativeEvidenceVersion = root.HasProjectionVersion ? root.ProjectionVersion : null,
            CampaignExitCode = root.HasCampaignExitCode ? root.CampaignExitCode : null,
            StartedAt = Timestamp(root.StartedUtcTicks, root.StartedOffsetMinutes),
            FinishedAt = Timestamp(root.FinishedUtcTicks, root.FinishedOffsetMinutes)
        };
        for (int i = 0; i < root.FailedInputs.Count; i++)
        {
            report.FailedInputs.Add(root.FailedInputs.Decode(i) ??
                                    throw new InvalidDataException("Missing fuzz list item."));
        }

        for (int i = 0; i < root.NewInputs.Count; i++)
        {
            report.NewInputs.Add(root.NewInputs.Decode(i) ?? throw new InvalidDataException("Missing fuzz list item."));
        }

        for (int i = 0; i < root.CrashArtifacts.Count; i++)
        {
            report.CrashArtifacts.Add(root.CrashArtifacts.Decode(i) ??
                                      throw new InvalidDataException("Missing fuzz list item."));
        }

        for (int i = 0; i < root.BuildArguments.Count; i++)
        {
            report.BuildArguments.Add(root.BuildArguments.Decode(i) ??
                                      throw new InvalidDataException("Missing fuzz list item."));
        }

        for (int i = 0; i < root.CampaignArguments.Count; i++)
        {
            report.CampaignArguments.Add(root.CampaignArguments.Decode(i) ??
                                         throw new InvalidDataException("Missing fuzz list item."));
        }

        foreach (Wire.ArtifactDigest.Reader artifact in root.ArtifactSha256)
        {
            if (!report.ArtifactSha256.TryAdd(artifact.DecodePath() ?? "", artifact.DecodeSha256() ?? ""))
            {
                throw new InvalidDataException("Duplicate fuzz artifact identity.");
            }
        }

        return frame.SequenceEqual(Encode(report))
            ? report
            : throw new InvalidDataException("Noncanonical fuzz result.");
    }

    private static DateTimeOffset Timestamp(long ticks, short offset)
    {
        return ticks < 0 || ticks > DateTimeOffset.MaxValue.Ticks || offset is < -840 or > 840
            ? throw new InvalidDataException("Invalid fuzz timestamp.")
            : new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(TimeSpan.FromMinutes(offset));
    }
}