using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Storage.Documents;

internal sealed record VerifiedHistoricalCompletion(
    DocumentDescriptor Descriptor,
    HistoricalCompletionEvidence Completion,
    HistoricalAdmissionEvidence Admission,
    HistoricalResultEvidence Result,
    HistoricalMigrationEvidence? Migration = null);

public sealed partial class DocumentStore
{
    internal const string HistoricalAdmissionReference = "admission";
    internal const string HistoricalCompletionReference = "completion";
    private const string HistoricalResultReference = "result";

    internal async Task<DocumentDescriptor> PublishHistoricalAdmissionAsync(string run,
        DocumentDescriptor scheduleDocument,
        HistoricalScheduleEvidence schedule, HistoricalAdmissionEvidence admission, CancellationToken ct)
    {
        RequireHistoricalAuthority();
        EncodedDocument document =
            WorkflowDocuments.ImportCampaignEvidence(admission.Encode(), DocumentCodec.HistoricalAdmissionCapnp);
        // Use the canonical copy for validation and subsequent publication.
        admission = HistoricalAdmissionEvidence.Decode(document.Bytes);
        using ArtifactStoreFiles.StoreLease lease = await AcquireAsync(create: false, ct).ConfigureAwait(false);
        using Catalog catalog = OpenCatalog();
        ValidateAdmission(catalog, scheduleDocument, schedule, admission);
        await VerifyHistoricalSourcesAsync(run, admission, ct).ConfigureAwait(false);
        return await PublishHistoricalReferenceAsync(catalog, document, HistoricalAdmissionReference, ct)
            .ConfigureAwait(false);
    }

    internal async Task<(DocumentDescriptor Descriptor, HistoricalAdmissionEvidence Evidence)?>
        ReadHistoricalAdmissionAsync(
            DocumentDescriptor scheduleDocument, HistoricalScheduleEvidence schedule, CancellationToken ct)
    {
        RequireHistoricalAuthority();
        using ArtifactStoreFiles.StoreLease lease = await AcquireAsync(create: false, ct).ConfigureAwait(false);
        using Catalog catalog = OpenCatalog();
        DocumentDescriptor? descriptor = catalog.Resolve(1, HistoricalAdmissionReference);
        if (descriptor is null)
        {
            return null;
        }

        HistoricalAdmissionEvidence admission = HistoricalAdmissionEvidence.Decode(await ReadHistoricalFrameAsync(
            descriptor,
            DocumentCodec.HistoricalAdmissionCapnp, ct).ConfigureAwait(false));
        ValidateAdmission(catalog, scheduleDocument, schedule, admission);
        return (descriptor, admission);
    }

    internal async Task<DocumentDescriptor> PublishHistoricalResultAsync(string run, OrderedCommandJournal journal,
        OrderedCommandJournal.HistoricalScheduleReference admitted, DocumentDescriptor scheduleDocument,
        HistoricalScheduleEvidence schedule, HistoricalResultEvidence result, CancellationToken ct)
    {
        RequireHistoricalAuthority();
        EncodedDocument document =
            WorkflowDocuments.ImportCampaignEvidence(result.Encode(), DocumentCodec.HistoricalResultCapnp);
        result = HistoricalResultEvidence.Decode(document.Bytes);
        using ArtifactStoreFiles.StoreLease lease = await AcquireAsync(create: false, ct).ConfigureAwait(false);
        using Catalog catalog = OpenCatalog();
        DocumentDescriptor admissionDescriptor = RequireHistoricalReference(catalog, HistoricalAdmissionReference);
        DocumentDescriptor seal = RequireHistoricalReference(catalog, HistoricalSealReference);
        CheckResultBindings(result, admissionDescriptor, seal);
        HistoricalAdmissionEvidence admission = HistoricalAdmissionEvidence.Decode(await ReadHistoricalFrameAsync(
            admissionDescriptor,
            DocumentCodec.HistoricalAdmissionCapnp, ct).ConfigureAwait(false));
        ValidateAdmission(catalog, scheduleDocument, schedule, admission);
        OrderedCommandJournal.HistoricalEvidence evidence = await VerifyHistoricalSealLeasedAsync(catalog, seal,
            journal, admitted,
            scheduleDocument, schedule, ct).ConfigureAwait(false);
        await VerifyHistoricalResultAsync(run, admission, result, schedule, evidence.Entries, ct).ConfigureAwait(false);
        return await PublishHistoricalReferenceAsync(catalog, document, HistoricalResultReference, ct)
            .ConfigureAwait(false);
    }

