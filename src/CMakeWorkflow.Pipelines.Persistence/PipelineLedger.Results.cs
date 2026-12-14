using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Pipelines.Persistence;

internal sealed record ExperimentArtifact(
    string Id,
    string Kind,
    string? Node,
    string Path,
    long Size,
    long Ticks,
    string Sha256);

internal sealed record ExperimentReportDocument(string Id, string Blob, long Size);

internal sealed record ExperimentEvidence(
    string Operation,
    string ReportHash,
    string History,
    ReadOnlyMemory<byte> Report,
    IReadOnlyList<ExperimentArtifact> Artifacts,
    ExperimentReportDocument? Document = null);

public sealed partial class PipelineLedger
{
    private const string ResultSchema = """
                                        CREATE TABLE IF NOT EXISTS experiment_results (
                                            plan_id TEXT PRIMARY KEY REFERENCES pipeline_runs(client_request_id),
                                            child_operation TEXT NOT NULL,
                                            report_sha256 TEXT NOT NULL CHECK(length(report_sha256)=64),
                                            history_status TEXT NOT NULL,
                                            report BLOB NOT NULL,
                                            artifact_count INTEGER NOT NULL CHECK(artifact_count>0)
                                        ) STRICT, WITHOUT ROWID;
                                        CREATE TABLE IF NOT EXISTS experiment_result_artifacts (
                                            plan_id TEXT NOT NULL REFERENCES experiment_results(plan_id),
                                            ordinal INTEGER NOT NULL CHECK(ordinal>=0),
                                            artifact_id TEXT NOT NULL,
                                            kind TEXT NOT NULL,
                                            node_id TEXT,
                                            relative_path TEXT NOT NULL,
                                            size INTEGER NOT NULL CHECK(size>=0),
                                            ticks INTEGER NOT NULL,
                                            sha256 TEXT NOT NULL CHECK(length(sha256)=64),
                                            PRIMARY KEY(plan_id,ordinal), UNIQUE(plan_id,artifact_id)
                                        ) STRICT, WITHOUT ROWID;
                                        """;

    private const string ReportDocumentSchema = """
                                                CREATE TABLE IF NOT EXISTS experiment_result_documents (
                                                    plan_id TEXT PRIMARY KEY REFERENCES experiment_results(plan_id),
                                                    document_id TEXT NOT NULL CHECK(length(document_id)=64),
                                                    blob_id TEXT NOT NULL CHECK(length(blob_id)=64),
                                                    stored_length INTEGER NOT NULL CHECK(stored_length BETWEEN 16 AND 16777224)
                                                ) STRICT, WITHOUT ROWID;
                                                """;

    private const string ResultWriterFence =
        "ALTER TABLE experiment_results ADD COLUMN native_format INTEGER NOT NULL DEFAULT 1 CHECK(native_format=1);";

    internal ExperimentEvidence? ReadExperimentEvidence(string id)
    {
        using SqliteTransaction tx = db.BeginTransaction(deferred: true);
        using SqliteCommand exists =
            Command("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='experiment_results';", tx);
        if (exists.ExecuteScalar() is not 1L)
        {
            using SqliteCommand version = Command("PRAGMA user_version;", tx);
            return version.ExecuteScalar() is long schema && schema >= 3
                ? throw new InvalidDataException("Missing native experiment result table.")
                : null;
        }

        ExperimentEvidence? result = ReadExperimentEvidence(id, tx);
        tx.Commit();
        return result;
    }

