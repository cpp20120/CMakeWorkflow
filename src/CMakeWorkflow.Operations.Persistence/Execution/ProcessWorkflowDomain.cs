using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Contracts.History;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Contracts.Docker;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Host.History;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CMakeWorkflow.Host.Workflows;

namespace CMakeWorkflow.Host.Execution;

// Domain-owned input validation, request identity and report interpretation.
/// <summary>Validates process-domain input and derives immutable admission identity.</summary>
/// <remarks>
/// Admission identity, manifest validation and checkpoint interpretation are separate from ledger acceptance.
/// This adapter does not own task lifetime, reserve results or authorize external dispatch.
/// </remarks>
internal static class ProcessWorkflowDomain
{
    /// <summary>Derives the process request digest without reading the manifest.</summary>
    /// <remarks>
    /// Caller must authorize/canonicalize Host paths first. Jobs must be 1..128 and participates in identity along
    /// with manifest path, expected hash and results path. This only constructs input for immutable ledger acceptance.
    /// </remarks>
    /// <param name="request">Domain-qualified request whose paths have already passed workspace authorization.</param>
    /// <param name="paths">Workspace authorization for an optional History database.</param>
    internal static DurableImmutableRequest Admission(ExecutionStartRequest request, WorkspaceReadPaths? paths = null)
    {
        if (request.Jobs is < 1 or > 128)
        {
            throw new ArgumentOutOfRangeException(nameof(request));
        }

        (HistoryPolicyMode mode, string? database) = request.HistoryPolicy is null
            ? (HistoryPolicyMode.Disabled, null)
            : WorkflowHistoryPolicy.Normalize(request.HistoryPolicy,
                paths ?? throw new ArgumentNullException(nameof(paths)));
        string identity = string.Join("\n", "execution/start:process:v1", request.Manifest,
            request.ManifestSha256.ToUpperInvariant(),
            request.Jobs.ToString(System.Globalization.CultureInfo.InvariantCulture), request.ResultsDirectory);
        if (database is not null)
        {
            identity += "\nhistory:" + mode + "\n" + database;
        }

        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return new(request.ClientRequestId, request.Manifest, request.ManifestSha256,
            request.ResultsDirectory, digest, "process", HistoryDatabase: database, HistoryMode: mode);
    }

    /// <summary>Parses and validates a bounded process graph without executing its commands.</summary>
    /// <remarks>
    /// Accepts process/schema 1, at most 2 MiB and 1..128 uniquely named nodes. Rejects missing dependencies
    /// and cycles. Explicit working directories must exist inside the workspace; null uses the workspace at execution.
    /// Executable availability and OS process-start requirements are deferred to execution, so a valid plan can still fail to launch.
    /// </remarks>
    /// <param name="snapshot">Original accepted manifest bytes; this method does not verify their hash against the ledger.</param>
    /// <param name="paths">Workspace policy used to authorize explicit working directories.</param>
    internal static ProcessWorkflowManifest ReadPlan(byte[] snapshot, WorkspaceReadPaths paths) =>
        ValidatePlan(ParsePlan(snapshot), paths);

    internal static ProcessWorkflowManifest ParsePlan(byte[] snapshot)
    {
        if (snapshot.Length is < 1 or > 2 * 1024 * 1024)
        {
            throw new InvalidDataException("Process manifest is outside the supported size range.");
        }

        // The native Docker source is an unpacked, canonical single-segment frame (first byte zero).
        // JSON remains a supported explicit authoring/import format; the durable input is always binary.
        return snapshot[0] == 0
            ? NativeProcessInput.DecodeDockerSubmission(snapshot)
            : JsonSerializer.Deserialize(snapshot, ProcessWorkflowJson.Default.ProcessWorkflowManifest)
              ?? throw new InvalidDataException("Invalid process execution manifest.");
    }

    internal static ProcessWorkflowManifest FromDockerDefinition(DockerWorkflowDefinition graph)
    {
        if (graph.Nodes.IsDefaultOrEmpty || graph.Nodes.Length > 128 || graph.Nodes.Any(node => node is null) ||
            !graph.Nodes.Any(node => node.Docker is not null))
        {
            throw new InvalidDataException("Expected a bounded typed Docker graph.");
        }

        return new(graph.SchemaVersion, graph.Domain, [.. graph.Nodes.Select(node =>
            new ProcessWorkflowNode(node.Id, null, [.. node.Arguments], [.. node.Dependencies],
                Resources: [.. node.Resources], Exclusive: node.Exclusive, TimeoutSeconds: node.TimeoutSeconds,
                Node: node.Node, DotNet: node.DotNet, Docker: node.Docker, CMakeBuildDirectory: node.CMakeBuildDirectory))]);
    }

