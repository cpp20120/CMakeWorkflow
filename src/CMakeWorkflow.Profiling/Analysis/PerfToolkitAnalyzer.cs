using System.Text.Json.Nodes;
using CMakeWorkflow.Core;
using CMakeWorkflow.Profiling.Capture;

namespace CMakeWorkflow.Profiling.Analysis;

internal sealed class PerfToolkitAnalyzer(IProfileProcess process, string reader)
{
    internal static string InstalledReader => Path.Combine(AppContext.BaseDirectory, "perf-toolkit-reader",
        "CMakeWorkflow.PerfToolkitReader");

    internal Task<JsonObject?> TryAnalyzeAsync(string trace, string directory, string digest, CancellationToken ct)
        => TryAnalyzeAsync(trace, directory, digest, captureId: null, ct);

    internal async Task<JsonObject?> TryAnalyzeAsync(string trace, string directory, string digest, string? captureId,
        CancellationToken ct)
    {
        if (!File.Exists(reader))
        {
            return null;
        }

        if (captureId is not null && (string.IsNullOrWhiteSpace(captureId) || Path.GetFileName(captureId) != captureId))
        {
            throw new InvalidDataException("Invalid Perf Toolkit capture ID.");
        }

        if (await ProfileArtifactHash.Sha256Async(trace, ct) != digest)
        {
            throw new InvalidDataException("Perf Toolkit input SHA-256 does not match the saved capture.");
        }

        string workerDirectory = Path.GetDirectoryName(reader)!;
        bool supportsAnalysis = await DiscoverCapabilityAsync(workerDirectory, ct);
        DirectoryInfo staging = Directory.CreateTempSubdirectory("cmw-perf-toolkit-");
        try
        {
            string response = Path.Combine(staging.FullName, "response.bin");
            CommandResult result = await process.RunAsync(reader,
                [
                    supportsAnalysis ? PerfToolkitProtocol.AnalysisCommand : PerfToolkitProtocol.Command,
                    Path.GetFullPath(trace), response
                ], workerDirectory,
                TimeSpan.FromMinutes(15), null, ct);
            if (result.TimedOut)
            {
                throw new InvalidOperationException("Perf Toolkit worker timed out processing perf.data.");
            }

            ProfileEnvironment.RequireSuccess(result, "Perf Toolkit perf.data processing");
            if (await ProfileArtifactHash.Sha256Async(trace, ct) != digest)
            {
                throw new InvalidDataException("perf.data changed while the worker was processing it.");
            }

            using BinaryReader binary = new(File.OpenRead(response));
            PerfToolkitProtocol.Analysis? analytical =
                supportsAnalysis ? PerfToolkitProtocol.ReadAnalysis(binary, ct) : null;
            PerfToolkitProtocol.Result data = analytical?.Generic ?? PerfToolkitProtocol.Read(binary);
            JsonObject summary = new()
            {
                ["rawTrace"] = Path.GetRelativePath(directory, trace),
                ["rawTraceSha256"] = digest,
                ["source"] = "Microsoft Performance Toolkit",
                ["engineVersion"] = PerfToolkitProtocol.EngineVersion,
                ["plugin"] = PerfToolkitProtocol.Plugin,
                ["pluginVersion"] = PerfToolkitProtocol.PluginVersion,
                ["workerCapability"] = supportsAnalysis
                    ? PerfToolkitProtocol.AnalysisCapability
                    : PerfToolkitProtocol.Capability,
                ["analysisStatus"] = "decoded",
                ["genericEventRows"] = data.GenericEventRows,
                ["unit"] = "rows",
                ["semantics"] = "Rows emitted by the upstream Generic Events table across the trace.",
                ["processingMilliseconds"] = data.ProcessingMilliseconds,
                ["workerPeakRssBytes"] = data.PeakRssBytes,
                ["attribution"] = "entire trace",
                ["eventLoss"] = null,
                ["symbolResolution"] = "disabled",
                ["unsupportedCapabilities"] = new JsonArray("target CPU samples", "stacks", "scheduling", "PMC")
            };
            if (analytical is not null)
            {
                await PerfToolkitEvidence.AddAsync(summary, analytical, directory, captureId, ct);
            }

            return summary;
        }
        finally
        {
            staging.Delete(recursive: true);
        }
    }

    private async Task<bool> DiscoverCapabilityAsync(string directory, CancellationToken ct)
    {
        CommandResult modern = await process.RunAsync(reader,
            ["--capabilities", PerfToolkitProtocol.AnalysisCapability],
            directory, TimeSpan.FromSeconds(15), null, ct);
        if (!modern.TimedOut && modern.ExitCode == 0
                             && (modern.Stdout ?? modern.Output).Trim() == PerfToolkitProtocol.AnalysisCapability)
        {
            return true;
        }

        CommandResult legacy = await process.RunAsync(reader, ["--capabilities"], directory,
            TimeSpan.FromSeconds(15), null, ct);
        ProfileEnvironment.RequireSuccess(legacy, "Perf Toolkit capability discovery");
        return (legacy.Stdout ?? legacy.Output).Trim() == PerfToolkitProtocol.Capability
            ? false
            : throw new InvalidDataException("Perf Toolkit worker does not advertise a supported capability.");
    }
}