using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using CMakeWorkflow.Node.ProjectModel;
using CMakeWorkflow.Node.Tooling;
using CMakeWorkflow.Tooling.Provisioning;
using CMakeWorkflow.Tooling.Tools;
using static CMakeWorkflow.Tooling.Tests.NodeFoundationTests;

namespace CMakeWorkflow.Tooling.Tests;

internal static class NodeProvisioningFaultTests
{
    internal static async Task RunAsync(CancellationToken cancellationToken)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-node-provisioning-");
        try
        {
            string root = ProvisioningResources.NormalizeDirectory(temp.FullName);
            await VerifyInstallRecoveryAsync(root, cancellationToken);
            await VerifyInvalidArchivesAsync(root, cancellationToken);
            await VerifyStagedInterruptionAsync(root, cancellationToken);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static async Task VerifyInstallRecoveryAsync(string root, CancellationToken cancellationToken)
    {
        RuntimeFixture fixture = await RuntimeFixture.CreateAsync(root, "good", cancellationToken);
        string store = Path.Combine(root, "tool-store");
        using FixtureDownload downloads = new(fixture.Bytes, interruptFirst: true);
        using HttpClient client = new(downloads);
        NodeToolchainService service = fixture.Service(store, client);
        NodeToolchainRequirements requirements = Requirements();
        NodeToolchainResolution plan = await service.ResolveAsync(requirements, null, cancellationToken);
        string selection = plan.SelectionSha256 ?? throw new UnreachableException(string.Join(", ", plan.Diagnostics));
        NodeFoundationTests.Check(!plan.OfflineAvailable &&
                                  plan.PackageManager?.Flavor == NodeManagerFlavor.BundledNpm &&
                                  downloads.Requests == 0 &&
                                  !Directory.Exists(store), "Resolving the catalog must not install or download.");

        string stale = Path.Combine(store, "staging", fixture.Distribution.Distribution.Sha256);
        _ = Directory.CreateDirectory(stale);
        await File.WriteAllTextAsync(Path.Combine(stale, "interrupted"), "prior interrupted operation",
            cancellationToken);
        using CancellationTokenSource canceled = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<NodeToolchainInstallation> interrupted =
            service.ProvisionAsync(requirements, selection, null, canceled.Token);
        await downloads.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
        await canceled.CancelAsync();
        await RejectAsync<OperationCanceledException>(() => interrupted);
        NodeFoundationTests.Check(
            !Directory.Exists(ManagedToolStore.Location(store, fixture.Distribution.Distribution)) &&
            !Directory.Exists(stale) && !Directory.Exists(Path.Combine(store, "manifests")),
            "Cancellation and orphaned staging may not publish a release or lock.");

        Task<NodeToolchainInstallation>
            first = service.ProvisionAsync(requirements, selection, null, cancellationToken);
        Task<NodeToolchainInstallation> second = fixture.Service(store, client)
            .ProvisionAsync(requirements, selection, null, cancellationToken);
        NodeToolchainInstallation[] installs = await Task.WhenAll(first, second);
        NodeFoundationTests.Check(installs.All(item => item.LockSha256 == selection) && downloads.Requests == 2 &&
                                  Directory.GetFiles(Path.Combine(store, "manifests"), "*.ecosystem.capnp").Length == 1,
            "Concurrent recovery must acquire once and publish one content-addressed lock.");
        string executable = installs[0].Environment.RuntimeExecutable;
        ProcessStartInfo bound = installs[0].Environment.CreateStartInfo(true, root, ["--version"]);
        string expectedPath = Path.GetDirectoryName(executable)!;
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            expectedPath += ":/usr/bin:/bin";
        }

        NodeFoundationTests.Check(bound.FileName == executable &&
                                  bound.ArgumentList.SequenceEqual([
                                      installs[0].Environment.PackageManagerEntryPoint, "--version"
                                  ]) &&
                                  bound.Environment["PATH"] == expectedPath && !bound.UseShellExecute &&
                                  !bound.Environment.ContainsKey("NODE_OPTIONS"),
            "Environment uses the exact Node.js executable, launcher and isolated PATH.");

        using FixtureDownload offline = new([]);
        using HttpClient unavailable = new(offline);
        NodeToolchainService restarted = fixture.Service(store, unavailable);
        NodeToolchainInstallation verified = await restarted.VerifyAsync(selection, cancellationToken);
        NodeToolchainResolution locked = await restarted.ResolveAsync(requirements, selection, cancellationToken);
        NodeFoundationTests.Check(
            verified.Environment.RuntimeExecutable == executable && locked.OfflineAvailable && offline.Requests == 0,
            "A restarted service verifies the typed lock and identity with zero acquisitions.");
        NodeToolchainResolution incompatible = await restarted.ResolveAsync(requirements with
        {
            Runtime = [NodeVersions.Parse("^22.0", "fixture")]
        }, selection, cancellationToken);
        NodeFoundationTests.Check(
            incompatible.SelectionSha256 is null &&
            incompatible.Diagnostics.Any(item => item.Code == "conflicting-node-toolchain-lock"),
            "A prior lock cannot override conflicting requirements.");

        File.Delete(executable);
        await RejectAsync<InvalidDataException>(() => restarted.VerifyAsync(selection, cancellationToken));
        NodeFoundationTests.Check(
            !(await restarted.ResolveAsync(requirements, selection, cancellationToken)).OfflineAvailable &&
            offline.Requests == 0,
            "Offline verification must detect missing runtime executable and refuse drift.");
        string document = Path.Combine(store, "manifests", selection + ".ecosystem.capnp");
        await File.WriteAllBytesAsync(document, [1, 2, 3], cancellationToken);
        await RejectAsync<InvalidDataException>(() => restarted.VerifyAsync(selection, cancellationToken));
    }

