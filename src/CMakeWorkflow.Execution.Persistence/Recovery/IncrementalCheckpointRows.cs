using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Security.Cryptography;
using CMakeWorkflow.CMake.Reporting;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.CMake.Recovery;

// A new on-disk format, never opened by the old checkpoint writer. The caller
// owns the run lease and the transaction. SQLite commits the header, changed
// node records and their Merkle paths together. The original full-frame codec
// remains the public checkpoint revision/projection boundary.
internal static class IncrementalCheckpointRows
{
    private const int MaxNodes = 16_384;
    private const int MaxFrame = 16_777_224;
    private const int HashSize = 32;
    private static readonly byte[] EmptyLeaf = SHA256.HashData([]);

    internal const string Schema = """

                                   CREATE TABLE incremental_checkpoint_heads (
                                       scope TEXT PRIMARY KEY,
                                       generation INTEGER NOT NULL CHECK(generation>0),
                                       node_count INTEGER NOT NULL CHECK(node_count BETWEEN 0 AND 16384),
                                       header BLOB NOT NULL CHECK(length(header) BETWEEN 16 AND 16777224),
                                       root BLOB NOT NULL CHECK(length(root)=32),
                                       binding BLOB NOT NULL CHECK(length(binding)=32)
                                   ) STRICT, WITHOUT ROWID;
                                   CREATE TABLE incremental_checkpoint_nodes (
                                       scope TEXT NOT NULL,
                                       position INTEGER NOT NULL CHECK(position BETWEEN 0 AND 16383),
                                       node_id TEXT NOT NULL,
                                       frame BLOB NOT NULL CHECK(length(frame) BETWEEN 16 AND 16777224),
                                       PRIMARY KEY(scope,position), UNIQUE(scope,node_id)
                                   ) STRICT, WITHOUT ROWID;
                                   CREATE TABLE incremental_checkpoint_hashes (
                                       scope TEXT NOT NULL,
                                       slot INTEGER NOT NULL CHECK(slot BETWEEN 1 AND 32767),
                                       digest BLOB NOT NULL CHECK(length(digest)=32),
                                       PRIMARY KEY(scope,slot)
                                   ) STRICT, WITHOUT ROWID;
                                   """;

    internal static bool EnabledForNewStores =>
        Environment.GetEnvironmentVariable("CMAKEWORKFLOW_INCREMENTAL_CHECKPOINTS") == "1";

    // This identity names the row-store revision, not the canonical full-frame SHA-256.
    internal readonly record struct Revision(long Generation, long EventCursor, string StateRoot, string BindingDigest);

    internal sealed record Head(NativeExecutionCheckpoint Header, int Count, byte[] Root, byte[] Binding, byte[] Frame)
    {
        internal Revision Identity => new(Header.Generation, Header.EventCursor,
            Convert.ToHexStringLower(Root), Convert.ToHexStringLower(Binding));
    }

    internal static Head? ReadHead(SqliteConnection database, SqliteTransaction transaction, string scope)
    {
        using SqliteCommand query = Command(database, transaction, scope, """
                                                                          SELECT generation,node_count,header,root,binding FROM incremental_checkpoint_heads WHERE scope=$scope;
                                                                          """);
        using SqliteDataReader row = query.ExecuteReader();
        if (!row.Read())
        {
            return null;
        }

        long generation = row.GetInt64(0);
        int count = row.GetInt32(1);
        byte[] frame = (byte[])row.GetValue(2);
        byte[] root = (byte[])row.GetValue(3);
        byte[] binding = (byte[])row.GetValue(4);
        return DecodeHead(scope, generation, count, frame, root, binding);
    }

    private static Head DecodeHead(string scope, long generation, int count, byte[] frame, byte[] root, byte[] binding)
    {
        if (count is < 0 or > MaxNodes || frame.Length is < 16 or > MaxFrame || root.Length != HashSize ||
            binding.Length != HashSize || !Binding(frame, root, count).AsSpan().SequenceEqual(binding))
        {
            throw new InvalidDataException("Incremental checkpoint header binding changed.");
        }

        NativeExecutionCheckpoint header = NativeExecutionReportCodec.DecodeCheckpoint(frame);
        return header.OperationId != scope || header.Generation != generation || header.Report.Nodes.Count != 0
            ? throw new InvalidDataException("Invalid incremental checkpoint header.")
            : new(header, count, root, binding, frame);
    }