    internal static ProcessWorkflowManifest ValidatePlan(ProcessWorkflowManifest manifest, WorkspaceReadPaths? paths)
    {
        if (manifest.Domain != "process" || manifest.SchemaVersion != 1 ||
            manifest.Nodes is not { Count: > 0 and <= 128 })
        {
            throw new InvalidDataException("Unsupported process manifest domain/schema/size.");
        }

        bool typed = manifest.Nodes.Any(node => node?.Node is not null);
        bool dotNet = manifest.Nodes.Any(node => node?.DotNet is not null);
        bool docker = manifest.Nodes.Any(node => node?.Docker is not null);
        if (!docker && typed && dotNet)
        {
            throw new InvalidDataException("A process workflow cannot mix Node.js and .NET providers.");
        }

        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (ProcessWorkflowNode node in manifest.Nodes)
        {
            if (node is null || ((typed || dotNet || docker) &&
                Convert.ToInt32(node.Node is not null) + Convert.ToInt32(node.DotNet is not null) +
                Convert.ToInt32(node.Docker is not null) + Convert.ToInt32(node.CMakeBuildDirectory is not null) != 1) ||
                string.IsNullOrWhiteSpace(node.Id) || node.Id.Length > 128 || !ids.Add(node.Id) ||
                (node.Node is null && node.DotNet is null && node.Docker is null && node.CMakeBuildDirectory is null &&
                 (string.IsNullOrWhiteSpace(node.Executable) || node.Executable.Length > 4096)) ||
                node.Arguments is { Count: > 256 } || node.Dependencies is { Count: > 128 } ||
                node.Resources is { Count: > 128 } || node.TimeoutSeconds is < 1 or > 86400)
            {
                throw new InvalidDataException("Invalid or duplicate process workflow node.");
            }

            if (node.Arguments?.Any(a => a is null) == true ||
                node.Resources?.Any(string.IsNullOrWhiteSpace) == true ||
                node.Dependencies?.Any(string.IsNullOrWhiteSpace) == true ||
                node.Environment?.Any(x => string.IsNullOrWhiteSpace(x.Key) || x.Value is null) == true)
            {
                throw new InvalidDataException("Invalid process node arguments, resources or environment.");
            }

            if (node.CMakeBuildDirectory is { } build)
            {
                if (!docker || node.Executable is not null || node.WorkingDirectory is not null ||
                    node.Environment is not null || node.Arguments is { Count: > 0 } ||
                    string.IsNullOrWhiteSpace(build) || Path.IsPathRooted(build) || build.Split('/', '\\').Contains("..") ||
                    build.Contains(':', StringComparison.Ordinal) || build.Any(char.IsControl))
                {
                    throw new InvalidDataException("Expected a workspace-relative configured CMake build directory.");
                }

                _ = paths?.Require(Path.Combine(paths.WorkspaceDirectory, build));
            }

            if (node.Docker is not null)
            {
                DockerProcessContract.Validate(node, paths);
            }

            if (node.Node is not null)
            {
                NodeProcessContract.Validate(node, paths);
            }

            if (node.DotNet is not null)
            {
                DotNetProcessContract.Validate(node, paths);
            }

            if (paths is not null && node.WorkingDirectory is not null)
            {
                string wd = Path.IsPathFullyQualified(node.WorkingDirectory)
                    ? node.WorkingDirectory
                    : Path.Combine(paths.WorkspaceDirectory, node.WorkingDirectory);
                _ = paths.Require(wd);
                if (!Directory.Exists(wd))
                {
                    throw new DirectoryNotFoundException(wd);
                }
            }
        }

        Dictionary<string, int> visited = new(StringComparer.Ordinal);
        Dictionary<string, ProcessWorkflowNode> table = manifest.Nodes.ToDictionary(x => x.Id, StringComparer.Ordinal);
        if (docker)
        {
            DockerProcessContract.ValidateOwnership(table);
        }

        foreach (ProcessWorkflowNode node in manifest.Nodes.Where(node =>
                     node.DotNet is { } spec && DotNetProcessContract.UsesDependencyEntry(spec)))
        {
            string[] reference = node.DotNet!.Entry!.Split('/');
            if (reference.Length != 3 || node.Dependencies?.Contains(reference[1], StringComparer.Ordinal) != true ||
                !table.TryGetValue(reference[1], out ProcessWorkflowNode? dependency) ||
                dependency.DotNet is not { } producer)
            {
                throw new InvalidDataException(
                    "A .NET execution dependency must name a required artifact from a direct .NET dependency.");
            }

            NodeExecutionArtifact? artifact =
                producer.Artifacts.SingleOrDefault(item => item.Required && item.Name == reference[2]);
            if (artifact is null || DotNetProcessContract.IsManagedAssemblyArtifact(artifact) !=
                (node.DotNet.Kind == DotNetOperationKind.ExecuteAssembly))
            {
                throw new InvalidDataException(
                    "A .NET execution dependency must name a required artifact that matches the consumer's executable type.");
            }
        }

        void Visit(string id)
        {
            if (visited.GetValueOrDefault(id) == 2)
            {
                return;
            }

            if (visited.GetValueOrDefault(id) == 1)
            {
                throw new InvalidDataException("Process workflow dependency cycle.");
            }

            visited[id] = 1;
            foreach (string dep in table[id].Dependencies ?? [])
            {
                if (!table.ContainsKey(dep))
                {
                    throw new InvalidDataException("Unknown process dependency: " + dep);
                }

                Visit(dep);
            }

            visited[id] = 2;
        }

        foreach (ProcessWorkflowNode node in manifest.Nodes)
        {
            Visit(node.Id);
        }

        return manifest;
    }
}

