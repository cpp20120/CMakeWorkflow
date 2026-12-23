using CMakeWorkflow.Core;
using CMakeWorkflow.Core.Authority;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Execution.Persistence;
using CMakeWorkflow.Host.Execution;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// No Host, network, or CMake needed: exercises the actual cross-platform
// descriptor-relative artifact opener, including held-handle path replacement.
namespace CMakeWorkflow.Host.Tests.Transport;

internal static class ArtifactPathBoundaryTests
{
    private static void Check(bool condition, string why)
    {
        if (!condition)
        {
            throw new System.Diagnostics.UnreachableException(why);
        }
    }

    internal static async Task RunAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "cmwf-artifact-path-" + Guid.NewGuid().ToString("N"));
        string directory = Path.Combine(root, "results", "logs");
        string outside = Path.Combine(root, "private");
        _ = Directory.CreateDirectory(directory);
        _ = Directory.CreateDirectory(outside);
        string expected = Path.Combine(directory, "effect.stdout");
        string privateFile = Path.Combine(outside, "private.txt");
        await File.WriteAllTextAsync(expected, "authorized-result", Encoding.UTF8);
        await File.WriteAllTextAsync(privateFile, "never-read-this", Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(outside, "effect.stdout"), "private-parent-redirect", Encoding.UTF8);
        try
        {
            await using (FileStream stream = OperationArtifactFile.OpenRead(root, expected))
            using (StreamReader reader = new(stream, Encoding.UTF8))
            {
                Check(!OperatingSystem.IsWindows() || stream.IsAsync, "Windows artifact handle lacks overlapped I/O.");
                Check(await reader.ReadToEndAsync() == "authorized-result", "Ordinary artifact read failed.");
            }

            VerifyWorkspaceAccess(root);
            byte[] manifest = Encoding.UTF8.GetBytes("verified manifest bytes");
            string digest = Convert.ToHexStringLower(SHA256.HashData(manifest));
            const string manifestName = "manifest.json";
            await OperationArtifactFile.PublishManifestAsync(root, directory, manifestName, manifest, digest,
                CancellationToken.None);
            Check((await File.ReadAllBytesAsync(Path.Combine(directory, manifestName))).SequenceEqual(manifest),
                "Ordinary descriptor-relative manifest publication failed.");
            await VerifyGeneratedDiagnosticCheckpointAsync(root, directory);

            // A path outside the anchored workspace is rejected before opening.
            string external = Path.Combine(Path.GetDirectoryName(root)!, "sibling.txt");
            try
            {
                using FileStream forbidden = OperationArtifactFile.OpenRead(root, external);
                throw new System.Diagnostics.UnreachableException("Outside workspace path accepted.");
            }
            catch (ApplicationRefusal error) when (error.Code == "path_not_allowed")
            {
            }

            // On Windows only the capability probe may be skipped. Once links
            // can be created, all rejection assertions are mandatory.
            bool linksSupported = true;
            if (OperatingSystem.IsWindows())
            {
                string probe = Path.Combine(root, "symlink-probe");
                const int privilegeNotHeld = unchecked((int)0x80070522);
                const int notSupported = unchecked((int)0x80070032);
                try
                {
                    _ = File.CreateSymbolicLink(probe, privateFile);
                }
                catch (UnauthorizedAccessException)
                {
                    linksSupported = false;
                }
                catch (PlatformNotSupportedException)
                {
                    linksSupported = false;
                }
                catch (IOException error) when (error.HResult is privilegeNotHeld or notSupported)
                {
                    linksSupported = false;
                }
                finally
                {
                    if (File.Exists(probe))
                    {
                        File.Delete(probe);
                    }
                }
            }

            if (linksSupported)
            {
                AssertLinks(root, directory, outside, expected, privateFile);
                await AssertManifestRedirectRejectedAsync(root, outside, manifest, digest);
            }
            else
            {
                Console.WriteLine("Windows symlink capability unavailable; regular-file path test passed.");
            }

            Console.WriteLine("PASS artifact path boundary: regular file, workspace isolation and no-follow handles");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task VerifyGeneratedDiagnosticCheckpointAsync(string root, string output)
    {
        string digest = new('a', 64);
        DateTimeOffset instant = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        // Synthetic structured evidence; this exercises publication and persistence,
        // not actual profiler execution or platform event delivery.
        WorkflowProfileEvidence profile = new("capture", "perf", "cpu", "succeeded", 0, instant, instant,
            "fixture", digest, "fixture.trace", digest, null, null, null, null, null, "fixture", "fixture",
            "fixture", "fixture", ["cpu"], ["trace"], null, null, null, null, 0, 0);
        ProcessArtifactEvidence artifact = await DotNetDiagnosticArtifacts.CollectNativeAsync(
            new(1, profile, null, "fixture"), new WorkspaceReadPaths(root), output, "effect.stdout",
            CancellationToken.None);
        Check(artifact.Name == "dotnet.diagnostics.native" &&
              artifact.Leaf == "process-artifact-effect.native-profile.json",
            "Generated diagnostic summary has an invalid artifact identity.");
        await using FileStream stream = OperationArtifactFile.OpenRead(root, Path.Combine(output, artifact.Leaf));
        Check(stream.Length == artifact.Length &&
              Convert.ToHexStringLower(await SHA256.HashDataAsync(stream)) == artifact.Sha256,
            "Generated diagnostic summary evidence does not bind the published bytes.");

        ProcessNodeReport node = new()
        {
            Id = "effect",
            Status = "succeeded",
            ExitCode = 0,
            StartedAt = instant,
            FinishedAt = instant,
            Stdout = "effect.stdout",
            Stderr = "effect.stderr",
            Artifacts = [artifact]
        };
        ProcessOperationReport report = new()
        {
            SnapshotSha256 = digest,
            Status = "succeeded",
            FinishedAt = instant,
            Nodes = [node]
        };
        ProcessCheckpointBinding binding = new(Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("N"), digest,
            output);
        NativeProcessCheckpoint checkpoint = new(binding, 1, 1, report);
        ProcessOperationReport native =
            NativeProcessCheckpointCodec.Decode(NativeProcessCheckpointCodec.Encode(checkpoint)).Report;
        ProcessOperationReport json = ProcessCheckpointEvidenceCodec.Parse(
            JsonSerializer.SerializeToUtf8Bytes(report, ProcessWorkflowJson.Default.ProcessOperationReport));
        Check(native.Nodes.Single().Artifacts.Single() == artifact && json.Nodes.Single().Artifacts.Single() == artifact,
            "Diagnostic artifact evidence changed during checkpoint roundtrip.");

        node.Artifacts = [artifact with { Leaf = "effect.native-profile.json" }];
        try
        {
            _ = NativeProcessCheckpointCodec.Decode(NativeProcessCheckpointCodec.Encode(checkpoint));
            throw new System.Diagnostics.UnreachableException("Checkpoint accepted a diagnostic leaf outside its namespace.");
        }
        catch (InvalidDataException error) when (error.Message == "Invalid process artifact evidence.")
        {
        }

        Console.WriteLine("PASS generated diagnostic artifact checkpoint identity and byte evidence");
    }

    private static async Task AssertManifestRedirectRejectedAsync(string root, string outside, byte[] manifest,
        string digest)
    {
        string redirect = Path.Combine(root, "manifest-redirect");
        _ = Directory.CreateSymbolicLink(redirect, outside);
        const string fileName = "redirected-manifest.json";
        try
        {
            try
            {
                await OperationArtifactFile.PublishManifestAsync(root, redirect, fileName, manifest, digest,
                    CancellationToken.None);
                throw new System.Diagnostics.UnreachableException("Manifest publication followed a directory symlink.");
            }
            catch (ApplicationRefusal error) when (error.Code == "path_not_allowed")
            {
            }
            catch (IOException)
            {
                // Native no-follow open can report a platform-specific error.
            }

            Check(!File.Exists(Path.Combine(outside, fileName)), "Manifest publication wrote through a symlink.");
            Check(!Directory.EnumerateFiles(root, ".cmwf-manifest-*.tmp").Any(),
                "Rejected manifest publication leaked a staged file.");
        }
        finally
        {
            Directory.Delete(redirect);
        }
    }

    private static void VerifyWorkspaceAccess(string root)
    {
        Type[] coreTypes =
        [
            typeof(WorkspaceReadPaths), typeof(WorkspaceDeploymentLease),
            typeof(OperationArtifactFile), typeof(ApplicationRefusal), typeof(IWorkspaceAdministration)
        ];
        foreach (Type type in coreTypes)
        {
            Check(type.Assembly.GetName().Name == "CMakeWorkflow.Core",
                "Workspace access must be owned by Core: " + type.Name);
        }

        Check(typeof(WorkflowLedgerPath).Assembly.GetName().Name == "CMakeWorkflow.Execution.Persistence",
            "Execution ledger layout must be owned by Execution.Persistence.");
        foreach (System.Reflection.Assembly assembly in new[]
                     { typeof(WorkspaceReadPaths).Assembly, typeof(WorkflowLedgerPath).Assembly })
        {
            Check(!assembly.GetReferencedAssemblies().Any(static reference => reference.Name is
                    "CMakeWorkflow.Host" or "CMakeWorkflow.CMake" or "CMakeWorkflow.Workspace.Administration"
                    or "StreamJsonRpc"),
                "Workspace access and ledger layout must not depend on transport or executors.");
        }

        string workspace = DirectoryIdentity.CanonicalExistingDirectory(root);
        WorkspaceReadPaths paths = new(workspace);
        string metadata = Path.Combine(workspace, ".cmakeworkflow");
        string legacy = Path.Combine(metadata, "operations.sqlite");
        Check(WorkflowLedgerPath.Resolve(workspace) == legacy && !Directory.Exists(metadata),
            "Read-only ledger layout observation created storage.");
        Check(
            paths.Contains(legacy) &&
            !paths.Contains(Path.Combine(Path.GetDirectoryName(workspace)!, "outside.sqlite")),
            "Workspace containment changed.");
        try
        {
            _ = paths.Database(legacy);
            throw new System.Diagnostics.UnreachableException("Missing database was accepted.");
        }
        catch (ApplicationRefusal error) when (error.Code == "not_found")
        {
        }

        using (FileStream lease = WorkspaceDeploymentLease.Open(workspace, exclusive: true))
        {
            Check(lease.CanWrite && File.Exists(Path.Combine(workspace, WorkspaceDeploymentLease.RelativePath)),
                "Deployment lease layout changed.");
            WorkflowLedgerPath.FenceFresh(workspace);
            string native = Path.Combine(legacy, "execution-v2.sqlite");
            Check(Directory.Exists(legacy) && WorkflowLedgerPath.Resolve(workspace) == native &&
                  WorkflowLedgerPath.IsBinary(workspace, native), "Binary ledger reservation changed.");
        }

        string legacyWorkspace = Path.Combine(workspace, "legacy-workspace");
        string existingLedger = WorkflowLedgerPath.Resolve(legacyWorkspace);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(existingLedger)!);
        byte[] existingBytes = [0x10, 0x20, 0x30];
        File.WriteAllBytes(existingLedger, existingBytes);
        using (FileStream legacyLease = WorkspaceDeploymentLease.Open(legacyWorkspace, exclusive: true))
        {
            Check(legacyLease.CanWrite, "Legacy deployment lease was not writable.");
            WorkflowLedgerPath.FenceFresh(legacyWorkspace);
            try
            {
                WorkflowLedgerPath.Fence(legacyWorkspace);
                throw new System.Diagnostics.UnreachableException("Native reservation replaced a legacy database.");
            }
            catch (InvalidOperationException error) when (error.Message ==
                                                          "binary_workspace_requires_fresh_operation_ledger")
            {
            }
        }

        Check(
            WorkflowLedgerPath.Resolve(legacyWorkspace) == existingLedger &&
            File.ReadAllBytes(existingLedger).SequenceEqual(existingBytes),
            "Existing legacy database changed during reservation.");

        string checkpoint = DeploymentStorageLease.Checkpoint(workspace);
        try
        {
            File.WriteAllText(checkpoint, "pending restore");
            try
            {
                using FileStream forbidden = WorkspaceDeploymentLease.Open(workspace, exclusive: false);
                throw new System.Diagnostics.UnreachableException("Pending restore admitted an ordinary lease.");
            }
            catch (InvalidOperationException)
            {
            }

            using FileStream restoring = WorkspaceDeploymentLease.Open(workspace, exclusive: true, restoring: true);
            Check(restoring.CanWrite, "Explicit restore could not acquire its lease.");
        }
        finally
        {
            File.Delete(checkpoint);
        }

        Console.WriteLine("Workspace access, authority port and ledger layout assembly boundaries passed.");
    }

    private static void AssertLinks(string root, string directory, string outside,
        string expected, string privateFile)
    {
        string backup = expected + ".original";
        File.Move(expected, backup);
        try
        {
            _ = File.CreateSymbolicLink(expected, privateFile);
            Reject(root, expected);
        }
        finally
        {
            File.Delete(expected);
            File.Move(backup, expected);
        }

        // Unix permits rename of an open directory. Windows can deny the rename
        // while a descendant file is held, even when the leaf shares deletion.
        // Check the pinned handle in both cases; if Windows blocks the rename,
        // test the redirect immediately after the handle has been released.
        string moved = directory + ".moved";
        bool movedWhileHeld = false;
        try
        {
            using FileStream held = OperationArtifactFile.OpenRead(root, expected);
            try
            {
                Directory.Move(directory, moved);
                movedWhileHeld = true;
            }
            catch (IOException error) when (OperatingSystem.IsWindows() &&
                                            (error.HResult == unchecked((int)0x80070005) ||
                                             error.HResult == unchecked((int)0x80070020) ||
                                             error.HResult == unchecked((int)0x80070021)))
            {
                // Access denied / sharing or lock violation: this is a Windows
                // filesystem constraint, not a failure of no-follow opening.
            }

            if (movedWhileHeld)
            {
                _ = Directory.CreateSymbolicLink(directory, outside);
                Reject(root, expected);
            }

            using StreamReader reader = new(held, Encoding.UTF8, leaveOpen: true);
            Check(reader.ReadToEnd() == "authorized-result", "Pinned file handle was redirected.");
        }
        finally
        {
            // A successful rename may still leave the reverse rename blocked
            // until the held leaf is closed (Windows).
            if (movedWhileHeld)
            {
                RestoreDirectory(directory, moved);
            }
        }

        if (!movedWhileHeld)
        {
            // Still exercise the redirected-parent rejection on Windows, but
            // don't require a rename that the OS forbids with an open child.
            Directory.Move(directory, moved);
            try
            {
                _ = Directory.CreateSymbolicLink(directory, outside);
                Reject(root, expected);
            }
            finally
            {
                RestoreDirectory(directory, moved);
            }
        }
    }

    private static void RestoreDirectory(string directory, string moved)
    {
        if (Directory.Exists(directory) || File.Exists(directory))
        {
            Directory.Delete(directory);
        }

        Directory.Move(moved, directory);
    }

    private static void Reject(string root, string path)
    {
        try
        {
            using FileStream stream = OperationArtifactFile.OpenRead(root, path);
            throw new System.Diagnostics.UnreachableException("Symlink/junction artifact was opened.");
        }
        catch (ApplicationRefusal error) when (error.Code == "path_not_allowed")
        {
        }
        catch (IOException)
        {
            /* OS no-follow open can return ELOOP/NTSTATUS. */
        }
    }
}