    // Exact bytes, not a reconstruction from the decoded mutable report. Siblings
    // are concatenated 32-byte digests, starting at the leaf level. The position
    // and node count determine the orientation and the exact path length.
    internal sealed record NodeProof(int Position, string Id, byte[] Frame, byte[] Siblings);

    internal sealed record SelectionEvidence(
        int Count,
        byte[] HeaderFrame,
        byte[] Root,
        byte[] Binding,
        IReadOnlyList<NodeProof> Proofs);

    internal sealed record VerifiedSelection(Head Head, IReadOnlyList<NodeResult> Nodes);

    internal sealed record CapturedSelection(SelectionEvidence Evidence, VerifiedSelection Verified);

    // Capture historical evidence in the same SQLite transaction as the decision
    // that will persist it. The caller must not launch until that commit succeeds.
    internal static CapturedSelection CaptureSelection(SqliteConnection database, SqliteTransaction transaction,
        string scope, Revision expected, IReadOnlyList<int> positions)
    {
        if (positions.Count > MaxNodes)
        {
            throw new InvalidDataException("Invalid incremental checkpoint selection size.");
        }

        List<NodeProof> proofs = new(positions.Count);
        IReadOnlyList<NodeResult> nodes = ReadSelection(
            database, transaction, scope, expected, positions, proofs, out Head head);

        return new(
            new SelectionEvidence(head.Count, head.Frame, head.Root, head.Binding, proofs),
            new VerifiedSelection(head, nodes));
    }

    // Verify a detached historical selection without consulting the current head
    // or mutable node/hash rows. The expected revision is a separate identity.
    internal static VerifiedSelection VerifyEvidence(string scope, Revision expected, SelectionEvidence evidence)
    {
        Head head = DecodeHead(scope, expected.Generation, evidence.Count, evidence.HeaderFrame, evidence.Root,
            evidence.Binding);
        if (head.Identity != expected || evidence.Proofs.Count > head.Count)
        {
            throw new InvalidDataException("Incremental checkpoint evidence revision or selection changed.");
        }

        int leaves = LeafCount(head.Count);
        int pathBytes = BitOperations.Log2((uint)leaves) * HashSize;
        HashSet<int> seen = [];
        List<NodeResult> nodes = new(evidence.Proofs.Count);
        foreach (NodeProof proof in evidence.Proofs)
        {
            if ((uint)proof.Position >= (uint)head.Count || !seen.Add(proof.Position) ||
                proof.Frame.Length is < 16 or > MaxFrame || proof.Siblings.Length != pathBytes)
            {
                throw new InvalidDataException("Invalid incremental checkpoint node proof.");
            }

            byte[] digest = SHA256.HashData(proof.Frame);
            int offset = 0;
            for (int slot = leaves + proof.Position; slot > 1; slot >>= 1)
            {
                ReadOnlySpan<byte> sibling = proof.Siblings.AsSpan(offset, HashSize);
                digest = (slot & 1) == 0 ? Parent(digest, sibling) : Parent(sibling, digest);
                offset += HashSize;
            }

            if (!digest.AsSpan().SequenceEqual(head.Root))
            {
                throw new InvalidDataException("Historical checkpoint authentication path changed.");
            }

            nodes.Add(DecodeNode(proof.Frame, proof.Id));
        }

        return new(head, nodes);
    }

    // Read only selected records from one SQLite snapshot. The caller must keep the
    // transaction open through any decision based on these records. This is not a
    // full-store audit or authorization against the admitted execution plan.
    // Results follow the requested position order; duplicate positions are rejected.
    internal static IReadOnlyList<NodeResult> ReadNodes(SqliteConnection database, SqliteTransaction transaction,
        string scope, Revision expected, IReadOnlyList<int> positions) =>
        ReadSelection(database, transaction, scope, expected, positions, null, out _);

