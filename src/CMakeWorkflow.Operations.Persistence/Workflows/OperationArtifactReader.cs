using CMakeWorkflow.Execution.Persistence;
using CMakeWorkflow.Core.Authority;
using CMakeWorkflow.Core.Persistence;
using System.Security.Cryptography;
using CMakeWorkflow.CMake.Artifacts;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.Host.Execution;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Host.Workflows;

// Read-only views over an operation's durably finalized results tree. This is
// intentionally NOT a workspace filesystem API or an artifact upload service.
/// <summary>Exposes report-bound finalized files rather than arbitrary workspace paths.</summary>
/// <remarks>
/// Final report bytes must match durable finalization and accepted snapshot identity. Artifact IDs select
/// known candidates, never caller-supplied paths. Handle-relative opens protect reads against path redirection;
/// size/time checks detect observed changes but are not a filesystem snapshot or a complete content-lock guarantee.
/// </remarks>
internal static class OperationArtifactReader
{
    internal const int MaximumChunkBytes = 64 * 1024;
    private const int MaximumCatalogEntries = 512;

    private sealed record Candidate(string Id, string Kind, string? NodeId, string Path, string? ExpectedDigest = null);

    /// <summary>Reads and verifies a finalized CMake report against ledger identity and terminal state.</summary>
    /// <remarks>
    /// Refuses unfinalized/wrong-domain operations and reports over 16 MiB. The opened file bytes must match
    /// the committed report SHA-256; live or uncertain run.json files are not exposed as terminal evidence.
    /// Cancellation affects this read only and does not alter execution or finalization.
    /// </remarks>
    internal static async Task<WorkflowReportSnapshot> ReportAsync(
        WorkspaceReadPaths paths, string operationId, CancellationToken ct) =>
        (await ReadReportAsync(paths, operationId, ct)).Report;

    private static async Task<(WorkflowReportSnapshot Report, NativeReportReference? Native)> ReadReportAsync(
        WorkspaceReadPaths paths, string operationId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(operationId) || operationId.Length > 128)
        {
            throw new ArgumentException("Invalid operation ID.", nameof(operationId));
        }

        _ = paths.Database(WorkflowLedgerPath.Resolve(paths.WorkspaceDirectory));
        using DurableAcceptanceStore store = new(paths.WorkspaceDirectory, readOnly: true);
        AcceptedWorkflow accepted = store.Get(operationId)
                                    ?? throw new KeyNotFoundException("Unknown operation.");
        if (store.GetDomainKind(operationId) != "workflow")
        {
            throw new ApplicationRefusal("wrong_domain", "Use execution/report for process operations.");
        }

        DurableAcceptanceStore.Finalization finalized = store.GetFinalization(operationId)
                                                        ?? throw new ApplicationRefusal("not_finalized",
                                                            "No durable terminal report yet.");
        string directory = paths.Require(finalized.RunDirectory);
        if (store.UsesNativeWorkflowReports && store.ReadBinaryInput(operationId) is not null)
        {
            NativeReportReference reference = store.ReadNativeReportReference(operationId)
                                              ?? throw new ApplicationRefusal("report_changed",
                                                  "Native terminal report reference is absent.");
            NativeExecutionReport evidence = await store.ReadNativeReportAsync(accepted, reference, ct);
            return evidence.Report.Status != finalized.State || evidence.ExitCode != finalized.ExitCode ||
                   !string.Equals(evidence.RunDirectory, directory, StringComparison.Ordinal)
                ? throw new ApplicationRefusal("report_changed", "Native terminal report failed verification.")
                : (new WorkflowReportSnapshot(1, directory, finalized.ReportSha256, evidence.Report), reference);
        }

        string reportPath = WithinResults(paths, directory, "run.json");
        await using FileStream reportFile = OperationArtifactFile.OpenRead(paths.WorkspaceDirectory, reportPath);
        if (reportFile.Length > 16 * 1024 * 1024)
        {
            throw new ApplicationRefusal("resource_limit", "Terminal report exceeds 16 MiB.");
        }

