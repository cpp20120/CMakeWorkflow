using System.Security.Cryptography;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Host.Workflows;

namespace CMakeWorkflow.Host.Tests.Durability;

internal static class DurableArtifactVerificationTests
{
    internal static async Task RunAsync()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-artifact-verification-");
        try
        {
            string root = DirectoryIdentity.CanonicalExistingDirectory(temp.FullName);
            WorkspaceReadPaths paths = new(root);
            string artifact = Path.Combine(root, "verified.out");
            byte[] expected = [1, 2, 3];
            string digest = Convert.ToHexString(SHA256.HashData(expected));
            await File.WriteAllBytesAsync(artifact, expected);

            foreach (int count in new[] { 511, 512, 513, 8192 })
            {
                await VerifyRequiredArtifactAfterLogCandidatesAsync(paths, root, artifact, digest, count);
            }

            NativeExecutionReport report = CreateReport(root, artifact, digest, 513);
            byte[] corrupted = [1, 2, 4];
            await File.WriteAllBytesAsync(artifact, corrupted);
            await RefuseAsync<InvalidDataException>(() =>
                OperationArtifactReader.VerifyTerminalArtifactsAsync(paths, report, CancellationToken.None));
            File.Delete(artifact);
            await RefuseAsync<FileNotFoundException>(() =>
                OperationArtifactReader.VerifyTerminalArtifactsAsync(paths, report, CancellationToken.None));
            Console.WriteLine("PASS RequiredTerminalArtifactRejectsCorruptOrMissingContentAsync");

            using CancellationTokenSource canceled = new();
            await canceled.CancelAsync();
            await RefuseAsync<OperationCanceledException>(() =>
                OperationArtifactReader.VerifyTerminalArtifactsAsync(paths, report, canceled.Token));
            Console.WriteLine("PASS VerificationCancellationPrecedesFileAccessAsync");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static async Task VerifyRequiredArtifactAfterLogCandidatesAsync(
        WorkspaceReadPaths paths, string root, string artifact, string digest, int count)
    {
        await OperationArtifactReader.VerifyTerminalArtifactsAsync(paths,
            CreateReport(root, artifact, digest, count), CancellationToken.None);
        Console.WriteLine($"PASS {nameof(VerifyRequiredArtifactAfterLogCandidatesAsync)} ({count} candidates)");
    }

    private static NativeExecutionReport CreateReport(string root, string artifact, string digest, int candidateCount)
    {
        WorkflowReport report = new();
        for (int i = 0; i < candidateCount - 1; i++)
        {
            report.Nodes.Add(new() { Id = FormattableString.Invariant($"node-{i}"), Stdout = "optional.log" });
        }
        NodeResult node = new() { Id = "producer" };
        node.DeclaredArtifacts.Add(new("result", artifact, digest, "output"));
        report.Nodes.Add(node);
        return new("", "", "", "", "", "", root, 0, report);
    }

    private static async Task RefuseAsync<T>(Func<Task> operation) where T : Exception
    {
        try
        {
            await operation();
        }
        catch (T)
        {
            return;
        }

        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