    private static List<NodeResult> ReadSelection(SqliteConnection database, SqliteTransaction transaction,
        string scope, Revision expected, IReadOnlyList<int> positions, List<NodeProof>? proofs, out Head head)
    {
        head = ReadHead(database, transaction, scope) ??
               throw new InvalidOperationException("native_checkpoint_missing");
        if (head.Identity != expected)
        {
            throw new InvalidDataException("Incremental checkpoint revision changed.");
        }

        if (positions.Count > head.Count)
        {
            throw new InvalidDataException("Invalid incremental checkpoint selection size.");
        }

        int leaves = LeafCount(head.Count);
        HashSet<int> seen = [];
        List<NodeResult> results = new(positions.Count);
        using SqliteCommand node = Command(database, transaction, scope, """
                                                                         SELECT node_id,frame FROM incremental_checkpoint_nodes WHERE scope=$scope AND position=$position;
                                                                         """);
        _ = node.Parameters.Add("$position", SqliteType.Integer);
        node.Prepare();
        using SqliteCommand hash = Command(database, transaction, scope, """
                                                                         SELECT digest FROM incremental_checkpoint_hashes WHERE scope=$scope AND slot=$slot;
                                                                         """);
        _ = hash.Parameters.Add("$slot", SqliteType.Integer);
        hash.Prepare();
        foreach (int position in positions)
        {
            if ((uint)position >= (uint)head.Count || !seen.Add(position))
            {
                throw new InvalidDataException("Invalid incremental checkpoint selection position.");
            }

            node.Parameters["$position"].Value = position;
            string id;
            byte[] frame;
            using (SqliteDataReader row = node.ExecuteReader())
            {
                if (!row.Read())
                {
                    throw new InvalidDataException("Missing incremental checkpoint node.");
                }

                id = row.GetString(0);
                frame = (byte[])row.GetValue(1);
            }

            if (frame.Length is < 16 or > MaxFrame)
            {
                throw new InvalidDataException("Invalid incremental checkpoint node frame size.");
            }

            int leaf = leaves + position;
            byte[] digest = SHA256.HashData(frame);
            if (!digest.AsSpan().SequenceEqual(ReadHash(hash, leaf)))
            {
                throw new InvalidDataException("Incremental checkpoint node failed leaf verification.");
            }

            byte[]? siblings = proofs is null ? null : new byte[BitOperations.Log2((uint)leaves) * HashSize];
            int offset = 0;
            for (int slot = leaf; slot > 1; slot >>= 1)
            {
                byte[] sibling = ReadHash(hash, slot ^ 1);
                if (siblings is not null)
                {
                    sibling.CopyTo(siblings, offset);
                    offset += HashSize;
                }

                digest = (slot & 1) == 0 ? Parent(digest, sibling) : Parent(sibling, digest);
            }

            if (!digest.AsSpan().SequenceEqual(head.Root))
            {
                throw new InvalidDataException("Incremental checkpoint authentication path changed.");
            }

            results.Add(DecodeNode(frame, id));
            if (proofs is not null && siblings is not null)
            {
                proofs.Add(new(position, id, frame, siblings));
            }
        }

        return results;
    }

    private static NodeResult DecodeNode(byte[] frame, string id)
    {
        NodeResult result = NativeExecutionReportCodec.DecodeCheckpointNode(frame);
        return result.Id != id
            ? throw new InvalidDataException("Incremental checkpoint node identity changed.")
            : result;
    }

    internal static NativeExecutionCheckpoint Read(SqliteConnection database, SqliteTransaction transaction,
        string scope)
    {
        Head head = ReadHead(database, transaction, scope) ??
                    throw new InvalidOperationException("native_checkpoint_missing");
        int leaves = LeafCount(head.Count);
        byte[][] tree = NewTree(leaves);
        List<NodeResult> nodes = new(head.Count);
        HashSet<string> ids = new(StringComparer.Ordinal);
        using SqliteCommand query = Command(database, transaction, scope, """
                                                                          SELECT position,node_id,frame FROM incremental_checkpoint_nodes WHERE scope=$scope ORDER BY position;
                                                                          """);
        using SqliteDataReader row = query.ExecuteReader();
        while (row.Read())
        {
            int position = row.GetInt32(0);
            if (position != nodes.Count || position >= head.Count)
            {
                throw new InvalidDataException("Incremental checkpoint node sequence changed.");
            }

            byte[] frame = (byte[])row.GetValue(2);
            if (frame.Length is < 16 or > MaxFrame)
            {
                throw new InvalidDataException("Invalid incremental checkpoint node frame size.");
            }

            NodeResult node = NativeExecutionReportCodec.DecodeCheckpointNode(frame);
            if (node.Id != row.GetString(1) || !ids.Add(node.Id))
            {
                throw new InvalidDataException("Incremental checkpoint node identity changed.");
            }

            nodes.Add(node);
            tree[leaves + position] = SHA256.HashData(frame);
        }

        BuildParents(tree, leaves);
        if (nodes.Count != head.Count || !tree[1].AsSpan().SequenceEqual(head.Root))
        {
            throw new InvalidDataException("Incremental checkpoint records failed root verification.");
        }

        head.Header.Report.Nodes = nodes;
        return head.Header;
    }

