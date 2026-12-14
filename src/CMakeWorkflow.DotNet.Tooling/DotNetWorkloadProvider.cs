using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CMakeWorkflow.Tooling.Provisioning;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.DotNet.Tooling;

/// <summary>Installs a catalog workload into a separate SDK tree using a verified local package source.</summary>
internal sealed class DotNetWorkloadProvider(
    string store,
    ProvisioningHost host,
    ManagedToolRelease sdk,
    DotNetSdkWorkload workload,
    VerifiedCMakeInstaller installer) : IProvisioningProvider
{
    private const string PackRecords = "metadata/workloads/InstalledPacks/v1/";
    private const long MaximumTreeBytes = 1024L * 1024 * 1024;

    public ProvisioningProviderId Id => new("dotnet-derived-sdk");

    public ProvisioningCapabilities Capabilities => ProvisioningCapabilities.Install | ProvisioningCapabilities.Bind |
                                                    ProvisioningCapabilities.Reconcile;

    internal string Location { get; } = Path.Combine(store, "toolchains", "dotnet-sdk-workload", workload.SdkVersion,
        workload.HostRid, workload.Identity);

    internal ProvisioningCandidate Candidate => new(new("dotnet-sdk-workload"), Id, workload.Identity,
            workload.ManifestVersion,
            host, null, [], [
                new("base-sdk-sha256", sdk.Sha256), new("workload-set", workload.WorkloadSet),
                new("tree-sha256", workload.TreeSha256),
                .. workload.Packs.Select(pack => new ProvisioningValue(pack.PackageId, pack.Sha256))
            ],
            ["pinned-sdk-tree-sha256", "official-package-sha256", "derived-sdk-tree-sha256"])
    { Origin = ProvisioningOrigin.Managed };

    public async Task<ProvisioningObservation> InspectAsync(ProvisioningCandidate candidate,
        CancellationToken cancellationToken)
    {
        ManagedToolStore.CheckDirectoryPath(Location);
        if (!Directory.Exists(Location))
        {
            return new(ProvisioningState.Incomplete, Diagnostic: "The approved derived SDK workload is missing.");
        }

        string actual = await TreeDigestAsync(Location, Location, cancellationToken);
        return actual == workload.TreeSha256
            ? new(ProvisioningState.AlreadySatisfied, new(candidate.Component, Id, workload.Identity,
                workload.ManifestVersion,
                candidate.Inputs))
            : new(ProvisioningState.VerificationFailed,
                Diagnostic: "The derived SDK tree differs from its pinned workload inventory.");
    }

    public Task<ProvisioningAction?> PlanAsync(ProvisioningCandidate candidate, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<ProvisioningAction?>(new(ProvisioningMechanism.ManagedArchive,
            "derive-dotnet-sdk-workload", null,
            [], candidate.Inputs, ["Creates an independent SDK installation containing the pinned workload."],
            ProvisioningPrivilege.CurrentUser, [Location], workload.Identity, ProvisioningRecovery.AtomicPublication));
    }

    public async Task<ProvisioningObservation> ApplyAsync(ProvisioningCandidate candidate, ProvisioningAction action,
        CancellationToken cancellationToken)
    {
        ProvisioningObservation existing = await InspectAsync(candidate, cancellationToken);
        if (existing.State != ProvisioningState.Incomplete)
        {
            return existing;
        }

        string baseSdk = ManagedToolStore.Location(store, sdk);
        if (!await ManagedToolStore.IsInstalledAsync(store, sdk, cancellationToken))
        {
            return new(ProvisioningState.Incomplete,
                Diagnostic: "Install the verified base SDK before deriving a workload SDK.");
        }

        string parent = Path.GetDirectoryName(Location)!;
        ManagedToolStore.EnsureDirectory(parent);
        string stage = Location + ".staging";
        ManagedToolStore.CheckDirectoryPath(stage);
        if (Directory.Exists(stage))
        {
            Directory.Delete(stage, recursive: true);
        }

        ManagedToolStore.EnsureDirectory(stage);
        string sdkPath = Path.Combine(stage, "sdk");
        try
        {
            CopyTree(new DirectoryInfo(baseSdk), sdkPath, cancellationToken);
            string feed = Directory.CreateDirectory(Path.Combine(stage, "feed")).FullName;
            foreach (DotNetWorkloadPack pack in workload.Packs)
            {
                Uri source = new(pack.Source);
                string archive = Path.Combine(feed, pack.PackageId + "." + pack.Version + ".nupkg");
                await installer.DownloadVerifiedAsync(source, pack.Sha256, archive, cancellationToken);
            }

            await InstallAsync(stage, sdkPath, feed, cancellationToken);
            await NormalizeRecordsAsync(sdkPath, cancellationToken);
            string digest = await TreeDigestAsync(sdkPath, Location, cancellationToken);
            if (digest != workload.TreeSha256)
            {
                throw new InvalidDataException(
                    "The derived SDK tree differs from its pinned workload inventory. Actual SHA-256: " + digest);
            }

            Directory.Move(sdkPath, Location);
            ProvisioningObservation installed = await InspectAsync(candidate, cancellationToken);
            return installed.Instance is null ? installed : installed with { State = ProvisioningState.Installed };
        }
        finally
        {
            Directory.Delete(stage, recursive: true);
        }
    }

    public Task<ProvisioningObservation> ReconcileAsync(ProvisioningCandidate candidate, ProvisioningAction action,
        CancellationToken cancellationToken) => InspectAsync(candidate, cancellationToken);

    public Task<ImmutableArray<ProvisioningContribution>> BindAsync(ProvisioningCandidate candidate,
        ProvisioningInstance instance, CancellationToken cancellationToken) =>
        Task.FromResult<ImmutableArray<ProvisioningContribution>>(
        [
            new(ProvisioningContributionKind.ExecutablePath, "dotnet", Location),
            new(ProvisioningContributionKind.Variable, "DOTNET_ROOT", Location)
        ]);

    private async Task InstallAsync(string stage, string sdkPath, string localFeed, CancellationToken cancellationToken)
    {
        string config = Path.Combine(stage, "NuGet.Config");
        await File.WriteAllTextAsync(config,
            "<configuration><packageSources><clear /></packageSources></configuration>", cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(stage, "global.json"),
            "{\"sdk\":{\"version\":\"" + sdk.Version + "\",\"rollForward\":\"disable\",\"allowPrerelease\":false}}",
            cancellationToken);
        string temp = Directory.CreateDirectory(Path.Combine(stage, "temp")).FullName;
        ProcessStartInfo start = new(Path.Combine(sdkPath, "dotnet"))
        {
            WorkingDirectory = stage,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment.Clear();
        start.Environment["PATH"] = sdkPath;
        start.Environment["HOME"] = stage;
        start.Environment["TMPDIR"] = temp;
        start.Environment["DOTNET_ROOT"] = sdkPath;
        start.Environment["DOTNET_CLI_HOME"] = Path.Combine(stage, "cli-home");
        start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en-US";
        start.Environment["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "true";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["NUGET_PACKAGES"] = Path.Combine(stage, "packages");
        foreach (string argument in (string[])["workload", "--version"])
        {
            start.ArgumentList.Add(argument);
        }

        ToolCommandResult selected =
            await SystemToolingRuntime.RunAsync(start, TimeSpan.FromSeconds(15), cancellationToken);
        if (selected.ExitCode != 0 || selected.Output.Trim() != workload.WorkloadSet)
        {
            throw new InvalidDataException("The derived SDK lacks the pinned workload manifest snapshot.");
        }

        start.ArgumentList.Clear();
        foreach (string argument in (string[])
                 [
                     "workload", "install", workload.Id, "--skip-manifest-update", "--source", localFeed,
                     "--configfile", config, "--temp-dir", temp, "--disable-parallel", "--no-http-cache"
                 ])
        {
            start.ArgumentList.Add(argument);
        }

        ToolCommandResult result =
            await SystemToolingRuntime.RunAsync(start, TimeSpan.FromMinutes(5), cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidDataException(
                "The SDK did not install the verified workload packs. " + result.Error.Trim());
        }
    }

    private async Task NormalizeRecordsAsync(string sdkPath, CancellationToken cancellationToken)
    {
        // The SDK writes its installation command history (including timestamps) into its root.
        string history = Path.Combine(sdkPath, "metadata", "workloads", "X64");
        if (Directory.Exists(history))
        {
            Directory.Delete(history, recursive: true);
        }

        foreach (string record in Directory.EnumerateFiles(Path.Combine(sdkPath, PackRecords), "*",
                     SearchOption.AllDirectories))
        {
            string contents = await WithRecordRootAsync(new(record), sdkPath, Location, cancellationToken);
            await File.WriteAllTextAsync(record, contents, cancellationToken);
        }
    }

    private static Task<string> TreeDigestAsync(string path, string recordedSdkPath,
        CancellationToken cancellationToken) =>
        ManagedToolStore.TreeHashAsync(path, false, false, cancellationToken, maximumExpandedBytes: MaximumTreeBytes,
            hashFileAsync: (file, ct) => HashFileAsync(file, path, recordedSdkPath, ct));

    private static async Task<byte[]> HashFileAsync(FileInfo file, string root, string recordedSdkPath,
        CancellationToken cancellationToken) =>
        Path.GetRelativePath(root, file.FullName).StartsWith(PackRecords, StringComparison.Ordinal)
            ? SHA256.HashData(
                Encoding.UTF8.GetBytes(await WithRecordRootAsync(file, recordedSdkPath, "<sdk>", cancellationToken)))
            : await ManagedToolStore.HashFileAsync(file, cancellationToken);

    private static async Task<string> WithRecordRootAsync(FileInfo file, string oldRoot, string newRoot,
        CancellationToken cancellationToken)
    {
        ManagedToolStore.RejectLink(file);
        if (file.Length > 16384)
        {
            throw new InvalidDataException("The installed workload pack record is oversized.");
        }

        JsonNode? record = JsonNode.Parse(await File.ReadAllTextAsync(file.FullName, cancellationToken));
        string? path = record?["Path"]?.GetValue<string>();
        if (path is null || !path.StartsWith(oldRoot + "/", StringComparison.Ordinal))
        {
            throw new InvalidDataException("The workload pack record does not describe this SDK installation.");
        }

        string relative = Path.GetRelativePath(oldRoot, path);
        if (!relative.StartsWith("packs/", StringComparison.Ordinal) &&
            !relative.StartsWith("template-packs/", StringComparison.Ordinal))
        {
            throw new InvalidDataException("The workload pack record escaped the expected SDK directories.");
        }

        record!["Path"] = newRoot + "/" + relative;
        return record.ToJsonString();
    }

    private static void CopyTree(DirectoryInfo source, string destination, CancellationToken cancellationToken)
    {
        ManagedToolStore.RejectLink(source);
        _ = Directory.CreateDirectory(destination);
        foreach (FileSystemInfo entry in source.EnumerateFileSystemInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            ManagedToolStore.RejectLink(entry);
            string target = Path.Combine(destination, entry.Name);
            if (entry is DirectoryInfo directory)
            {
                CopyTree(directory, target, cancellationToken);
            }
            else
            {
                File.Copy(entry.FullName, target);
            }
        }
    }
}