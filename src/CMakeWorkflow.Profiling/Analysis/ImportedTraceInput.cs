using System.Text.Json.Nodes;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Profiling.Analysis;

internal static class ImportedTraceInput
{
    internal static bool Supports(string format) => format is "lttng" or "perfetto";

    internal static async Task<int> ImportAsync(string format, string source, string destination, int? targetPid,
        CancellationToken ct)
    {
        if (!Supports(format))
        {
            throw new ArgumentException("Expected lttng or perfetto.", nameof(format));
        }

        string from = Path.GetFullPath(source);
        string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        string parent = Path.GetDirectoryName(directory) ??
                        throw new ArgumentException("Expected a run directory.", nameof(destination));
        if (Directory.Exists(directory) || File.Exists(directory) || IsWithin(from, directory))
        {
            throw new IOException("The imported trace requires a new run directory outside the source trace.");
        }

        string digest = await HashAsync(format, from, ct);
        _ = Directory.CreateDirectory(parent);
        string staging = Path.Combine(parent, ".cmw-trace-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(staging);
        try
        {
            string name = format == "perfetto" ? "trace.pftrace" : Directory.Exists(from) ? "ctf" : "trace.ctf";
            string relative = Path.Combine("traces", "raw", name);
            await CopyAsync(from, Path.Combine(staging, relative), ct);
            if (await HashAsync(format, Path.Combine(staging, relative), ct) != digest)
            {
                throw new InvalidDataException("The trace changed during import.");
            }

            string now = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            JsonObject record = new()
            {
                ["schemaVersion"] = 1,
                ["captureId"] = "imported",
                ["backend"] = format,
                ["mode"] = "trace",
                ["status"] = "complete",
                ["startedAt"] = now,
                ["finishedAt"] = now,
                ["eventSource"] = "imported saved trace",
                ["targetProcessId"] = targetPid,
                ["rawTrace"] = relative,
                ["rawTraceSha256"] = digest
            };
            await File.WriteAllTextAsync(Path.Combine(staging, "imported.results.json"), record.ToJsonString() + "\n",
                ct);
            ct.ThrowIfCancellationRequested();
            Directory.Move(staging, directory);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }
        }

        return await ProfileAnalyzer.AnalyzeAsync(directory, ct);
    }

    internal static async Task<string> HashAsync(string format, string path, CancellationToken ct)
    {
        bool folder = TraceInputFiles.IsDirectory(path);
        if (folder && format != "lttng")
        {
            throw new InvalidDataException("Perfetto input must be a binary trace file.");
        }

        if (folder)
        {
            bool metadata = false;
            foreach (string file in TraceInputFiles.Enumerate(path, guard: null, ct))
            {
                metadata |= Path.GetFileName(file) == "metadata";
            }

            if (!metadata)
            {
                throw new InvalidDataException("A CTF directory must contain a metadata stream.");
            }
        }
        else if (new FileInfo(path).Length == 0)
        {
            throw new InvalidDataException("The imported trace file is empty.");
        }

        return await TraceInputFiles.HashAsync(path, guard: null, ct);
    }

    private static async Task CopyAsync(string source, string destination, CancellationToken ct)
    {
        if (TraceInputFiles.IsDirectory(source))
        {
            foreach (string file in TraceInputFiles.Enumerate(source, guard: null, ct))
            {
                await CopyFileAsync(file, Path.Combine(destination, Path.GetRelativePath(source, file)), ct);
            }
        }
        else
        {
            await CopyFileAsync(source, destination, ct);
        }
    }

    private static async Task CopyFileAsync(string source, string destination, CancellationToken ct)
    {
        _ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await using FileStream input = new(source, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            useAsync: true);
        await using FileStream output = new(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536,
            useAsync: true);
        await input.CopyToAsync(output, ct);
    }

    private static bool IsWithin(string root, string path) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}