    // A null dirty set is a full boundary commit (initialization, recovery,
    // reconciliation or finalization). Non-null sets are serial scheduler deltas.
    // Never infer dirtiness from the report or silently initialize from a delta.
    internal static void Write(SqliteConnection database, SqliteTransaction transaction, string scope,
        NativeExecutionCheckpoint state, Head? previous, IEnumerable<int>? dirty) =>
        _ = WriteRevision(database, transaction, scope, state, previous, dirty);

    // The returned identity belongs to the write in the caller's transaction.
    // It becomes durable only when that transaction successfully commits.
    internal static Revision WriteRevision(SqliteConnection database, SqliteTransaction transaction, string scope,
        NativeExecutionCheckpoint state, Head? previous, IEnumerable<int>? dirty)
    {
        int count = state.Report.Nodes.Count;
        if (state.OperationId != scope || count > MaxNodes ||
            state.Generation != checked((previous?.Header.Generation ?? 0) + 1) ||
            (previous is not null && count != previous.Count) || (dirty is not null && previous is null))
        {
            throw new InvalidDataException("Incremental checkpoint generation or shape changed.");
        }

        if (previous is not null && (state.EventCursor < previous.Header.EventCursor || (previous.Header with
        {
            Generation = state.Generation,
            EventCursor = state.EventCursor,
            Report = state.Report
        }) != state ||
                                     previous.Header.Report.ManifestHash != state.Report.ManifestHash ||
                                     previous.Header.Report.SourceSnapshotId != state.Report.SourceSnapshotId ||
                                     previous.Header.Report.Workflow != state.Report.Workflow))
        {
            throw new InvalidDataException("Incremental checkpoint admission binding changed.");
        }

        if (dirty is null)
        {
            VerifyFullShape(database, transaction, scope, state.Report, previous is not null);
        }

        int leaves = LeafCount(count);
        byte[] root = dirty is null
            ? WriteFull(database, transaction, scope, state.Report, leaves)
            : WriteDirty(database, transaction, scope, state.Report, leaves, previous!.Root, dirty);
        byte[] header = NativeExecutionReportCodec.EncodeCheckpoint(state, includeNodes: false);
        using SqliteCommand write = Command(database, transaction, scope, """
                                                                          INSERT INTO incremental_checkpoint_heads(scope,generation,node_count,header,root,binding)
                                                                          VALUES($scope,$generation,$count,$header,$root,$binding)
                                                                          ON CONFLICT(scope) DO UPDATE SET generation=excluded.generation,node_count=excluded.node_count,
                                                                              header=excluded.header,root=excluded.root,binding=excluded.binding;
                                                                          """);
        _ = write.Parameters.AddWithValue("$generation", state.Generation);
        _ = write.Parameters.AddWithValue("$count", count);
        _ = write.Parameters.AddWithValue("$header", header);
        _ = write.Parameters.AddWithValue("$root", root);
        byte[] binding = Binding(header, root, count);
        _ = write.Parameters.AddWithValue("$binding", binding);
        _ = write.ExecuteNonQuery();
        return new(state.Generation, state.EventCursor, Convert.ToHexStringLower(root),
            Convert.ToHexStringLower(binding));
    }

    private static void VerifyFullShape(SqliteConnection database, SqliteTransaction transaction, string scope,
        WorkflowReport report, bool exists)
    {
        using SqliteCommand query = Command(database, transaction, scope, """
                                                                          SELECT position,node_id FROM incremental_checkpoint_nodes WHERE scope=$scope ORDER BY position;
                                                                          """);
        using SqliteDataReader row = query.ExecuteReader();
        int index = 0;
        while (row.Read())
        {
            if (!exists || index >= report.Nodes.Count || row.GetInt32(0) != index ||
                row.GetString(1) != report.Nodes[index].Id)
            {
                throw new InvalidDataException("Incremental checkpoint graph identity changed.");
            }

            index++;
        }

        if (exists && index != report.Nodes.Count)
        {
            throw new InvalidDataException("Incremental checkpoint graph is incomplete.");
        }
    }

