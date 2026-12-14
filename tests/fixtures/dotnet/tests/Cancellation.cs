namespace CMakeWorkflow.Fixture.Tests;

public sealed class Cancellation
{
    [Xunit.Fact]
    public async System.Threading.Tasks.Task StartsBeforeCancellation()
    {
        if (System.Environment.GetEnvironmentVariable("CMWF_INPUT_FAULT_MARKER") is { } marker)
        {
            System.IO.File.WriteAllText(marker, "started");
            await System.Threading.Tasks.Task.Delay(System.TimeSpan.FromMinutes(5));
        }
    }
}
