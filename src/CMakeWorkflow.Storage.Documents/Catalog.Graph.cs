using CMakeWorkflow.Core.Persistence;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Storage.Documents;

internal sealed partial class Catalog
{
    internal IEnumerable<DocumentDescriptor> GraphDocuments(CancellationToken ct)
    {
        using SqliteCommand command = Command($"SELECT {Columns} FROM documents ORDER BY id;");
        using SqliteDataReader rows = command.ExecuteReader();
        while (rows.Read())
        {
            ct.ThrowIfCancellationRequested();
            string id = rows.GetString(0);
            yield return ArtifactStoreFiles.IsCanonicalHex(id, 64)
                ? ReadDescriptor(rows, new(id))
                : throw new InvalidDataException("Invalid document identity.");
        }
    }

    internal IEnumerable<(int Role, string Name, DocumentId Target)> GraphRetention(CancellationToken ct)
    {
        using SqliteCommand command = Command("SELECT role,name,document FROM retention ORDER BY role,name;");
        using SqliteDataReader rows = command.ExecuteReader();
        while (rows.Read())
        {
            ct.ThrowIfCancellationRequested();
            int role = rows.GetInt32(0);
            string id = rows.GetString(2);
            yield return role is 1 or 2 && ArtifactStoreFiles.IsCanonicalHex(id, 64)
                ? (role, rows.GetString(1), new(id))
                : throw new InvalidDataException("Unsupported document retention entry.");
        }
    }

    internal IEnumerable<(DocumentId Legacy, DocumentId Binary)> GraphEquivalence(CancellationToken ct)
    {
        using SqliteCommand command = Command("SELECT legacy,binary FROM equivalence ORDER BY legacy,binary;");
        using SqliteDataReader rows = command.ExecuteReader();
        while (rows.Read())
        {
            ct.ThrowIfCancellationRequested();
            yield return (new(rows.GetString(0)), new(rows.GetString(1)));
        }
    }
}