        using MemoryStream buffer = new();
        await reportFile.CopyToAsync(buffer, ct);
        WorkflowReportSnapshot report = WorkflowQueries.ReportFromBytes(directory, buffer.ToArray());
        return !string.Equals(report.Revision, finalized.ReportSha256, StringComparison.OrdinalIgnoreCase) ||
               !string.Equals(report.Report.Status, finalized.State, StringComparison.Ordinal) ||
               !string.Equals(report.Report.ManifestHash, accepted.ManifestSha256,
                   StringComparison.OrdinalIgnoreCase) || report.Report.FinishedAt is null
            ? throw new ApplicationRefusal("report_changed", "The durable report failed verification.")
            : (report, null);
    }

    /// <summary>Builds a bounded catalog with complete file hashes from verified finalization evidence.</summary>
    /// <remarks>
    /// Delegates process-domain catalogs to their adapter. Missing optional files are skipped because nodes
    /// may never have started; digest-bound native terminal outputs must still exist. Checks size and last-write
    /// time around hashing; at most 512 catalog entries per page.
    /// Returns evidence observed now, not a promise that external writers cannot later change those files.
    /// </remarks>
    internal static Task<OperationArtifactList> ListAsync(
        WorkspaceReadPaths paths, string operationId, CancellationToken ct) =>
        ListAsync(paths, operationId, null, ct);

    internal static async Task<OperationArtifactList> ListAsync(
        WorkspaceReadPaths paths, string operationId, int? candidateOffset, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(candidateOffset.GetValueOrDefault());
        if (ProcessArtifactReader.IsProcess(paths, operationId))
        {
            return await ProcessArtifactReader.ListAsync(paths, operationId, candidateOffset, ct);
        }

        (WorkflowReportSnapshot report, NativeReportReference? native) = await ReadReportAsync(paths, operationId, ct);
        List<OperationArtifactInfo> result = [];
        int start = candidateOffset.GetValueOrDefault();
        int index = 0;
        int? nextCandidateOffset = null;
        if (native is not null)
        {
            long stamp = report.Report.FinishedAt.GetValueOrDefault().UtcTicks;
            if (start == 0)
            {
                byte[] projection = VerifiedReportProjection(report);
                result.Add(new("report", "report", null, "run.json", projection.LongLength, stamp, report.Revision));
            }

            if (start <= 1)
            {
                result.Add(new("native-report", "native-report", null, "execution-report.capnp", native.StoredLength,
                    stamp, native.Blob.Value));
            }

            index = 2;
        }

        foreach (Candidate candidate in Candidates(report, native is null))
        {
            ct.ThrowIfCancellationRequested();
            int current = index++;
            if (current < start)
            {
                continue;
            }

            if (current - start >= MaximumCatalogEntries)
            {
                if (!candidateOffset.HasValue)
                {
                    throw new ApplicationRefusal("resource_limit", "Use paged artifact discovery for this operation.");
                }

                nextCandidateOffset = current;
                break;
            }

            string path = WithinResults(paths, report.RunDirectory, candidate.Path);
            bool required = candidate.Id == "report" || (native is not null && IsRequiredTerminalArtifact(candidate));
            await using FileStream? file = OperationArtifactFile.OpenCatalogFile(
                paths.WorkspaceDirectory, path, optional: !required);
            if (file is null)
            {
                continue; // A node not dispatched has no logs.
            }

            long size = file.Length;
            long stamp = File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks;
            string sha = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
            if (file.Length != size || File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks != stamp)
            {
                throw new ApplicationRefusal("artifact_changed", "Artifact changed during catalog creation.");
            }

            if (candidate.ExpectedDigest is { } digest &&
                !string.Equals(sha, digest, StringComparison.OrdinalIgnoreCase))
            {
                throw new ApplicationRefusal("artifact_changed",
                    "A saved artifact no longer matches the report digest.");
            }

            result.Add(new(candidate.Id, candidate.Kind, candidate.NodeId,
                Path.GetRelativePath(report.RunDirectory, path).Replace('\\', '/'), size, stamp, sha));
        }

        return new(operationId, report.Revision, result)
        {
            NativeReportDocumentId = native?.Document.Value,
            NativeReportBlobId = native?.Blob.Value,
            NextCandidateOffset = nextCandidateOffset
        };
    }

    /// <summary>Reads at most 64 KiB from an opaque report-bound artifact ID.</summary>
    /// <remarks>
    /// Revalidates terminal report binding, expected file size and last-write ticks, then checks the same metadata
    /// after the range read. These checks cannot detect every same-size/timestamp-preserving content change;
    /// consumers must verify the assembled file against the catalog SHA-256. Cancellation has no operation side effects.
    /// </remarks>
    internal static async Task<OperationArtifactChunk> ReadChunkAsync(
        WorkspaceReadPaths paths, OperationArtifactChunkRequest request, CancellationToken ct)
    {
        if (request.Count is < 1 or > MaximumChunkBytes || request.Offset < 0 ||
            request.ExpectedSize < 0 || request.ExpectedLastWriteUtcTicks < 0 ||
            request.Offset > request.ExpectedSize)
        {
            throw new ArgumentException("Invalid artifact range or expected identity.");
        }

        if (ProcessArtifactReader.IsProcess(paths, request.OperationId))
        {
            return await ProcessArtifactReader.ReadChunkAsync(paths, request, ct);
        }

        (WorkflowReportSnapshot report, NativeReportReference? native) =
            await ReadReportAsync(paths, request.OperationId, ct);
        if (native is not null && request.ArtifactId == "report")
        {
            byte[] projection = VerifiedReportProjection(report);
            long ticks = report.Report.FinishedAt.GetValueOrDefault().UtcTicks;
            if (projection.LongLength != request.ExpectedSize || ticks != request.ExpectedLastWriteUtcTicks)
            {
                throw new ApplicationRefusal("artifact_changed", "Report projection changed since catalog discovery.");
            }

            int offset = checked((int)request.Offset);
            int length = Math.Min(request.Count, projection.Length - offset);
            return new("report", request.Offset, projection.LongLength, ticks,
                projection.AsSpan(offset, length).ToArray(), offset + length == projection.Length);
        }

        if (native is not null && request.ArtifactId == "native-report")
        {
            long ticks = report.Report.FinishedAt.GetValueOrDefault().UtcTicks;
            if (native.StoredLength != request.ExpectedSize || ticks != request.ExpectedLastWriteUtcTicks)
            {
                throw new ApplicationRefusal("artifact_changed", "Native report changed since catalog discovery.");
            }

            using DurableAcceptanceStore store = new(paths.WorkspaceDirectory, readOnly: true);
            using DocumentSession session = await store.OpenNativeReportDocumentAsync(native, ct);
            int offset = checked((int)request.Offset);
            int length = (int)Math.Min(request.Count, native.StoredLength - offset);
            byte[] content = session.InspectStoredBytes(frame => frame.Slice(offset, length).ToArray());
            return new("native-report", request.Offset, native.StoredLength, ticks, content,
                request.Offset + length == native.StoredLength);
        }

        // The artifact ID is opaque; it selects a known report-bound file, never a path.
        Candidate candidate = Candidates(report, native is null).FirstOrDefault(c => c.Id == request.ArtifactId)
                              ?? throw new ApplicationRefusal("not_found", "Unknown operation artifact.");
        string path = WithinResults(paths, report.RunDirectory, candidate.Path);
        await using FileStream file = OperationArtifactFile.OpenRead(paths.WorkspaceDirectory, path);
        long size = file.Length;
        long stamp = File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks;
        if (size != request.ExpectedSize || stamp != request.ExpectedLastWriteUtcTicks)
        {
            throw new ApplicationRefusal("artifact_changed", "The artifact changed since catalog discovery.");
        }

        int count = (int)Math.Min(request.Count, size - request.Offset);
        byte[] bytes = new byte[count];
        _ = file.Seek(request.Offset, SeekOrigin.Begin);
        await file.ReadExactlyAsync(bytes, ct);
        return file.Length != size || File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks != stamp
            ? throw new ApplicationRefusal("artifact_changed", "The artifact changed during transfer.")
            : new(candidate.Id, request.Offset, size, stamp, bytes, request.Offset + count == size);
    }

    private static byte[] VerifiedReportProjection(WorkflowReportSnapshot report)
    {
        byte[] projection = DurableAcceptanceStore.ProjectWorkflowReport(report.Report);
        return Convert.ToHexString(SHA256.HashData(projection)) == report.Revision
            ? projection
            : throw new ApplicationRefusal("report_changed", "Native report projection differs from finalization.");
    }

    internal static async Task VerifyTerminalArtifactsAsync(WorkspaceReadPaths paths, NativeExecutionReport terminal,
        CancellationToken ct)
    {
        WorkflowReportSnapshot report = new(1, terminal.RunDirectory, "", terminal.Report);
        foreach (Candidate candidate in Candidates(report, includePhysicalReport: false))
        {
            ct.ThrowIfCancellationRequested();
            if (!IsRequiredTerminalArtifact(candidate))
            {
                continue;
            }

            string path = WithinResults(paths, terminal.RunDirectory, candidate.Path);
            await using FileStream stream = OperationArtifactFile.OpenRead(paths.WorkspaceDirectory, path);
            long size = stream.Length;
            long stamp = File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks;
            string hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
            if (stream.Length != size || File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks != stamp ||
                !hash.Equals(candidate.ExpectedDigest, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Required terminal artifact differs from the runner evidence.");
            }
        }
    }

    private static bool IsRequiredTerminalArtifact(Candidate candidate) =>
        candidate.ExpectedDigest is not null && candidate.Kind is "output" or "snapshot" or "trace";

    private static IEnumerable<Candidate> Candidates(WorkflowReportSnapshot report, bool includePhysicalReport)
    {
        if (includePhysicalReport)
        {
            yield return new("report", "report", null, "run.json");
        }

        foreach (NodeResult node in report.Report.Nodes)
        {
            if (!string.IsNullOrWhiteSpace(node.Stdout))
            {
                yield return new("stdout:" + node.Id, "stdout", node.Id, node.Stdout);
            }

            if (!string.IsNullOrWhiteSpace(node.Stderr))
            {
                yield return new("stderr:" + node.Id, "stderr", node.Id, node.Stderr);
            }

            if (node.Artifact is { Executable: { } executable } artifact &&
                IsLexicallyWithin(report.RunDirectory, executable))
            {
                yield return new("binary:" + node.Id, "binary", node.Id, executable, artifact.Sha256);
            }

            if (node.Kind is "profile" or "profile_snapshot"
                && node.Outputs.TryGetValue("rawTrace", out string? trace)
                && IsLexicallyWithin(report.RunDirectory, trace)
                && !string.Equals(Path.GetExtension(trace), ".trace", StringComparison.OrdinalIgnoreCase))
            {
                string? hash = node.Profile is { } profile && profile.RawTrace == trace ? profile.RawTraceSha256 : null;
                yield return new("trace:" + node.Id, "trace", node.Id, trace, hash);
            }

            for (int i = 0; i < node.DeclaredArtifacts.Count; i++)
            {
                WorkflowArtifactEvidence evidence = node.DeclaredArtifacts[i];
                // Only materializations under the owned results tree. An arbitrary
                // build/source-tree output is not authorized for remote download.
                if (evidence.SnapshotPath is { } snapshot)
                {
                    yield return new($"snapshot:{node.Id}:{i}", "snapshot", node.Id, snapshot,
                        includePhysicalReport ? null : evidence.Sha256);
                }
                else if (evidence.Role == "output" && IsLexicallyWithin(report.RunDirectory, evidence.Path))
                {
                    string relative = Path.GetRelativePath(report.RunDirectory, evidence.Path);
                    bool bound = !includePhysicalReport || (report.Report.SourceSnapshotId is not null &&
                                                            relative.StartsWith(
                                                                SourceBoundArtifactLayout.OutputDirectory +
                                                                Path.DirectorySeparatorChar, StringComparison.Ordinal));
                    string? digest = bound ? evidence.Sha256 : null;
                    yield return new($"output:{node.Id}:{i}", "output", node.Id, evidence.Path, digest);
                }
            }
        }
    }

    private static bool IsLexicallyWithin(string runDirectory, string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        string full = Path.GetFullPath(Path.IsPathFullyQualified(candidate)
            ? candidate
            : Path.Combine(runDirectory, candidate));
        string relative = Path.GetRelativePath(runDirectory, full);
        return !Path.IsPathRooted(relative) && relative != ".." &&
               !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static string WithinResults(WorkspaceReadPaths paths, string runDirectory, string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            throw new ApplicationRefusal("path_not_allowed", "Empty artifact path.");
        }

        string path = Path.GetFullPath(Path.IsPathFullyQualified(candidate)
            ? candidate
            : Path.Combine(runDirectory, candidate));
        // Preliminary workspace validation; final authority is the descriptor-
        // relative, no-follow open anchored to the workspace handle.
        // Do not substitute the resolved result into the lexical results boundary.
        string relative = Path.GetRelativePath(runDirectory, path);
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new ApplicationRefusal("path_not_allowed", "Artifact escapes its results directory.");
        }

        _ = paths.Require(path);
        return path;
    }
}