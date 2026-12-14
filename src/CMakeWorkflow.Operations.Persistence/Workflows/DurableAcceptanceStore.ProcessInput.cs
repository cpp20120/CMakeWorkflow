using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Host.Execution;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Host.Workflows;

public sealed partial class DurableAcceptanceStore
{
    private const string NativeProcessInputSchema = """

                                                    CREATE TABLE process_admitted_inputs (
                                                        operation_id TEXT PRIMARY KEY NOT NULL REFERENCES accepted_workflows(operation_id),
                                                        format INTEGER NOT NULL CHECK(format IN (0,1)),
                                                        frame_sha256 TEXT,
                                                        frame BLOB,
                                                        CHECK((format=0 AND frame_sha256 IS NULL AND frame IS NULL) OR
                                                              (format=1 AND frame_sha256 IS NOT NULL AND length(frame_sha256)=64 AND
                                                               frame IS NOT NULL AND length(frame) BETWEEN 16 AND 16777224))
                                                    ) STRICT;
                                                    """;

    private byte[] ReadProcessSubmission(string source)
    {
        using FileStream file = OperationArtifactFile.OpenRead(workspace, source);
        if (file.Length is < 1 or > 2 * 1024 * 1024)
        {
            throw new InvalidDataException("Process manifest is outside the supported size range.");
        }

        byte[] bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return file.ReadByte() == -1
            ? bytes
            : throw new InvalidDataException("Process manifest changed while reading.");
    }

    private void InsertProcessInput(string operation, byte[] frame, SqliteTransaction transaction)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
                              INSERT INTO process_admitted_inputs(operation_id,format,frame_sha256,frame)
                              VALUES($id,1,$sha,$frame);
                              """;
        _ = command.Parameters.AddWithValue("$id", operation);
        _ = command.Parameters.AddWithValue("$sha", Hex(frame));
        _ = command.Parameters.AddWithValue("$frame", frame);
        _ = command.ExecuteNonQuery();
    }

    internal ProcessWorkflowManifest ReadProcessPlan(string operation, WorkspaceReadPaths? paths = null,
        SqliteTransaction? transaction = null)
    {
        using SqliteCommand command = UsesNativeJsonAdmission
            ? new SqliteCommand("""
                                SELECT a.manifest_sha256,a.snapshot,n.format,n.frame_sha256,n.frame
                                FROM accepted_workflows a LEFT JOIN process_admitted_inputs n USING(operation_id)
                                WHERE a.operation_id=$id;
                                """, connection)
            : new SqliteCommand(
                "SELECT manifest_sha256,snapshot,0,NULL,NULL FROM accepted_workflows WHERE operation_id=$id;",
                connection);
        command.Transaction = transaction;
        _ = command.Parameters.AddWithValue("$id", operation);
        using SqliteDataReader row = command.ExecuteReader();
        if (!row.Read() || row.IsDBNull(2))
        {
            throw new InvalidDataException("Missing authoritative process input.");
        }

        string sourceSha = row.GetString(0);
        byte[] historical = (byte[])row.GetValue(1);
        ProcessWorkflowManifest plan;
        switch (row.GetInt32(2))
        {
            case 0 when string.Equals(sourceSha, Hex(historical), StringComparison.OrdinalIgnoreCase):
                plan = ProcessWorkflowDomain.ParsePlan(historical);
                break;
            case 1 when historical.Length == 0:
                byte[] frame = (byte[])row.GetValue(4);
                if (!string.Equals(Hex(frame), row.GetString(3), StringComparison.Ordinal))
                {
                    throw new InvalidDataException("Native process input digest changed.");
                }

                plan = NativeProcessInput.Decode(frame, sourceSha);
                break;
            default:
                throw new InvalidDataException("Process input authority differs from admission.");
        }

        return ProcessWorkflowDomain.ValidatePlan(plan, paths);
    }
}