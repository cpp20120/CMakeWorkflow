namespace CMakeWorkflow.Host.Execution;

internal sealed record ProcessArtifactEvidence(string Name, string Leaf, string Sha256, long Length);
