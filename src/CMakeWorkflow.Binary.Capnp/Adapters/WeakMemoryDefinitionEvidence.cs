using Capnp.Managed;
using Wire = Capnp.Generated.WeakMemoryEvidence;

namespace CMakeWorkflow.Binary.Capnp;

public sealed record WeakMemoryPlannedCheck(string Key, IReadOnlyList<string> Expected);

/// <summary>Admitted weak-memory options. The checker policy is per-check, depth limit 200 in version one.</summary>
public sealed record WeakMemoryDefinitionEvidence(
    string SourceDirectory,
    string Protocol,
    string RelacyDirectory,
    string Compiler,
    int TimeoutSeconds,
    string? Mutant,
    IReadOnlyList<WeakMemoryPlannedCheck> Plan)
{
    public byte[] Encode()
    {
        if (string.IsNullOrWhiteSpace(SourceDirectory) || string.IsNullOrWhiteSpace(Protocol) ||
            string.IsNullOrWhiteSpace(RelacyDirectory) || string.IsNullOrWhiteSpace(Compiler) ||
            TimeoutSeconds is < 1 or > 86400 || Mutant is { Length: 0 } || Plan.Count > CapnpWire.MaxCollection)
        {
            throw new InvalidDataException("Invalid weak-memory definition.");
        }

        HashSet<string> keys = new(StringComparer.Ordinal);
        foreach (WeakMemoryPlannedCheck check in Plan)
        {
            if (string.IsNullOrWhiteSpace(check.Key) || !keys.Add(check.Key) || check.Expected.Count is < 1 or > 16 ||
                check.Expected.Any(string.IsNullOrWhiteSpace))
            {
                throw new InvalidDataException("Invalid planned weak-memory check.");
            }
        }

        MessageBuilder message = new(CapnpWire.Limits);
        Wire.Definition.Builder root = Wire.Definition.InitRoot(message);
        root.SetVersion(1);
        root.SetTimeoutSeconds(TimeoutSeconds);
        root.SetSourceDirectory(SourceDirectory);
        root.SetProtocol(Protocol);
        root.SetRelacyDirectory(RelacyDirectory);
        root.SetCompiler(Compiler);
        root.SetMutant(Mutant);
        Wire.Definition.PlanListBuilder plan = root.InitPlan(Plan.Count);
        for (int i = 0; i < Plan.Count; i++)
        {
            plan[i].SetKey(Plan[i].Key);
            Wire.PlannedCheck.ExpectedListBuilder expected = plan[i].InitExpected(Plan[i].Expected.Count);
            for (int j = 0; j < Plan[i].Expected.Count; j++)
            {
                expected[j].SetValue(Plan[i].Expected[j]);
            }
        }

        return CapnpWire.Frame(CapnpWire.Canonicalize(message.CopySegment()));
    }

    public static WeakMemoryDefinitionEvidence Decode(ReadOnlySpan<byte> frame)
    {
        Wire.Definition.Reader root = Wire.Definition.ReadRoot(FrameCodec.Read(frame, CapnpWire.Limits));
        if (root.Plan.Count > CapnpWire.MaxCollection)
        {
            throw new InvalidDataException("Too many planned weak-memory checks.");
        }

        List<WeakMemoryPlannedCheck> plan = new(root.Plan.Count);
        foreach (Wire.PlannedCheck.Reader row in root.Plan)
        {
            if (row.Expected.Count is < 1 or > 16)
            {
                throw new InvalidDataException("Invalid planned expectation count.");
            }

            List<string> expected = new(row.Expected.Count);
            foreach (Wire.Expected.Reader item in row.Expected)
            {
                expected.Add(item.DecodeValue() ?? throw new InvalidDataException("Missing planned expectation."));
            }

            plan.Add(new(row.DecodeKey() ?? "", expected));
        }

        WeakMemoryDefinitionEvidence value = new(root.DecodeSourceDirectory() ?? "", root.DecodeProtocol() ?? "",
            root.DecodeRelacyDirectory() ?? "", root.DecodeCompiler() ?? "", root.TimeoutSeconds, root.DecodeMutant(),
            plan);
        return root.Version == 1 && frame.SequenceEqual(value.Encode())
            ? value
            : throw new InvalidDataException("Noncanonical weak-memory definition.");
    }
}