    private static byte[] WriteFull(SqliteConnection database, SqliteTransaction transaction, string scope,
        WorkflowReport report, int leaves)
    {
        using SqliteCommand clear = Command(database, transaction, scope, """
                                                                          DELETE FROM incremental_checkpoint_nodes WHERE scope=$scope;
                                                                          DELETE FROM incremental_checkpoint_hashes WHERE scope=$scope;
                                                                          """);
        _ = clear.ExecuteNonQuery();
        byte[][] tree = NewTree(leaves);
        using SqliteCommand node = Command(database, transaction, scope, """
                                                                         INSERT INTO incremental_checkpoint_nodes(scope,position,node_id,frame) VALUES($scope,$position,$id,$frame);
                                                                         """);
        SqliteParameter position = node.Parameters.Add("$position", SqliteType.Integer);
        SqliteParameter id = node.Parameters.Add("$id", SqliteType.Text);
        SqliteParameter frame = node.Parameters.Add("$frame", SqliteType.Blob);
        node.Prepare();
        for (int i = 0; i < report.Nodes.Count; i++)
        {
            NodeResult result = report.Nodes[i];
            byte[] bytes = NativeExecutionReportCodec.EncodeCheckpointNode(result);
            position.Value = i;
            id.Value = result.Id;
            frame.Value = bytes;
            _ = node.ExecuteNonQuery();
            tree[leaves + i] = SHA256.HashData(bytes);
        }

        BuildParents(tree, leaves);
        using SqliteCommand hash = HashWriter(database, transaction, scope);
        for (int slot = 1; slot < tree.Length; slot++)
        {
            WriteHash(hash, slot, tree[slot]);
        }

        return tree[1];
    }

    private static byte[] WriteDirty(SqliteConnection database, SqliteTransaction transaction, string scope,
        WorkflowReport report, int leaves, byte[] previousRoot, IEnumerable<int> dirty)
    {
        using SqliteCommand read = Command(database, transaction, scope, """
                                                                         SELECT digest FROM incremental_checkpoint_hashes WHERE scope=$scope AND slot=$slot;
                                                                         """);
        _ = read.Parameters.Add("$slot", SqliteType.Integer);
        read.Prepare();
        using SqliteCommand hash = HashWriter(database, transaction, scope);
        using SqliteCommand priorNode = Command(database, transaction, scope, """
                                                                              SELECT frame FROM incremental_checkpoint_nodes WHERE scope=$scope AND position=$position AND node_id=$id;
                                                                              """);
        _ = priorNode.Parameters.Add("$position", SqliteType.Integer);
        _ = priorNode.Parameters.Add("$id", SqliteType.Text);
        priorNode.Prepare();
        using SqliteCommand node = Command(database, transaction, scope, """
                                                                         UPDATE incremental_checkpoint_nodes SET frame=$frame WHERE scope=$scope AND position=$position AND node_id=$id;
                                                                         """);
        _ = node.Parameters.Add("$position", SqliteType.Integer);
        _ = node.Parameters.Add("$id", SqliteType.Text);
        _ = node.Parameters.Add("$frame", SqliteType.Blob);
        node.Prepare();
        byte[] root = previousRoot;
        foreach (int index in dirty.Distinct())
        {
            if ((uint)index >= (uint)report.Nodes.Count)
            {
                throw new InvalidDataException("Invalid incremental checkpoint dirty index.");
            }

            // Validate the old authentication path before replacing its leaf.
            // Every update observes the root resulting from previous updates in
            // this same transaction. A missing or corrupt sibling fails closed.
            int leaf = leaves + index;
            byte[] old = ReadHash(read, leaf);
            NodeResult result = report.Nodes[index];
            priorNode.Parameters["$position"].Value = index;
            priorNode.Parameters["$id"].Value = result.Id;
            if (priorNode.ExecuteScalar() is not byte[] oldFrame || oldFrame.Length is < 16 or > MaxFrame ||
                !SHA256.HashData(oldFrame).AsSpan().SequenceEqual(old))
            {
                throw new InvalidDataException("Incremental checkpoint previous node failed verification.");
            }

            byte[] frame = NativeExecutionReportCodec.EncodeCheckpointNode(result);
            byte[] next = SHA256.HashData(frame);
            WriteHash(hash, leaf, next);
            for (int slot = leaf; slot > 1; slot >>= 1)
            {
                byte[] sibling = ReadHash(read, slot ^ 1);
                bool left = (slot & 1) == 0;
                old = left ? Parent(old, sibling) : Parent(sibling, old);
                next = left ? Parent(next, sibling) : Parent(sibling, next);
                WriteHash(hash, slot >> 1, next);
            }

            if (!old.AsSpan().SequenceEqual(root))
            {
                throw new InvalidDataException("Incremental checkpoint authentication path changed.");
            }

            node.Parameters["$position"].Value = index;
            node.Parameters["$id"].Value = result.Id;
            node.Parameters["$frame"].Value = frame;
            if (node.ExecuteNonQuery() != 1)
            {
                throw new InvalidDataException("Incremental checkpoint node identity changed.");
            }

            root = next;
        }

        return root;
    }

