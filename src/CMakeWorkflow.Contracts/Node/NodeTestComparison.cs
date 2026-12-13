using System.Collections.Immutable;

namespace CMakeWorkflow.Contracts.Node;

/// <summary>Compares final recorded attempts and selects cases that a runner can execute again.</summary>
public static class NodeTestComparison
{
    public static ImmutableArray<NodeTestChange> Compare(NodeTestEvidence before, NodeTestEvidence after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        Dictionary<string, NodeTestCase> baseline = FinalAttempts(before);
        Dictionary<string, NodeTestCase> latest = FinalAttempts(after);
        return
        [
            .. baseline.Keys.Union(latest.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal)
                .Select(id => new NodeTestChange(id, baseline.GetValueOrDefault(id)?.Outcome,
                    latest.GetValueOrDefault(id)?.Outcome))
                .Where(change => change.Before != change.After)
        ];
    }

    public static ImmutableArray<string> FailedCases(NodeTestEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        return
        [
            .. FinalAttempts(evidence).Values.Where(test => test.Outcome == NodeTestOutcome.Failed)
                .Select(test => test.Id).Order(StringComparer.Ordinal)
        ];
    }

    private static Dictionary<string, NodeTestCase> FinalAttempts(NodeTestEvidence evidence) =>
        evidence.Cases.GroupBy(test => test.Id, StringComparer.Ordinal)
            .ToDictionary(attempts => attempts.Key, attempts => attempts.MaxBy(test => test.Attempt)!,
                StringComparer.Ordinal);
}