    internal async Task<DocumentDescriptor> PublishHistoricalCompletionAsync(string run, OrderedCommandJournal journal,
        OrderedCommandJournal.HistoricalScheduleReference admitted, DocumentDescriptor scheduleDocument,
        HistoricalScheduleEvidence schedule, long finishedUtcTicks, CancellationToken ct)
    {
        RequireHistoricalAuthority();
        using ArtifactStoreFiles.StoreLease lease = await AcquireAsync(create: false, ct).ConfigureAwait(false);
        using Catalog catalog = OpenCatalog();
        (HistoricalCompletionEvidence completion, _, _) = await VerifyHistoricalDependenciesAsync(catalog, run, journal,
            admitted,
            scheduleDocument, schedule, finishedUtcTicks, ct).ConfigureAwait(false);
        EncodedDocument document =
            WorkflowDocuments.ImportCampaignEvidence(completion.Encode(), DocumentCodec.HistoricalCompletionCapnp);
        return await PublishHistoricalReferenceAsync(catalog, document, HistoricalCompletionReference, ct)
            .ConfigureAwait(false);
    }

    internal async Task<VerifiedHistoricalCompletion?> ReadHistoricalCompletionAsync(string run,
        OrderedCommandJournal journal,
        OrderedCommandJournal.HistoricalScheduleReference admitted, DocumentDescriptor scheduleDocument,
        HistoricalScheduleEvidence schedule, CancellationToken ct)
    {
        RequireHistoricalAuthority();
        using ArtifactStoreFiles.StoreLease lease = await AcquireAsync(create: false, ct).ConfigureAwait(false);
        using Catalog catalog = OpenCatalog();
        DocumentDescriptor? retained = catalog.Resolve(1, HistoricalCompletionReference);
        if (retained is null)
        {
            return null;
        }

        HistoricalCompletionEvidence completion = HistoricalCompletionEvidence.Decode(await ReadHistoricalFrameAsync(
            retained,
            DocumentCodec.HistoricalCompletionCapnp, ct).ConfigureAwait(false));
        (HistoricalCompletionEvidence expected, HistoricalAdmissionEvidence admission,
                HistoricalResultEvidence result) =
            await VerifyHistoricalDependenciesAsync(catalog, run, journal, admitted, scheduleDocument, schedule,
                    completion.FinishedUtcTicks, ct)
                .ConfigureAwait(false);
        return completion == expected
            ? new(retained, completion, admission, result)
            : throw new InvalidDataException("Historical completion differs from its verified dependencies.");
    }

    internal async Task<bool> HasVerifiedHistoricalResultAsync(string run, OrderedCommandJournal journal,
        OrderedCommandJournal.HistoricalScheduleReference admitted, DocumentDescriptor scheduleDocument,
        HistoricalScheduleEvidence schedule, CancellationToken ct)
    {
        RequireHistoricalAuthority();
        using ArtifactStoreFiles.StoreLease lease = await AcquireAsync(create: false, ct).ConfigureAwait(false);
        using Catalog catalog = OpenCatalog();
        if (catalog.Resolve(1, HistoricalResultReference) is null)
        {
            return false;
        }

        _ = await VerifyHistoricalDependenciesAsync(catalog, run, journal, admitted, scheduleDocument, schedule,
            DateTimeOffset.MaxValue.UtcTicks, ct).ConfigureAwait(false);
        return true;
    }