    private static int LeafCount(int count)
    {
        int leaves = 1;
        while (leaves < count)
        {
            leaves <<= 1;
        }

        return leaves;
    }

    private static byte[][] NewTree(int leaves)
    {
        byte[][] tree = new byte[leaves * 2][];
        Array.Fill(tree, EmptyLeaf, leaves, leaves);
        return tree;
    }

    private static void BuildParents(byte[][] tree, int leaves)
    {
        for (int slot = leaves - 1; slot > 0; slot--)
        {
            tree[slot] = Parent(tree[slot * 2], tree[(slot * 2) + 1]);
        }
    }

    private static byte[] Parent(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        Span<byte> data = stackalloc byte[1 + (HashSize * 2)];
        data[0] = 1;
        left.CopyTo(data[1..]);
        right.CopyTo(data[(1 + HashSize)..]);
        return SHA256.HashData(data);
    }

    private static byte[] Binding(ReadOnlySpan<byte> header, ReadOnlySpan<byte> root, int count)
    {
        Span<byte> data = stackalloc byte[1 + (HashSize * 2) + sizeof(int)];
        data[0] = 2;
        _ = SHA256.HashData(header, data[1..(1 + HashSize)]);
        root.CopyTo(data[(1 + HashSize)..]);
        BinaryPrimitives.WriteInt32LittleEndian(data[(1 + (HashSize * 2))..], count);
        return SHA256.HashData(data);
    }

    [SuppressMessage("Security", "CA2100",
        Justification = "Only fixed SQL statements are passed to this helper; scope and record values are parameters.")]
    private static SqliteCommand Command(SqliteConnection database, SqliteTransaction transaction, string scope,
        string text)
    {
        SqliteCommand command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = text;
        _ = command.Parameters.AddWithValue("$scope", scope);
        return command;
    }

    private static SqliteCommand HashWriter(SqliteConnection database, SqliteTransaction transaction, string scope)
    {
        SqliteCommand command = Command(database, transaction, scope, """
                                                                      INSERT INTO incremental_checkpoint_hashes(scope,slot,digest) VALUES($scope,$slot,$digest)
                                                                      ON CONFLICT(scope,slot) DO UPDATE SET digest=excluded.digest;
                                                                      """);
        _ = command.Parameters.Add("$slot", SqliteType.Integer);
        _ = command.Parameters.Add("$digest", SqliteType.Blob);
        command.Prepare();
        return command;
    }

    private static byte[] ReadHash(SqliteCommand read, int slot)
    {
        read.Parameters["$slot"].Value = slot;
        return read.ExecuteScalar() is byte[] digest && digest.Length == HashSize
            ? digest
            : throw new InvalidDataException("Missing incremental checkpoint authentication path.");
    }

    private static void WriteHash(SqliteCommand write, int slot, byte[] digest)
    {
        write.Parameters["$slot"].Value = slot;
        write.Parameters["$digest"].Value = digest;
        _ = write.ExecuteNonQuery();
    }
}