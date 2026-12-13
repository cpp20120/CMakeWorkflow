using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Storage.Documents;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Pipelines.Persistence;

public sealed partial class PipelineLedger
{
    private static string DocumentPath(string ledger) => ledger + ".documents";

    private static string CanonicalManifestHash(byte[] frame) => CapnpWire.HashCanonical(CapnpWire.Unframe(frame));

    private static string RetentionName(string operation, string publicSha256) =>
        $"pipeline/manifest/{operation}/{publicSha256}";

    private static DocumentDescriptor PublishManifest(DocumentStore destination, string operation, string publicSha256,
        byte[] frame, CancellationToken ct) =>
        destination.PublishPipelineManifestAsync(frame, RetentionName(operation, publicSha256), ct)
            .GetAwaiter().GetResult();

    private void InsertManifestReference(string operation, DocumentDescriptor descriptor, SqliteTransaction tx) =>
        InsertManifestReference(db, operation, descriptor, tx);

    private static void InsertManifestReference(SqliteConnection connection, string operation,
        DocumentDescriptor descriptor, SqliteTransaction tx)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
                              INSERT INTO pipeline_manifests(operation_id,document_id,blob_id,canonical_sha256,stored_length)
                              VALUES($operation,$document,$blob,$canonical,$length);
                              """;
        Add(command, "$operation", operation);
        Add(command, "$document", descriptor.Id.Value);
        Add(command, "$blob", descriptor.Blob.Value);
        Add(command, "$canonical", descriptor.Canonical!.Value.Value);
        Add(command, "$length", descriptor.StoredLength);
        _ = command.ExecuteNonQuery();
    }

    private PipelineDocument ReadNativeManifest(string operation, string publicSha256, SqliteTransaction tx,
        out DocumentDescriptor? descriptor)
    {
        using SqliteCommand query = Command("""
                                            SELECT document_id,blob_id,canonical_sha256,stored_length FROM pipeline_manifests WHERE operation_id=$operation;
                                            """, tx);
        Add(query, "$operation", operation);
        DocumentId id;
        string blob, canonical;
        long length;
        using (SqliteDataReader row = query.ExecuteReader())
        {
            if (!row.Read())
            {
                throw new InvalidDataException("Pipeline manifest document reference is missing.");
            }

            id = new(row.GetString(0));
            blob = row.GetString(1);
            canonical = row.GetString(2);
            length = row.GetInt64(3);
        }

        DocumentDescriptor? retained = documents!.ResolveReferenceAsync(RetentionName(operation, publicSha256))
            .GetAwaiter().GetResult();
        if (retained is null || retained.Id != id || retained.Codec != DocumentCodec.PipelineManifestCapnp ||
            retained.Blob.Value != blob || retained.Canonical?.Value != canonical || retained.StoredLength != length)
        {
            throw new InvalidDataException("Pipeline manifest document differs from its retained reference.");
        }

        using DocumentSession session = documents.OpenAsync(id, verification: VerificationMode.StoredBytes)
            .GetAwaiter().GetResult();
        if (session.Descriptor != retained)
        {
            throw new InvalidDataException("Pipeline manifest descriptor changed while opening.");
        }

        descriptor = retained;
        return session.InspectStoredBytes(bytes =>
            CapnpWire.HashCanonical(CapnpWire.Unframe(bytes)) == canonical
                ? PipelineNativeManifest.Decode(bytes)
                : throw new InvalidDataException("Pipeline manifest canonical digest mismatch."));
    }

    private static PipelineDocument ReadHistoricalManifest(string json, string digest)
    {
        return Encoding.UTF8.GetByteCount(json) > MaxManifestBytes ||
               Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))) != digest
            ? throw new InvalidDataException("Historical pipeline manifest SHA-256 mismatch.")
            : PipelineManifest.ParseJson(json);
    }
}