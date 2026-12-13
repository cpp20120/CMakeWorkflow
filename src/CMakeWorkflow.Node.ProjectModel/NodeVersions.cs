using Semver;

namespace CMakeWorkflow.Node.ProjectModel;

public static class NodeVersions
{
    public static NodeVersionRequirement Parse(string? expression, string source)
    {
        if (expression is null)
        {
            return new(NodeVersionKind.Unspecified, null, source);
        }

        string value = expression.Trim();
        return TryExact(value, out SemVersion? version)
            ? new(NodeVersionKind.Exact, version.ToString(), source)
            : new(
                value.Length > 0 && SemVersionRange.TryParseNpm(value, out _)
                    ? NodeVersionKind.Range
                    : NodeVersionKind.Unsupported, value, source);
    }

    public static bool Matches(NodeVersionRequirement requirement, string candidate)
    {
        ArgumentNullException.ThrowIfNull(requirement);
        return TryExact(candidate, out SemVersion? version) && requirement.Kind switch
        {
            NodeVersionKind.Unspecified => true,
            NodeVersionKind.Exact => TryExact(requirement.Expression, out SemVersion? exact) &&
                                     version.Equals(exact),
            NodeVersionKind.Range => SemVersionRange.TryParseNpm(requirement.Expression!, out SemVersionRange? range) &&
                                     range.Contains(version),
            NodeVersionKind.Unsupported => false,
            _ => false
        };
    }

    internal static bool MatchesDependency(string specification, string candidate) =>
        TryExact(candidate, out SemVersion? version) &&
        SemVersionRange.TryParseNpm(specification, out SemVersionRange? range) && range.Contains(version);

    internal static bool Conflict(IReadOnlyList<NodeVersionRequirement> requirements)
    {
        NodeVersionRequirement? exact = requirements.FirstOrDefault(item => item.Kind == NodeVersionKind.Exact);
        if (exact is not null)
        {
            return requirements.Any(item =>
                item.Kind != NodeVersionKind.Unsupported && !Matches(item, exact.Expression!));
        }

        // Intersect precedence bounds to detect definite contradictions. Actual candidate
        // membership always goes through the npm parser, including prerelease rules.
        List<VersionBounds> overlap = [new(null, false, null, false)];
        foreach (NodeVersionRequirement item in requirements.Where(item => item.Kind == NodeVersionKind.Range))
        {
            SemVersionRange range = SemVersionRange.ParseNpm(item.Expression!);
            List<VersionBounds> next = [];
            foreach (VersionBounds left in overlap)
            {
                foreach (UnbrokenSemVersionRange part in range)
                {
                    if (left.Intersect(new(part.Start, part.StartInclusive, part.End, part.EndInclusive)) is { } common)
                    {
                        next.Add(common);
                    }
                }
            }

            if (next.Count == 0)
            {
                return true;
            }

            overlap = next;
        }

        return false;
    }

    private readonly record struct VersionBounds(SemVersion? Start, bool IncludeStart, SemVersion? End, bool IncludeEnd)
    {
        internal VersionBounds? Intersect(VersionBounds other)
        {
            int startComparison = SemVersion.ComparePrecedence(Start, other.Start);
            SemVersion? start = startComparison >= 0 ? Start : other.Start;
            bool includeStart = startComparison == 0 ? IncludeStart && other.IncludeStart :
                startComparison > 0 ? IncludeStart : other.IncludeStart;

            // An unbounded upper end sorts after every concrete version.
            int endComparison = End is null ? (other.End is null ? 0 : 1) :
                other.End is null ? -1 : End.ComparePrecedenceTo(other.End);
            SemVersion? end = endComparison <= 0 ? End : other.End;
            bool includeEnd = endComparison == 0 ? IncludeEnd && other.IncludeEnd :
                endComparison < 0 ? IncludeEnd : other.IncludeEnd;
            int order = end is null ? -1 : SemVersion.ComparePrecedence(start, end);
            return order < 0 || (order == 0 && includeStart && includeEnd)
                ? new(start, includeStart, end, includeEnd)
                : null;
        }
    }

    private static bool TryExact(string? value,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SemVersion? version) =>
        SemVersion.TryParse(value, SemVersionStyles.AllowLowerV, out version);
}