using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Host.Workflows;

public sealed partial class DurableAcceptanceStore
{
    private const string NativeSelectionSchema = """
                                                 CREATE TABLE native_workflow_selections (
                                                     operation_id TEXT PRIMARY KEY NOT NULL REFERENCES accepted_workflows(operation_id),
                                                     node_count INTEGER NOT NULL CHECK(node_count >= 0)
                                                 ) STRICT;
                                                 CREATE TABLE native_workflow_selection_nodes (
                                                     operation_id TEXT NOT NULL REFERENCES native_workflow_selections(operation_id),
                                                     ordinal INTEGER NOT NULL CHECK(ordinal >= 0),
                                                     node_id TEXT NOT NULL,
                                                     PRIMARY KEY(operation_id, ordinal)
                                                 ) STRICT;
                                                 """;

    private void InsertNativeSelection(SqliteTransaction transaction, string operationId, string? canonicalJson)
    {
        // JSON remains part of the existing request digest contract, not persisted selection state.
        string[] nodes = canonicalJson is null
            ? []
            : JsonSerializer.Deserialize(canonicalJson, OperationLedgerJson.Default.StringArray)
              ?? throw new InvalidDataException("Missing accepted workflow selection.");
        using SqliteCommand header = connection.CreateCommand();
        header.Transaction = transaction;
        header.CommandText = "INSERT INTO native_workflow_selections(operation_id,node_count) VALUES($id,$count);";
        _ = header.Parameters.AddWithValue("$id", operationId);
        _ = header.Parameters.AddWithValue("$count", nodes.Length);
        _ = header.ExecuteNonQuery();

        using SqliteCommand insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText =
            "INSERT INTO native_workflow_selection_nodes(operation_id,ordinal,node_id) VALUES($id,$ordinal,$node);";
        _ = insert.Parameters.AddWithValue("$id", operationId);
        SqliteParameter ordinal = insert.Parameters.Add("$ordinal", SqliteType.Integer);
        SqliteParameter node = insert.Parameters.Add("$node", SqliteType.Text);
        for (int i = 0; i < nodes.Length; i++)
        {
            ordinal.Value = i;
            node.Value = nodes[i];
            _ = insert.ExecuteNonQuery();
        }
    }

    private string[] ReadNativeSelection(string operationId)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
                              SELECT s.node_count,n.ordinal,n.node_id
                              FROM native_workflow_selections s
                              LEFT JOIN native_workflow_selection_nodes n ON n.operation_id=s.operation_id
                              WHERE s.operation_id=$id ORDER BY n.ordinal;
                              """;
        _ = command.Parameters.AddWithValue("$id", operationId);
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read())
        {
            throw new InvalidDataException("Missing native workflow selection.");
        }

        long count = reader.GetInt64(0);
        List<string> nodes = [];
        do
        {
            if (reader.IsDBNull(1))
            {
                if (count != 0 || !reader.IsDBNull(2))
                {
                    throw new InvalidDataException("Incomplete native workflow selection.");
                }
            }
            else
            {
                if (reader.GetInt64(1) != nodes.Count || nodes.Count >= count)
                {
                    throw new InvalidDataException("Invalid native workflow selection order.");
                }

                nodes.Add(reader.GetString(2));
            }
        } while (reader.Read());

        return nodes.Count == count
            ? [.. nodes]
            : throw new InvalidDataException("Incomplete native workflow selection.");
    }
}