namespace CMakeWorkflow.Core.Persistence;

// A single pass under the physical namespace lease. Never retain this cache
// across lease lifetimes: each new collection must verify its current evidence.
internal sealed class CasBlobVerification(ArtifactStoreFiles files)
{
    private readonly Dictionary<string, long> verified = new(StringComparer.Ordinal);

    internal async Task VerifyAsync(string digest, long size, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (verified.TryGetValue(digest, out long previous))
        {
            if (previous != size)
            {
                throw new InvalidDataException($"CAS integrity verification failed for SHA-256 {digest}.");
            }

            return;
        }

        string path = files.Blob(digest);
        ArtifactStoreFiles.RequireUnredirected(path);
        await ArtifactStoreFiles.VerifyAsync(path, digest, size, ct);
        verified.Add(digest, size);
    }
}
