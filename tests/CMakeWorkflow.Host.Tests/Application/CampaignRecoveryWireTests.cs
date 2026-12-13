using System.Diagnostics;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Client.Campaigns;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Host.Tests.Transport;
using CMakeWorkflowClient = CMakeWorkflow.Client.CMakeWorkflowClient;

namespace CMakeWorkflow.Host.Tests.Application;

internal static class CampaignRecoveryWireTests
{
    internal static async Task RunAsync()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(60));
        CancellationToken ct = deadline.Token;
        await using TransportTestHost host = new();
        await host.ReadyAsync(ct);
        string source = Path.Combine(host.Root, "source");
        string header = Path.Combine(source, "include", "dagflow", "detail", "ring_mpmc.hpp");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(header)!);
        await File.WriteAllTextAsync(header, "// Compiler-failure fixture.", ct);
        string run = Path.Combine(host.Root, "campaign");
        string report = Path.Combine(run, "report.json");
        await using (CMakeWorkflowClient first =
                     await CMakeWorkflowClient.ConnectAsync(new(host.Endpoint, host.Root), ct))
        {
            CampaignResult failure = await first.Campaigns.MutationAsync(
                new(source, ReportPath: report, Suite: "queue", Compiler: "cmake", Seed: "123", Cases: 8, Steps: 8,
                    TimeoutSeconds: 10), ct);
            Check(failure.ExitCode == 2, "Expected observed compile failure.");
        }

        string root = Path.Combine(run, CampaignTerminalEvidence.DirectoryName);
        string trial = await File.ReadAllTextAsync(Path.Combine(root, "active-trial"), ct);
        string authority = Path.Combine(root, CampaignTerminalEvidence.FileName);
        byte[] before = await File.ReadAllBytesAsync(authority, ct);
        File.Delete(report);
        await using CMakeWorkflowClient second =
            await CMakeWorkflowClient.ConnectAsync(new(host.Endpoint, host.Root), ct);
        CampaignRecoveryRequest request = new(run, trial);
        CampaignRecoveryStatus inspected = await second.Campaigns.InspectAsync(request, ct);
        Check(inspected.State == CampaignRecoveryState.Terminal && inspected.TerminalStatus == "failed" &&
              inspected.TrialId == trial && !File.Exists(report),
            "Inspect changed the failed trial or wrote its projection.");
        CampaignRecoveryStatus restored = await second.Campaigns.ResumeAsync(request, ct);
        byte[] current = await File.ReadAllBytesAsync(authority, ct);
        Check(restored.State == CampaignRecoveryState.Terminal && restored.TerminalStatus == "failed" &&
              File.Exists(report) && before.SequenceEqual(current), "Resume changed terminal evidence.");
        string absent = Path.Combine(host.Root, "missing");
        CampaignRecoveryStatus refused = await second.Campaigns.ResumeAsync(new(absent, trial), ct);
        Check(refused.State == CampaignRecoveryState.InvalidEvidence && !Directory.Exists(absent),
            "Resume created a fresh trial.");
        Console.WriteLine("Campaign recovery SDK and Host wire checks passed.");
    }

    private static void Check(bool success, string reason)
    {
        if (!success)
        {
            throw new UnreachableException(reason);
        }
    }
}