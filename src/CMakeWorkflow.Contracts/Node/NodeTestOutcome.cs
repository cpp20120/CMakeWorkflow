namespace CMakeWorkflow.Contracts.Node;

public enum NodeTestOutcome
{
    Passed,
    Failed,
    Skipped,
    Disabled,
    TimedOut,
    Canceled,
    Crashed,
    InfrastructureFailure
}