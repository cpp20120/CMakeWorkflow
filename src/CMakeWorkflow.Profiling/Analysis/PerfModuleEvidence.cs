using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CMakeWorkflow.Profiling.Capture;

namespace CMakeWorkflow.Profiling.Analysis;

internal sealed partial class PerfModuleEvidence
{
    internal const string Suffix = ".perf-modules.json";
    private const int ProjectionLimit = 10_000;
    private readonly List<Mapping> mappings = [];
    private long observed, rejected;

    [GeneratedRegex(
        @"(?<time>\d+\.\d{9}):\s+PERF_RECORD_(?<type>MMAP2?)\s+(?<pid>\d+)/(?<tid>\d+):\s+\[0x(?<start>[0-9a-fA-F]+)\((?:0x)?(?<length>[0-9a-fA-F]+)\)\s+@\s+(?:0x)?(?<offset>[0-9a-fA-F]+)(?<metadata>[^\]]*)\]:\s+(?:[rwxps-]{4}\s+)?(?<path>.+)$")]
    private static partial Regex Fields();

    [GeneratedRegex(@"<([0-9a-fA-F]{8,128})>")]
    private static partial Regex InlineBuildId();

    [GeneratedRegex(@"^([0-9a-fA-F]{8,128})[ \t]+(.+)$")]
    private static partial Regex BuildIdRecord();

    internal bool Observe(string line)
    {
        if (!line.Contains(": PERF_RECORD_MMAP", StringComparison.Ordinal))
        {
            return false;
        }

        observed++;
        Match match = Fields().Match(line);
        if (!match.Success || !PerfSchedulerReplay.TryNanoseconds(match.Groups["time"].ValueSpan, out long time)
                           || !ParseIdentity(match, "pid", out uint pid) || !ParseIdentity(match, "tid", out uint tid)
                           || !ParseAddress(match, "start", out ulong start) ||
                           !ParseAddress(match, "length", out ulong length)
                           || !ParseAddress(match, "offset", out ulong offset) || length == 0 ||
                           start > ulong.MaxValue - length)
        {
            rejected++;
            return true;
        }

        if (mappings.Count < ProjectionLimit)
        {
            Match buildId = InlineBuildId().Match(match.Groups["metadata"].Value);
            mappings.Add(new(match.Groups["type"].Value, time, pid, tid, start, length, offset,
                match.Groups["path"].Value, buildId.Success ? buildId.Groups[1].Value : null));
        }

        return true;
    }

    internal async Task<string> PublishAsync(string trace, string directory, string captureId, string digest,
        PerfOfflineSymbols? symbols, CancellationToken ct)
    {
        Dictionary<string, string?>? buildIds = await ReadBuildIdsAsync(trace, directory, ct);
        if (await ProfileArtifactHash.Sha256Async(trace, ct) != digest)
        {
            throw new InvalidDataException("perf.data changed during module analysis.");
        }

        JsonArray rows = [];
        foreach (Mapping map in mappings)
        {
            ct.ThrowIfCancellationRequested();
            string? id = map.BuildId ?? buildIds?.GetValueOrDefault(map.Path);
            rows.Add((JsonNode)new JsonObject
            {
                ["record"] = map.Type,
                ["perfNanoseconds"] = map.Time,
                ["processId"] = map.Pid,
                ["threadId"] = map.Tid,
                ["startAddress"] = Hex(map.Start),
                ["lengthBytes"] = map.Length,
                ["fileOffsetBytes"] = map.Offset,
                ["recordedPath"] = map.Path,
                ["buildId"] = id,
                ["buildIdSource"] = id is null ? null : map.BuildId is null ? "perf build ID table" : "MMAP2"
            });
        }

        string path = Path.Combine(directory, "traces", "normalized", captureId + Suffix);
        JsonObject artifact = new()
        {
            ["schemaVersion"] = 1,
            ["captureId"] = captureId,
            ["backend"] = "perf",
            ["rawTrace"] = Path.GetRelativePath(directory, trace),
            ["rawTraceSha256"] = digest,
            ["mappingStatus"] = observed == 0 ? "unavailable" : rejected > 0 ? "partial" : "recorded",
            ["buildIdTableStatus"] = buildIds is null ? "unavailable" : "read",
            ["observedRecords"] = observed,
            ["rejectedRecords"] = rejected,
            ["omittedRecords"] = observed - rejected - mappings.Count,
            ["symbolSource"] = symbols is null ? "perf default" : "offline symbol root",
            ["unwinder"] = "perf native replay",
            ["mappings"] = rows
        };
        await ProfileArtifactWriter.WriteTextAsync(path, artifact.ToJsonString() + "\n", ct);
        return path;
    }

    private static async Task<Dictionary<string, string?>?> ReadBuildIdsAsync(string trace, string directory,
        CancellationToken ct)
    {
        ProcessStartInfo start = new("perf")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = directory,
            ArgumentList = { "buildid-list", "-i", trace }
        };
        start.Environment["LC_ALL"] = "C";
        start.Environment["DEBUGINFOD_URLS"] = "";
        try
        {
            return await PerfScript.RunAsync(start, async (reader, token) =>
            {
                Dictionary<string, string?> ids = new(StringComparer.Ordinal);
                while (await reader.ReadLineAsync(token) is { } line)
                {
                    Match match = BuildIdRecord().Match(line);
                    if (match.Success)
                    {
                        string name = match.Groups[2].Value;
                        string id = match.Groups[1].Value;
                        if (ids.TryGetValue(name, out string? previous)
                            && !string.Equals(previous, id, StringComparison.OrdinalIgnoreCase))
                        {
                            ids[name] = null;
                        }
                        else if (ids.Count < ProjectionLimit)
                        {
                            ids[name] = id;
                        }
                    }
                }

                return ids;
            }, ct);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static bool ParseIdentity(Match match, string field, out uint value) =>
        uint.TryParse(match.Groups[field].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    private static bool ParseAddress(Match match, string field, out ulong value) =>
        ulong.TryParse(match.Groups[field].ValueSpan, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture,
            out value);

    private static string Hex(ulong value) => FormattableString.Invariant($"0x{value:x}");

    private readonly record struct Mapping(
        string Type,
        long Time,
        uint Pid,
        uint Tid,
        ulong Start,
        ulong Length,
        ulong Offset,
        string Path,
        string? BuildId);
}