    private static async Task VerifyStagedInterruptionAsync(string root, CancellationToken cancellationToken)
    {
        RuntimeFixture fixture = await RuntimeFixture.CreateAsync(root, "probe", cancellationToken);
        string store = Path.Combine(root, "interrupted-probe");
        using FixtureDownload downloads = new(fixture.Bytes);
        using HttpClient client = new(downloads);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        NodeToolchainService interrupted = fixture.Service(store, client, async token =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        NodeToolchainResolution plan = await interrupted.ResolveAsync(Requirements(), null, cancellationToken);
        using CancellationTokenSource canceled = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<NodeToolchainInstallation> installation =
            interrupted.ProvisionAsync(Requirements(), plan.SelectionSha256!, null, canceled.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
        await canceled.CancelAsync();
        await RejectAsync<OperationCanceledException>(() => installation);

        ManagedToolRelease release = fixture.Distribution.Distribution;
        NodeFoundationTests.Check(!Directory.Exists(ManagedToolStore.Location(store, release)) &&
                                  !Directory.Exists(Path.Combine(store, "staging", release.Sha256)) &&
                                  !Directory.Exists(Path.Combine(store, "manifests")),
            "Cancellation after extraction leaves no published tree or lock.");
        NodeToolchainService restarted = fixture.Service(store, client);
        NodeToolchainInstallation retried =
            await restarted.ProvisionAsync(Requirements(), plan.SelectionSha256!, null, cancellationToken);
        NodeFoundationTests.Check(retried.LockSha256 == plan.SelectionSha256 && downloads.Requests == 2,
            "The same selection can recover after a staged probe interruption.");
    }

    private static async Task VerifyInvalidArchivesAsync(string root, CancellationToken cancellationToken)
    {
        RuntimeFixture fixture = await RuntimeFixture.CreateAsync(root, "bad", cancellationToken);
        await RejectPublicationAsync(fixture, [1, 2, 3], "integrity", cancellationToken);

        byte[] malformed = [4, 5, 6];
        RuntimeFixture broken = fixture with
        {
            Distribution = fixture.Distribution with
            {
                Distribution = fixture.Distribution.Distribution with
                {
                    Sha256 = Convert.ToHexStringLower(SHA256.HashData(malformed))
                }
            }
        };
        await RejectPublicationAsync(broken, malformed, "malformed-archive", cancellationToken);
        RuntimeFixture missing =
            await RuntimeFixture.CreateAsync(root, "missing", cancellationToken, executable: false);
        await RejectPublicationAsync(missing, missing.Bytes, "missing-executable", cancellationToken);

        async Task RejectPublicationAsync(RuntimeFixture candidate, byte[] bytes, string name, CancellationToken ct)
        {
            string store = Path.Combine(root, name);
            using FixtureDownload download = new(bytes);
            using HttpClient client = new(download);
            NodeToolchainService service = candidate.Service(store, client);
            NodeToolchainResolution plan = await service.ResolveAsync(Requirements(), null, ct);
            await RejectAsync<InvalidDataException>(() =>
                service.ProvisionAsync(Requirements(), plan.SelectionSha256!, null, ct));
            NodeFoundationTests.Check(download.Requests == 1 &&
                                      !Directory.Exists(ManagedToolStore.Location(store,
                                          candidate.Distribution.Distribution)) &&
                                      !Directory.Exists(Path.Combine(store, "manifests")),
                name + " may not publish an installation or lock.");
        }
    }

    private static NodeToolchainRequirements Requirements() =>
        new(NodePackageManager.Npm, "fixture", [NodeVersions.Parse("^24", "fixture")],
            [NodeVersions.Parse("11.6.2", "fixture")], []);

    private sealed record RuntimeFixture(NodeRuntimeDistribution Distribution, byte[] Bytes)
    {
        internal static async Task<RuntimeFixture> CreateAsync(string root, string name,
            CancellationToken cancellationToken, bool executable = true)
        {
            ToolchainHost host = ManagedComponentCatalog.ExecutionHost();
            string rid = ManagedComponentCatalog.Rid(host);
            bool windows = OperatingSystem.IsWindows();
            string runtimePath = windows ? "node.exe" : "bin/node";
            const string ManagerPath = "npm/npm-cli.js";
            string archive = Path.Combine(root, name + (windows ? ".zip" : ".tgz"));
            string payload = Path.Combine(root, name + "-payload");
            _ = Directory.CreateDirectory(payload);
            string[] contents = executable ? [runtimePath, ManagerPath] : [ManagerPath];

            if (windows)
            {
                await using ZipArchive zip = await ZipFile.OpenAsync(archive, ZipArchiveMode.Create, cancellationToken);
                foreach (string file in contents)
                {
                    ZipArchiveEntry entry = zip.CreateEntry("fixture/" + file);
                    await using Stream output = await entry.OpenAsync(cancellationToken);
                    await output.WriteAsync("fixture"u8.ToArray(), cancellationToken);
                }
            }
            else
            {
                await using FileStream output = File.Create(archive);
                await using GZipStream gzip = new(output, CompressionLevel.Fastest);
                await using TarWriter tar = new(gzip);
                foreach (string file in contents)
                {
                    using MemoryStream data = new("fixture"u8.ToArray());
                    PaxTarEntry entry = new(TarEntryType.RegularFile, "fixture/" + file) { DataStream = data };
                    await tar.WriteEntryAsync(entry, cancellationToken);
                }
            }

            byte[] bytes = await File.ReadAllBytesAsync(archive, cancellationToken);
            const string Url = "https://nodejs.org/dist/v24.13.0/fixture.tgz";
            ManagedToolRelease release = new("node", "24.13.0", rid, Url,
                Convert.ToHexStringLower(SHA256.HashData(bytes)), "", "fixture");
            ToolPlatform platform = new SystemToolingRuntime().Platform;
            ManagedArchiveLayout layout = new(windows ? ComponentArchive.ZipTree : ComponentArchive.TarGzip, !windows,
                new(platform, host.Architecture), [], (_, _) => Task.CompletedTask, _ => []);
            await ManagedToolStore.ExtractAsync(release, archive, payload, cancellationToken, layout);
            string tree = await ManagedToolStore.TreeHashAsync(payload, !windows, false, cancellationToken,
                windowsPayload: windows);
            return new(new(release with { TreeSha256 = tree }, runtimePath, "11.6.2", ManagerPath), bytes);
        }

        internal NodeToolchainService Service(string store, HttpClient client,
            Func<CancellationToken, Task>? beforeProbe = null) =>
            new(store, [Distribution],
                node =>
                [
                    new(NodePackageManager.Npm, NodeManagerFlavor.BundledNpm, node.BundledNpmVersion,
                        node.BundledNpmEntryPoint, null, "*", null)
                ],
                new VerifiedCMakeInstaller(client), null,
                async (start, timeout, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    if (beforeProbe is not null)
                    {
                        await beforeProbe(token);
                    }

                    NodeFoundationTests.Check(
                        timeout == TimeSpan.FromSeconds(15) && Path.IsPathFullyQualified(start.FileName) &&
                        !start.UseShellExecute,
                        "Provisioning must invoke only the admitted runtime under a bounded probe.");
                    string output = start.ArgumentList.Count == 1
                        ? "v" + Distribution.Distribution.Version
                        :
                        start.ArgumentList[0] == "-p"
                            ?
                            ManagedComponentCatalog.ArchitectureName(RuntimeInformation.ProcessArchitecture)
                            :
                            Distribution.BundledNpmVersion;
                    return new ToolCommandResult(0, output, "");
                });
    }

    private sealed class FixtureDownload(byte[] bytes, bool interruptFirst = false) : HttpMessageHandler
    {
        private int requests;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Requests => Volatile.Read(ref requests);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref requests) == 1 && interruptFirst)
            {
                Entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes), RequestMessage = request };
        }
    }
}