/// <summary>Interprets process report bytes for dispatch, recovery and finalization.</summary>
/// <remarks>
/// Stateless shared instance. Parsing verifies structure and state evidence; ledger callers separately bind hashes,
/// operation identity and revisions. Operator reconciliation never grants permission to retry an uncertain running node.
/// </remarks>
internal sealed class ProcessCheckpointEvidenceCodec : IOperationCheckpointEvidenceCodec
{
    internal static ProcessCheckpointEvidenceCodec Instance { get; } = new(false);
    internal static ProcessCheckpointEvidenceCodec Native { get; } = new(true);
    private readonly bool native;

    private ProcessCheckpointEvidenceCodec(bool native)
    {
        this.native = native;
    }

    internal ProcessOperationReport Read(byte[] bytes) =>
        native ? NativeProcessCheckpointCodec.Decode(bytes).Report : Parse(bytes);

    /// <summary>Rejects inconsistent process checkpoint identity, node states and dependency references.</summary>
    /// <remarks>
    /// Validates schema/domain, SHA-256 syntax, 0..1 resume count and bounded unique node IDs.
    /// A succeeded node requires exit code 0, timestamps and log names; running requires start time and log names.
    /// This is structural validation, not proof that referenced logs exist or that the checkpoint belongs to an operation.
    /// </remarks>
    internal static ProcessOperationReport Parse(byte[] bytes)
    {
        ProcessOperationReport report =
            JsonSerializer.Deserialize(bytes, ProcessWorkflowJson.Default.ProcessOperationReport)
            ?? throw new InvalidDataException("Invalid process operation checkpoint.");
        return Validate(report);
    }