    private async Task<(HistoricalCompletionEvidence Completion, HistoricalAdmissionEvidence Admission,
            HistoricalResultEvidence Result)>
        VerifyHistoricalDependenciesAsync(Catalog catalog, string run, OrderedCommandJournal journal,
            OrderedCommandJournal.HistoricalScheduleReference admitted,
            DocumentDescriptor scheduleDocument, HistoricalScheduleEvidence schedule, long finishedUtcTicks,
            CancellationToken ct)
    {
        DocumentDescriptor admissionDescriptor = RequireHistoricalReference(catalog, HistoricalAdmissionReference);
        HistoricalAdmissionEvidence admission = HistoricalAdmissionEvidence.Decode(await ReadHistoricalFrameAsync(
            admissionDescriptor,
            DocumentCodec.HistoricalAdmissionCapnp, ct).ConfigureAwait(false));
        ValidateAdmission(catalog, scheduleDocument, schedule, admission);
        if (finishedUtcTicks < admission.StartedUtcTicks)
        {
            throw new InvalidDataException("Historical completion precedes admission.");
        }

        DocumentDescriptor seal = RequireHistoricalReference(catalog, HistoricalSealReference);
        DocumentDescriptor resultDescriptor = RequireHistoricalReference(catalog, HistoricalResultReference);
        HistoricalResultEvidence result = HistoricalResultEvidence.Decode(await ReadHistoricalFrameAsync(
            resultDescriptor,
            DocumentCodec.HistoricalResultCapnp, ct).ConfigureAwait(false));
        CheckResultBindings(result, admissionDescriptor, seal);
        OrderedCommandJournal.HistoricalEvidence evidence = await VerifyHistoricalSealLeasedAsync(catalog, seal,
            journal, admitted,
            scheduleDocument, schedule, ct).ConfigureAwait(false);
        await VerifyHistoricalSourcesAsync(run, admission, ct).ConfigureAwait(false);
        await VerifyHistoricalResultAsync(run, admission, result, schedule, evidence.Entries, ct).ConfigureAwait(false);
        HistoricalCompletionEvidence completion = new(ReferenceTo(admissionDescriptor), ReferenceTo(scheduleDocument),
            ReferenceTo(seal), ReferenceTo(resultDescriptor), evidence.Digest, schedule.MeasurementSetSha256,
            schedule.Entries.Count, finishedUtcTicks);
        return (completion, admission, result);
    }

    private async Task<DocumentDescriptor> PublishHistoricalReferenceAsync(Catalog catalog, EncodedDocument document,
        string name,
        CancellationToken ct)
    {
        DocumentDescriptor? retained = catalog.Resolve(1, name);
        if (retained is not null)
        {
            await VerifyHistoricalIdentityAsync(retained, document, ct).ConfigureAwait(false);
            return retained;
        }

        return await PublishLeasedAsync(catalog, document, ct, name, immutableReference: true).ConfigureAwait(false);
    }

    private static DocumentDescriptor RequireHistoricalReference(Catalog catalog, string name) =>
        catalog.Resolve(1, name) ?? throw new InvalidDataException("Missing retained historical dependency: " + name);

    private static HistoricalDocumentReference ReferenceTo(DocumentDescriptor descriptor) =>
        new(descriptor.Id.Value, descriptor.Blob.Value);

    private static void ValidateAdmission(Catalog catalog, DocumentDescriptor scheduleDocument,
        HistoricalScheduleEvidence schedule,
        HistoricalAdmissionEvidence admission)
    {
        if (catalog.Resolve(1, HistoricalNumericalStore.ScheduleReference) != scheduleDocument ||
            admission.Schedule != ReferenceTo(scheduleDocument) ||
            admission.SchedulePublicSha256 != schedule.PublicSha256 ||
            admission.MeasurementSetSha256 != schedule.MeasurementSetSha256 ||
            admission.SourceIdentity != schedule.SourceIdentity)
        {
            throw new InvalidDataException("Historical authority admission differs from its schedule.");
        }
    }

