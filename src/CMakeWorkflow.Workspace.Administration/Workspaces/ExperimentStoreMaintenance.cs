using System.Text.Json;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.CMake.Serialization;
using CMakeWorkflow.Client.Experiments;
using CMakeWorkflow.Pipelines.Persistence;
using CMakeWorkflow.Storage.Documents;

namespace CMakeWorkflow.Developer.Workspaces;

internal static class ExperimentStoreMaintenance
{
    internal static void VerifyReportDescriptor(DocumentDescriptor descriptor, ExperimentReportDocument expected)
    {
        if (!string.Equals(descriptor.Id.Value, expected.Id, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(descriptor.Blob.Value, expected.Blob, StringComparison.OrdinalIgnoreCase) ||
            descriptor.StoredLength != expected.Size || descriptor.SchemaVersion != 1 ||
            descriptor.Codec != DocumentCodec.ExecutionReportCapnp)
        {
            throw new InvalidDataException("Verified experiment report differs from its native reference.");
        }
    }

    internal static byte[] ProjectVerifiedReport(ExperimentPlan plan, string child, string hash,
        long size, NativeExecutionReport terminal)
    {
        byte[] projection = JsonSerializer.SerializeToUtf8Bytes(terminal.Report, WorkflowJson.Default.WorkflowReport);
        return terminal.OperationId == child && terminal.Report.SourceSnapshotId == plan.SourceSnapshotId &&
               string.Equals(terminal.Report.ManifestHash, plan.ManifestSha256, StringComparison.OrdinalIgnoreCase) &&
               projection.Length == size && string.Equals(ExperimentPlan.Hash(projection), hash,
                   StringComparison.OrdinalIgnoreCase)
            ? projection
            : throw new InvalidDataException("Native experiment report differs from its finalized child evidence.");
    }

    internal static async Task VerifyDeploymentStoreAsync(string store, CancellationToken ct)
    {
        foreach (string directory in Directory.EnumerateDirectories(store))
        {
            string id = Path.GetFileName(directory);
            if (id.Length != 64 || !id.All(char.IsAsciiHexDigitUpper))
            {
                continue;
            }

            ExperimentPlan plan = await ReadPlanAsync(directory, id, ct);
            string database = Path.Combine(directory, "pipeline.db");
            if (File.Exists(database))
            {
                await DeploymentMaintenance.VerifyStoreDatabaseAsync(database, [1, 2, 3, 4, 5], ct);
                if (plan.SchemaVersion == 4)
                {
                    using PipelineLedger ledger = PipelineLedger.OpenReadOnly(database);
                    ExperimentEvidence? evidence = ledger.ReadExperimentEvidence(id);
                    if (evidence is { Document: { } report })
                    {
                        DocumentStore documents = DocumentStore.OpenExistingReportStore(ReportStorePath(directory));
                        using DocumentSession session = await documents.OpenAsync(new(report.Id), ct: ct);
                        VerifyReportDescriptor(session.Descriptor, report);
                        _ = ProjectVerifiedReport(plan, evidence.Operation, evidence.ReportHash,
                            evidence.Artifacts.Single(item => item.Path == "run.json").Size,
                            session.MaterializeExecutionReport());
                    }
                }
            }

            string reports = ReportStorePath(directory);
            if (Directory.Exists(reports))
            {
                await DocumentStore.VerifyProductionRetentionAsync(reports, ct);
            }
        }
    }

    internal static Task<ExperimentPlan> ReadPlanAsync(string directory, string id, CancellationToken ct)
    {
        string native = Path.Combine(directory, NativeExperimentController.PlanFile);
        return File.Exists(native)
            ? NativeExperimentController.ReadAsync(native, id, ct)
            : ExperimentPlan.ReadAsync(Path.Combine(directory, "plan.json"), id, ct);
    }

    internal static string ExperimentStore() => Path.GetFullPath(
        Environment.GetEnvironmentVariable("CMAKEWORKFLOW_EXPERIMENT_STORE") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify), "CMakeWorkflow", "experiments"));

    internal static string ReportStorePath(string directory) => Path.Combine(directory, "documents");
}