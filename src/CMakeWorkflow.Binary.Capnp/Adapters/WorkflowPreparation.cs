using Capnp.Managed;
using Wire = Capnp.Generated.ProductionWorkflow;

namespace CMakeWorkflow.Binary.Capnp;

internal sealed record ReplayPreparation(
    string BaselineReport,
    string CandidateReport,
    string NodeId,
    string? CaseName,
    int HarnessIndex);

internal sealed record WorkflowPreparation(
    string WorkspaceId,
    string RequestId,
    string ResultsDirectory,
    ReplayPreparation? Replay);

public static partial class ProductionWorkflowCodec
{
    private static void WritePreparation(Wire.Preparation.Builder wire, WorkflowPreparation evidence)
    {
        wire.SetVersion(1);
        wire.SetWorkspaceId(evidence.WorkspaceId);
        wire.SetRequestId(evidence.RequestId);
        wire.SetResultsDirectory(evidence.ResultsDirectory);
        if (evidence.Replay is { } replay)
        {
            Wire.ReplaySource.Builder source = wire.InitProfileReplay();
            source.SetBaselineReport(replay.BaselineReport);
            source.SetCandidateReport(replay.CandidateReport);
            source.SetNodeId(replay.NodeId);
            source.SetCaseName(replay.CaseName);
            source.SetHarnessIndex(checked((ushort)replay.HarnessIndex));
        }
        else
        {
            wire.SelectTarget();
        }
    }

    internal static WorkflowPreparation? ReadPreparation(MessageReader message)
    {
        Wire.Manifest.Reader root = Wire.Manifest.ReadRoot(message);
        if (!root.HasPreparation)
        {
            return null;
        }

        Wire.Preparation.Reader binding = root.Preparation;
        if (binding.Version != 1)
        {
            throw new InvalidDataException("Unsupported native preparation version.");
        }

        ReplayPreparation? replay = binding.Which switch
        {
            Wire.Preparation.Variant.Target => null,
            Wire.Preparation.Variant.ProfileReplay when binding.HasProfileReplay => ReadReplay(binding.ProfileReplay),
            _ => throw new InvalidDataException("Invalid native preparation kind.")
        };

        string request = Required(binding.DecodeRequestId());
        return request.Length == 32 && request.All(char.IsAsciiHexDigitLower)
            ? new(Required(binding.DecodeWorkspaceId()), request, Required(binding.DecodeResultsDirectory()), replay)
            : throw new InvalidDataException("Invalid native preparation request identity.");
    }

    private static ReplayPreparation ReadReplay(Wire.ReplaySource.Reader source)
    {
        string baseline = Required(source.DecodeBaselineReport());
        string candidate = Required(source.DecodeCandidateReport());
        string? caseName = source.DecodeCaseName();
        return baseline.Length == 64 && baseline.All(char.IsAsciiHexDigitLower) &&
               candidate.Length == 64 && candidate.All(char.IsAsciiHexDigitLower) &&
               source.HarnessIndex <= 1000 && (caseName is not null || source.HarnessIndex == 0)
            ? new(baseline, candidate, Required(source.DecodeNodeId()), caseName, source.HarnessIndex)
            : throw new InvalidDataException("Invalid native replay source identity.");
    }
}