    private static void CheckResultBindings(HistoricalResultEvidence result, DocumentDescriptor admission,
        DocumentDescriptor seal)
    {
        if (result.Admission != ReferenceTo(admission) || result.Seal != ReferenceTo(seal))
        {
            throw new InvalidDataException("Historical result differs from the admitted or sealed evidence.");
        }
    }

    private async Task VerifyHistoricalSourcesAsync(string run, HistoricalAdmissionEvidence admission,
        CancellationToken ct)
    {
        JsonObject legacyPreimage = [];
        foreach (HistoricalFileDigest file in admission.SourceFiles)
        {
            legacyPreimage[file.Path] = file.Sha256;
            await VerifyHistoricalPathAsync(run, "source/" + file.Path, file.Sha256, ct).ConfigureAwait(false);
        }

        if (!string.Equals(OrderedCommandJournal.Hash(legacyPreimage.ToJsonString()), admission.SourceIdentity,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Historical source inventory differs from its admitted identity.");
        }
    }

    private async Task VerifyHistoricalResultAsync(string run, HistoricalAdmissionEvidence admission,
        HistoricalResultEvidence result, HistoricalScheduleEvidence schedule,
        IReadOnlyList<OrderedCommandJournal.Entry> entries,
        CancellationToken ct)
    {
        Dictionary<string, OrderedCommandJournal.Entry> commands =
            entries.ToDictionary(entry => entry.Intent.Label, StringComparer.Ordinal);
        await VerifyProvenanceAsync(run, commands, "cpu", ["lscpu"], result.Cpu, ct).ConfigureAwait(false);
        await VerifyProvenanceAsync(run, commands, "compiler", ["clang++", "--version"], result.Compiler, ct)
            .ConfigureAwait(false);
        await VerifyProvenanceAsync(run, commands, "perf-version", ["perf", "version", "--build-options"], result.Perf,
            ct).ConfigureAwait(false);

        HashSet<(string Profile, bool FramePointers)> binaries = [];
        foreach (HistoricalExecutable binary in result.Executables)
        {
            string expectedPath = HistoricalBinaryPath(binary.Profile, binary.FramePointers);
            if (binary.File.Path != expectedPath)
            {
                throw new InvalidDataException("Historical executable path differs from the scheduled build.");
            }

            _ = binaries.Add((binary.Profile, binary.FramePointers));
            await VerifyHistoricalPathAsync(run, binary.File.Path, binary.File.Sha256, ct).ConfigureAwait(false);
        }

        Dictionary<(string Label, bool FramePointers), uint> periods =
            result.Periods.ToDictionary(period => (period.Label, period.FramePointers), period => period.Period);
        foreach ((string Profile, int Workers, string Scenario) group in schedule.Entries
                     .Select(item => (item.Profile, item.Workers, item.Scenario)).Distinct())
        {
            VerifySamplingCommands(run, admission, schedule, commands, periods, group, null);
            if (!binaries.Contains((group.Profile, false)))
            {
                throw new InvalidDataException("Historical result lacks a scheduled executable.");
            }

            if (result.FramePointers is { } pointers)
            {
                VerifySamplingCommands(run, admission, schedule, commands, periods, group, pointers);
                if (!binaries.Contains((group.Profile, true)))
                {
                    throw new InvalidDataException("Historical result lacks a diagnostic executable.");
                }
            }
        }

        int expectedBinaries = schedule.Entries.Select(item => item.Profile).Distinct(StringComparer.Ordinal).Count() *
                               (result.FramePointers is null ? 1 : 2);
        if (periods.Count != 0 || binaries.Count != expectedBinaries)
        {
            throw new InvalidDataException("Historical result contains unscheduled sampling periods or executables.");
        }
    }

    private static void VerifySamplingCommands(string run, HistoricalAdmissionEvidence admission,
        HistoricalScheduleEvidence schedule,
        Dictionary<string, OrderedCommandJournal.Entry> commands, Dictionary<(string, bool), uint> periods,
        (string Profile, int Workers, string Scenario) group, HistoricalFramePointers? pointers)
    {
        bool fp = pointers is not null;
        string workers = group.Workers.ToString(CultureInfo.InvariantCulture);
        string label = group.Profile + "-" + workers + "-" + group.Scenario;
        string record = (fp ? "fp-record-" : "periodic-record-") + label;
        string binary = Path.Combine(run,
            HistoricalBinaryPath(group.Profile, fp).Replace('/', Path.DirectorySeparatorChar));
        string output = Path.Combine(run, fp ? "profiles-fp" : "profiles", label, "perf.data");
        if (!periods.Remove((label, fp), out uint period) ||
            !commands.TryGetValue(record, out OrderedCommandJournal.Entry? entry) ||
            entry.Intent.DeclaredOutput != output)
        {
            throw new InvalidDataException("Historical result lacks a committed sampling period.");
        }

        string[] capture =
        [
            "perf", "record", "-o", output, "-e", admission.RecordEvent, "-c",
            period.ToString(CultureInfo.InvariantCulture), "--call-graph", pointers?.CallGraph ?? admission.CallGraph,
            "--"
        ];
        string[] workload = [binary, "--workers", workers, "--scenario", group.Scenario];
        string[] pin = ["taskset", "-c", schedule.CpuSet];
        string[] argv = fp ? [.. pin, .. capture, .. workload] : [.. capture, .. pin, .. workload];
        (string Label, string Command)[] reportSteps = fp
            ? [("fp-hotspots-", "report"), ("fp-callgraph-", "report"), ("fp-flame-", "script")]
            : [("periodic-flat-", "report"), ("periodic-callgraph-", "report"), ("periodic-flame-", "script")];
        if (!entry.Intent.Argv.SequenceEqual(argv, StringComparer.Ordinal) ||
            reportSteps.Any(step =>
                !commands.TryGetValue(step.Label + label, out OrderedCommandJournal.Entry? report) ||
                !report.Intent.Argv.Take(4)
                    .SequenceEqual(["perf", step.Command, "-i", output], StringComparer.Ordinal)))
        {
            throw new InvalidDataException("Historical report evidence differs from its scheduled sampling command.");
        }
    }

    private static string HistoricalBinaryPath(string profile, bool framePointers) =>
        "build/" + profile + (framePointers ? "-fp" : "") + "/dagflow-stress-bench";

    private async Task VerifyProvenanceAsync(string run, Dictionary<string, OrderedCommandJournal.Entry> commands,
        string label, string[] argv, string expected, CancellationToken ct)
    {
        string path = Path.Combine(run, "logs", label + ".stdout");
        if (!commands.TryGetValue(label, out OrderedCommandJournal.Entry? command) ||
            !command.Intent.Argv.SequenceEqual(argv, StringComparer.Ordinal))
        {
            throw new InvalidDataException("Missing historical toolchain or CPU provenance: " + label);
        }

        historicalReadGuard?.Invoke(path);
        CheckAncestors(path);
        await using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous);
        if (file.Length > 256 * 1024 ||
            Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false)) !=
            command.Outcome!.StdoutSha256)
        {
            throw new InvalidDataException("Historical provenance log differs from its journal digest.");
        }

        file.Position = 0;
        using StreamReader reader = new(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        if (await reader.ReadToEndAsync(ct).ConfigureAwait(false) != expected)
        {
            throw new InvalidDataException("Historical result differs from its observed toolchain or CPU provenance.");
        }
    }

    private async Task VerifyHistoricalPathAsync(string run, string relative, string digest, CancellationToken ct)
    {
        string path = Path.GetFullPath(relative, run);
        string resolved = Path.GetRelativePath(run, path);
        if (Path.IsPathRooted(resolved) || resolved == ".." ||
            resolved.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Historical file escapes its admitted run directory.");
        }

        historicalReadGuard?.Invoke(path);
        CheckAncestors(path);
        await ArtifactStoreFiles.VerifyAsync(path, digest, new FileInfo(path).Length, ct).ConfigureAwait(false);
    }
}