    private ExperimentEvidence? ReadExperimentEvidence(string id, SqliteTransaction tx)
    {
        string operation, hash, history;
        byte[] report;
        int count;
        using (SqliteCommand row =
               Command(
                   "SELECT child_operation,report_sha256,history_status,report,artifact_count FROM experiment_results WHERE plan_id=$id;",
                   tx))
        {
            Add(row, "$id", id);
            using SqliteDataReader reader = row.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            operation = reader.GetString(0);
            hash = reader.GetString(1);
            history = reader.GetString(2);
            report = (byte[])reader.GetValue(3);
            count = reader.GetInt32(4);
        }

        List<ExperimentArtifact> artifacts = [];
        using (SqliteCommand rows = Command("""
                                            SELECT ordinal,artifact_id,kind,node_id,relative_path,size,ticks,sha256
                                            FROM experiment_result_artifacts WHERE plan_id=$id ORDER BY ordinal;
                                            """, tx))
        {
            Add(rows, "$id", id);
            using SqliteDataReader reader = rows.ExecuteReader();
            while (reader.Read())
            {
                if (reader.GetInt32(0) != artifacts.Count)
                {
                    throw new InvalidDataException("Experiment artifact ordinal mismatch.");
                }

                artifacts.Add(new(reader.GetString(1), reader.GetString(2), Optional(reader, 3), reader.GetString(4),
                    reader.GetInt64(5), reader.GetInt64(6), reader.GetString(7)));
            }
        }

        if (count != artifacts.Count)
        {
            throw new InvalidDataException("Incomplete experiment artifact catalog.");
        }

        ExperimentReportDocument? document = null;
        using (SqliteCommand version = Command("PRAGMA user_version;", tx))
        {
            if (version.ExecuteScalar() is 4L or 5L)
            {
                using SqliteCommand reference = Command("""
                                                        SELECT document_id,blob_id,stored_length FROM experiment_result_documents WHERE plan_id=$id;
                                                        """, tx);
                Add(reference, "$id", id);
                using SqliteDataReader reader = reference.ExecuteReader();
                document = reader.Read() ? new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2)) : null;
            }
        }

        ExperimentEvidence result = new(operation, hash, history, report, artifacts, document);
        VerifyExperimentEvidence(id, result, tx);
        return result;
    }

    private void VerifyExperimentEvidence(string id, ExperimentEvidence result, SqliteTransaction tx)
    {
        if (documents is not null)
        {
            string operation = FindOperationId(id, tx)
                               ?? throw new InvalidDataException("Experiment result has no pipeline admission.");
            _ = Read(operation, tx);
        }

        using SqliteCommand stage = Command("""
                                            SELECT count(*) FROM pipeline_runs AS r JOIN pipeline_stages AS s USING(operation_id)
                                            WHERE r.client_request_id=$id AND s.child_operation_id=$operation
                                              AND s.status IN ('succeeded','failed') AND s.evidence_reference=$reference;
                                            """, tx);
        Add(stage, "$id", id);
        Add(stage, "$operation", result.Operation);
        Add(stage, "$reference", $"child-report:{result.Operation}:sha256:{result.ReportHash.ToUpperInvariant()}");
        bool validPayload = result.Document is { } document
            ? result.Report.IsEmpty && result.Artifacts.Count(a => a.Id == "native-report" &&
                                                                   a.Size == document.Size &&
                                                                   string.Equals(a.Sha256, document.Blob,
                                                                       StringComparison.OrdinalIgnoreCase)) == 1
            : !result.Report.IsEmpty && string.Equals(Convert.ToHexString(SHA256.HashData(result.Report.Span)),
                result.ReportHash, StringComparison.OrdinalIgnoreCase);
        if (stage.ExecuteScalar() is not 1L || !validPayload ||
            result.Artifacts.Count(a => a.Path == "run.json" &&
                                        (result.Document is not null || a.Size == result.Report.Length) &&
                                        string.Equals(a.Sha256, result.ReportHash,
                                            StringComparison.OrdinalIgnoreCase)) != 1)
        {
            throw new InvalidDataException("Experiment result differs from durable child evidence.");
        }
    }

    internal void RecordExperimentEvidence(string id, ExperimentEvidence result)
    {
        using SqliteTransaction tx = db.BeginTransaction();
        Execute(ResultSchema, tx);
        VerifyExperimentEvidence(id, result, tx);
        ExperimentEvidence? previous = ReadExperimentEvidence(id, tx);
        if (previous is not null)
        {
            if (previous.Operation != result.Operation || previous.ReportHash != result.ReportHash ||
                previous.History != result.History || previous.Document != result.Document ||
                !previous.Report.Span.SequenceEqual(result.Report.Span) ||
                !previous.Artifacts.SequenceEqual(result.Artifacts))
            {
                throw new InvalidDataException("Conflicting experiment result evidence.");
            }

            tx.Commit();
            return;
        }

        using (SqliteCommand row = Command("""
                                           INSERT INTO experiment_results(plan_id,child_operation,report_sha256,history_status,report,artifact_count) VALUES($id,$operation,$hash,$history,$report,$count);
                                           """, tx))
        {
            Add(row, "$id", id);
            Add(row, "$operation", result.Operation);
            Add(row, "$hash", result.ReportHash);
            Add(row, "$history", result.History);
            Add(row, "$report", result.Report.ToArray());
            Add(row, "$count", result.Artifacts.Count);
            _ = row.ExecuteNonQuery();
        }

        for (int i = 0; i < result.Artifacts.Count; i++)
        {
            ExperimentArtifact artifact = result.Artifacts[i];
            using SqliteCommand row = Command("""
                                              INSERT INTO experiment_result_artifacts VALUES($id,$ordinal,$artifact,$kind,$node,$path,$size,$ticks,$hash);
                                              """, tx);
            Add(row, "$id", id);
            Add(row, "$ordinal", i);
            Add(row, "$artifact", artifact.Id);
            Add(row, "$kind", artifact.Kind);
            Add(row, "$node", artifact.Node);
            Add(row, "$path", artifact.Path);
            Add(row, "$size", artifact.Size);
            Add(row, "$ticks", artifact.Ticks);
            Add(row, "$hash", artifact.Sha256);
            _ = row.ExecuteNonQuery();
        }

        ExperimentReportDocument document = result.Document
                                            ?? throw new InvalidDataException(
                                                "New experiment evidence requires a native report document.");
        Execute(ReportDocumentSchema, tx);
        using (SqliteCommand row = Command("""
                                           INSERT INTO experiment_result_documents VALUES($id,$document,$blob,$size);
                                           """, tx))
        {
            Add(row, "$id", id);
            Add(row, "$document", document.Id);
            Add(row, "$blob", document.Blob);
            Add(row, "$size", document.Size);
            _ = row.ExecuteNonQuery();
        }

        tx.Commit();
    }
}