    internal static ProcessOperationReport Validate(ProcessOperationReport report)
    {
        if (report.Domain != "process" || report.SchemaVersion != 1 ||
            report.SnapshotSha256 is not { Length: 64 } || !report.SnapshotSha256.All(Uri.IsHexDigit) ||
            report.ResumeCount is < 0 or > 1 || report.Nodes is not { Count: > 0 and <= 128 } ||
            report.Status is not ("pending" or "running" or "succeeded" or "failed" or "canceled" or
                "blocked" or "needs_attention" or "outcome_unknown"))
        {
            throw new InvalidDataException("Invalid process checkpoint identity/structure.");
        }

        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (ProcessNodeReport? node in report.Nodes)
        {
            if (node is null || string.IsNullOrWhiteSpace(node.Id) || !ids.Add(node.Id) ||
                node.Status is not ("pending" or "running" or "succeeded" or "failed" or "canceled" or
                    "blocked" or "needs_attention" or "outcome_unknown"))
            {
                throw new InvalidDataException("Invalid process checkpoint node.");
            }

            if ((node.Status == "succeeded" && (node.ExitCode != 0 || node.StartedAt is null ||
                                                node.FinishedAt is null || node.Stdout is null ||
                                                node.Stderr is null)) ||
                (node.Status == "running" && (node.StartedAt is null || node.Stdout is null || node.Stderr is null)))
            {
                throw new InvalidDataException("Inconsistent process checkpoint result.");
            }
        }

        foreach (ProcessNodeReport node in report.Nodes)
        {
            if (!node.Artifacts.IsDefaultOrEmpty &&
                (node.Artifacts.Length > 66 ||
                 node.Artifacts.Select(item => item.Name).Distinct(StringComparer.Ordinal).Count() !=
                 node.Artifacts.Length ||
                 node.Artifacts.Any(item => item.Length < 0 || item.Sha256 is not { Length: 64 } ||
                                            !item.Sha256.All(Uri.IsHexDigit) ||
                                            !item.Leaf.StartsWith("process-artifact-", StringComparison.Ordinal) ||
                                            item.Leaf != Path.GetFileName(item.Leaf) ||
                                            string.IsNullOrWhiteSpace(item.Name))))
            {
                throw new InvalidDataException("Invalid process artifact evidence.");
            }

            if (node.ActionCacheKey is { } key &&
                (node.Status != "succeeded" || key.Length != 64 || !key.All(char.IsAsciiHexDigitLower) ||
                 node.Artifacts is not [{ }] || node.ProcessResources is not null))
            {
                throw new InvalidDataException("Invalid process Action Cache evidence.");
            }

            if (node.Dependencies is { } dependencies && (dependencies.Count > 128 ||
                                                          dependencies.Distinct(StringComparer.Ordinal).Count() !=
                                                          dependencies.Count ||
                                                          dependencies.Any(d => !ids.Contains(d) || d == node.Id)))
            {
                throw new InvalidDataException("Invalid process checkpoint dependency IDs.");
            }
        }

        return report;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Requires a running report with at least one running node. This establishes intent, not proof of process start.
    /// </remarks>
    public OperationCheckpointEvidence ForDispatch(byte[] checkpointBytes) => DispatchEvidence(Read(checkpointBytes));

    // Only consume a report already structurally validated by Parse/Decode.
    internal static OperationCheckpointEvidence DispatchEvidence(ProcessOperationReport report) =>
        report.Domain != "process" || report.SchemaVersion != 1 || report.Status != "running" ||
        !report.Nodes.Any(n => n.Status == "running")
            ? throw new InvalidDataException("Process checkpoint has no admitted dispatch.")
            : new(report.SnapshotSha256);

    /// <inheritdoc/>
    /// <remarks>
    /// Requires reconciled needs_attention evidence, no prior resume and bounded embedded prior/dispatch checkpoints.
    /// ValidateRecovery must show unchanged node results and no prior admission evidence for nodes eligible to run.
    /// </remarks>
    public OperationCheckpointEvidence ForResume(byte[] checkpointBytes)
    {
        NativeProcessCheckpoint? nativeReport = native ? NativeProcessCheckpointCodec.Decode(checkpointBytes) : null;
        ProcessOperationReport report = nativeReport?.Report ?? Parse(checkpointBytes);
        if (report.Status != "needs_attention" || report.RecoveryPhase != "reconciled" ||
            report.ResumeCount != 0 || report.Recovery is not { } audit ||
            string.IsNullOrWhiteSpace(audit.Note) || audit.Note.Length > 4096 || audit.ConfirmedAt == default ||
            audit.PreviousCheckpoint is not { Length: > 0 and <= 4 * 1024 * 1024 } ||
            audit.DispatchCheckpoint is not { Length: > 0 and <= 4 * 1024 * 1024 })
        {
            throw new InvalidOperationException("resume_checkpoint_not_safe");
        }

        if (nativeReport is not null)
        {
            NativeProcessCheckpoint prior = NativeProcessCheckpointCodec.Decode(audit.PreviousCheckpoint);
            NativeProcessCheckpoint bound = NativeProcessCheckpointCodec.Decode(audit.DispatchCheckpoint);
            if (nativeReport.Binding != prior.Binding || nativeReport.Binding != bound.Binding ||
                bound.Generation > prior.Generation || prior.Generation >= nativeReport.Generation ||
                bound.EventCursor > prior.EventCursor || prior.EventCursor > nativeReport.EventCursor)
            {
                throw new InvalidDataException("Native process recovery crosses operation bindings or generations.");
            }

            ValidateRecovery(report, prior.Report, bound.Report, native: true);
        }
        else
        {
            ValidateRecovery(report, Parse(audit.PreviousCheckpoint), Parse(audit.DispatchCheckpoint));
        }

        return new(report.SnapshotSha256, ResumeSourceCheckpointSha256:
            Convert.ToHexString(SHA256.HashData(audit.DispatchCheckpoint)));
    }

    /// <summary>Identifies state categories that may be reset after complete recovery validation.</summary>
    /// <remarks>
    /// Pending, blocked and needs_attention alone do not prove safe redispatch. NeverAdmitted and the bound
    /// dispatch checkpoint must also show that the node has no execution evidence.
    /// </remarks>
    internal static bool Eligible(ProcessNodeReport node) =>
        node.Status is "pending" or "blocked" or "needs_attention";

    private static bool NeverAdmitted(ProcessNodeReport node) => Eligible(node) &&
                                                                 node.StartedAt is null && node.FinishedAt is null &&
                                                                 node.ExitCode is null &&
                                                                 node.Stdout is null && node.Stderr is null;

    /// <summary>Checks that recovery preserves results and only admits nodes with no previous dispatch evidence.</summary>
    /// <remarks>
    /// All three reports must share snapshot identity and ordered node IDs. Current node bytes must equal prior node bytes.
    /// Running/outcome_unknown nodes are refused. Eligible nodes must lack timestamps, exit code and log names
    /// in both current and bound reports; previously terminal bound results must remain unchanged.
    /// </remarks>
    /// <param name="report">Proposed recovery report; this method does not mutate it.</param>
    /// <param name="prior">Exact pre-recovery report embedded in the recovery audit.</param>
    /// <param name="bound">Exact dispatch checkpoint retained by the ledger.</param>
    /// <param name="native">Uses struct field equality for native evidence.</param>
    internal static void ValidateRecovery(ProcessOperationReport report, ProcessOperationReport prior,
        ProcessOperationReport bound, bool native = false)
    {
        if (prior.Recovery is not null || prior.ResumeCount != 0 || bound.ResumeCount != 0 ||
            bound.Status != "running" || !bound.Nodes.Any(n => n.Status == "running") ||
            !string.Equals(report.SnapshotSha256, prior.SnapshotSha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(report.SnapshotSha256, bound.SnapshotSha256, StringComparison.OrdinalIgnoreCase) ||
            !report.Nodes.Select(n => n.Id).SequenceEqual(prior.Nodes.Select(n => n.Id)) ||
            !report.Nodes.Select(n => n.Id).SequenceEqual(bound.Nodes.Select(n => n.Id)))
        {
            throw new InvalidOperationException("process_recovery_identity_mismatch");
        }

        for (int i = 0; i < report.Nodes.Count; ++i)
        {
            ProcessNodeReport node = report.Nodes[i];
            // Recovery never changes a node result. In particular an operator's
            // operation-level decision is not authority to retry a running node.
            if (!Equal(node, prior.Nodes[i]) ||
                node.Status is "running" or "outcome_unknown" ||
                (Eligible(node) && (!NeverAdmitted(node) || !NeverAdmitted(bound.Nodes[i]))) ||
                (bound.Nodes[i].Status is "succeeded" or "failed" or "canceled" &&
                 !Equal(node, bound.Nodes[i])))
            {
                throw new InvalidOperationException("process_recovery_unresolved_or_previously_dispatched");
            }
        }

        bool Equal(ProcessNodeReport lhs, ProcessNodeReport rhs) => native
            ? NativeProcessCheckpointCodec.EqualNodes(lhs, rhs)
            : JsonSerializer.SerializeToUtf8Bytes(lhs, ProcessWorkflowJson.Default.ProcessNodeReport)
                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(rhs, ProcessWorkflowJson.Default.ProcessNodeReport));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Requires a finish timestamp, terminal status and a matching 0/1/130 exit code. Pending, running and
    /// outcome_unknown node states prevent finalization; succeeded reports require every node to have succeeded.
    /// </remarks>
    public OperationCheckpointEvidence ForFinalization(byte[] checkpointBytes, int exitCode)
    {
        ProcessOperationReport report = Read(checkpointBytes);
        return report.Domain != "process" || report.SchemaVersion != 1 || report.FinishedAt is null ||
               report.Status is not ("succeeded" or "failed" or "canceled") ||
               report.Nodes.Any(n => n.Status is "pending" or "running" or "outcome_unknown") ||
               (report.Status == "succeeded" && report.Nodes.Any(n => n.Status != "succeeded")) ||
               (report.Status == "succeeded" ? 0 : report.Status == "canceled" ? 130 : 1) != exitCode
            ? throw new InvalidOperationException("process_operation_report_not_terminal")
            : new(report.SnapshotSha256, report.Status, report.ResumeCount);
    }
}