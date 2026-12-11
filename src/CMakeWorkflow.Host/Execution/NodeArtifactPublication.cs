using System.Collections.Immutable;

namespace CMakeWorkflow.Host.Execution;

internal sealed record NodeArtifactPublication(ImmutableArray<ProcessArtifactEvidence> Evidence, string? Error);
