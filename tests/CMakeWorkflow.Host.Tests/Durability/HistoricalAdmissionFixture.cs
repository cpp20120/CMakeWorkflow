using CMakeWorkflow.Execution.Persistence;
using CMakeWorkflow.Core.Persistence;
using System.Globalization;
using System.Security.Cryptography;
using CMakeWorkflow.Host.Workflows;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Host.Tests.Durability;

// Manufacture historical test inputs without exposing a legacy admission switch
// in the current Host. Only tests own this writer; recovery uses production code.
internal static class HistoricalAdmissionFixture
{
    internal static AcceptedWorkflow SeedHistorical(this DurableAcceptanceStore store, string workspace,
        string id, string manifest, string sha, int jobs, string results) =>
        store.SeedHistorical(workspace, new WorkflowStartRequest(id, manifest, sha, jobs, results));

    internal static AcceptedWorkflow SeedHistorical(this DurableAcceptanceStore store, string workspace,
        WorkflowStartRequest request) => store.SeedHistorical(workspace, store.NormalizeWorkflowRequest(request));

    internal static AcceptedWorkflow SeedHistorical(this DurableAcceptanceStore store, string workspace,
        DurableImmutableRequest request)
    {
        if (store.BinaryLedger)
        {
            throw new InvalidOperationException("Historical fixture requires a legacy ledger.");
        }

        WorkspaceReadPaths paths = new(workspace);
        string source = paths.Require(request.SnapshotPath);
        _ = paths.Require(request.ResultsDirectory);
        byte[] snapshot = File.ReadAllBytes(source);
        string sha = Convert.ToHexString(SHA256.HashData(snapshot));
        if (!string.Equals(sha, request.SnapshotSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("stale_manifest");
        }

        using SqliteConnection sql = new(new SqliteConnectionStringBuilder
        {
            DataSource = WorkflowLedgerPath.Resolve(paths.WorkspaceDirectory),
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        sql.Open();
        using SqliteTransaction tx = sql.BeginTransaction();
        using (SqliteCommand identity = sql.CreateCommand())
        {
            identity.Transaction = tx;
            identity.CommandText = "SELECT id FROM workspace_identity;";
            if (!string.Equals((string?)identity.ExecuteScalar(), store.WorkspaceId, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Fixture workspace identity mismatch.");
            }
        }

        string operation = Guid.NewGuid().ToString("N");
        Write("""
              INSERT INTO accepted_workflows(request_id,operation_id,request_digest,manifest_sha256,
                  manifest_base_directory,snapshot,state)
              VALUES($request,$id,$digest,$sha,$base,$snapshot,'accepted_not_dispatched');
              """, ("$request", request.ClientRequestId), ("$id", operation), ("$digest", request.RequestDigest),
            ("$sha", sha), ("$base", Path.GetDirectoryName(source)!), ("$snapshot", snapshot));
        if (request.DomainKind != "workflow")
        {
            Write("INSERT INTO operation_domains(operation_id,domain_kind) VALUES($id,$kind);",
                ("$id", operation), ("$kind", request.DomainKind));
        }

        if (request.WorkflowSelection is { } selection)
        {
            Write("INSERT INTO workflow_selections(operation_id,node_ids) VALUES($id,$nodes);",
                ("$id", operation), ("$nodes", selection));
        }

        if (request.SourceSnapshotId is { } sourceId)
        {
            Write("INSERT INTO operation_source_snapshots(operation_id,snapshot_id) VALUES($id,$source);",
                ("$id", operation), ("$source", sourceId.ToUpperInvariant()));
        }

        if (request.HistoryDatabase is { } database)
        {
            Write("""
                  INSERT INTO workflow_history_intents(operation_id,database_path,policy_mode,state,updated_at)
                  VALUES($id,$database,$mode,'Pending',$now);
                  """, ("$id", operation), ("$database", database), ("$mode", request.HistoryMode.ToString()),
                ("$now", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)));
        }

        tx.Commit();
        return store.Get(operation) ?? throw new InvalidDataException("Fixture admission missing.");

        void Write(string statement, params (string Name, object Value)[] parameters)
        {
            using SqliteCommand command = sql.CreateCommand();
            command.Transaction = tx;
            // All callers supply fixed SQL literals; data is bound through parameters.
#pragma warning disable CA2100
            command.CommandText = statement;
#pragma warning restore CA2100
            foreach ((string name, object value) in parameters)
            {
                _ = command.Parameters.AddWithValue(name, value);
            }

            _ = command.ExecuteNonQuery();
        }
    }
}