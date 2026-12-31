using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Host.Workflows;

internal sealed record DockerIntent(string Operation, string Node, string Token, string? Resource,
    string State, string? Diagnostic);

public sealed partial class DurableAcceptanceStore
{
    // Additive extension. Older workspaces are not modified by inspection or by non-Docker workflows.
    internal DockerIntent ArmDockerCleanup(string operation, string node)
    {
        using SqliteTransaction transaction = connection.BeginTransaction();
        using SqliteCommand sql = connection.CreateCommand();
        sql.Transaction = transaction;
        sql.CommandText = """
                          CREATE TABLE IF NOT EXISTS docker_cleanup_v1 (
                            operation TEXT NOT NULL REFERENCES accepted_workflows(operation_id),
                            node TEXT NOT NULL, token TEXT NOT NULL UNIQUE, resource TEXT,
                            state TEXT NOT NULL, diagnostic TEXT, updated INTEGER NOT NULL,
                            PRIMARY KEY(operation,node)
                          ) STRICT, WITHOUT ROWID;
                          """;
        _ = sql.ExecuteNonQuery();
        string token = Guid.NewGuid().ToString("N");
        sql.CommandText = """
                          INSERT INTO docker_cleanup_v1(operation,node,token,state,updated)
                          SELECT $operation,$node,$token,'interrupted',unixepoch()
                          WHERE EXISTS(SELECT 1 FROM process_launch_intents
                                       WHERE operation_id=$operation AND node_id=$node);
                          """;
        _ = sql.Parameters.AddWithValue("$operation", operation);
        _ = sql.Parameters.AddWithValue("$node", node);
        _ = sql.Parameters.AddWithValue("$token", token);
        if (sql.ExecuteNonQuery() != 1)
        {
            throw new InvalidOperationException("Docker cleanup requires a durable launch intent.");
        }

        transaction.Commit();
        return new(operation, node, token, null, "interrupted", null);
    }

    internal List<DockerIntent> DockerIntents(string? operation, bool pending)
    {
        using SqliteCommand sql = connection.CreateCommand();
        sql.CommandText = "SELECT 1 FROM sqlite_schema WHERE type='table' AND name='docker_cleanup_v1';";
        if (sql.ExecuteScalar() is null)
        {
            return [];
        }

        sql.CommandText = """
                          SELECT operation,node,token,resource,state,diagnostic FROM docker_cleanup_v1
                          WHERE ($operation IS NULL OR operation=$operation) AND ($pending=0 OR state!='completed')
                          ORDER BY updated,operation,node;
                          """;
        _ = sql.Parameters.AddWithValue("$operation", (object?)operation ?? DBNull.Value);
        _ = sql.Parameters.AddWithValue("$pending", pending);
        using SqliteDataReader row = sql.ExecuteReader();
        List<DockerIntent> result = [];
        while (row.Read())
        {
            result.Add(new(row.GetString(0), row.GetString(1), row.GetString(2),
                row.IsDBNull(3) ? null : row.GetString(3), row.GetString(4), row.IsDBNull(5) ? null : row.GetString(5)));
        }

        return result;
    }

    internal void RecordDockerState(DockerIntent intent, string state, string? resource, string? diagnostic = null)
    {
        using SqliteCommand sql = connection.CreateCommand();
        sql.CommandText = """
                          UPDATE docker_cleanup_v1 SET state=$state,resource=coalesce($resource,resource),
                            diagnostic=$diagnostic,updated=unixepoch()
                          WHERE operation=$operation AND node=$node AND token=$token AND state!='completed'
                            AND (resource IS NULL OR $resource IS NULL OR resource=$resource);
                          """;
        _ = sql.Parameters.AddWithValue("$operation", intent.Operation);
        _ = sql.Parameters.AddWithValue("$node", intent.Node);
        _ = sql.Parameters.AddWithValue("$token", intent.Token);
        _ = sql.Parameters.AddWithValue("$resource", (object?)resource ?? DBNull.Value);
        _ = sql.Parameters.AddWithValue("$state", state);
        _ = sql.Parameters.AddWithValue("$diagnostic", (object?)diagnostic ?? DBNull.Value);
        if (sql.ExecuteNonQuery() != 1)
        {
            throw new InvalidOperationException("Stale Docker cleanup observation.");
        }
    }
}
