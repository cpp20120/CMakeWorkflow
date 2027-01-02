using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using CMakeWorkflow.Tooling.Provisioning;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Tooling.Tests;

internal static class ProvisioningTests
{
    internal static async Task RunAsync(string root, CancellationToken cancellationToken)
    {
        string fixture = Directory.CreateDirectory(Path.Combine(root, "external SDK fixture")).FullName;
        await ResolveAndApplyAsync(fixture, cancellationToken);
        await VerifyFailuresAsync(fixture, cancellationToken);
        await ReconcileAndExcludeAsync(fixture, cancellationToken);
        await VerifyPackageAdapterAsync(fixture, cancellationToken);
        Console.WriteLine("Synthetic SDK and provisioning PAL fixtures passed.");
    }

    internal static async Task RunRegisteredCommandAsync(CancellationToken cancellationToken)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("p17-provision-provider-");
        string? previousStore = System.Environment.GetEnvironmentVariable("CMAKEWORKFLOW_TOOL_STORE");
        TextWriter previousOut = Console.Out;
        TextWriter previousError = Console.Error;
        try
        {
            System.Environment.SetEnvironmentVariable("CMAKEWORKFLOW_TOOL_STORE", Path.Combine(temp.FullName, "tools"));
            SyntheticSdk provider = new("extension-fixture", temp.FullName);
            ProvisioningHost host = new(new SystemToolingRuntime().Platform, RuntimeInformation.ProcessArchitecture.ToString());
            ProvisioningCandidate candidate = Candidate("extension-sample-sdk", provider.Id, host);
            ProvisioningRequest request = Request(new ProvisioningRequirement(candidate.Component, candidate.Version, Provider: provider.Id));
            string path = Path.Combine(temp.FullName, "request.json");
            await File.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(request,
                ProvisioningJson.Default.ProvisioningRequest), cancellationToken);
            using StringWriter output = new(System.Globalization.CultureInfo.InvariantCulture);
            using StringWriter error = new(System.Globalization.CultureInfo.InvariantCulture);
            Console.SetOut(output);
            Console.SetError(error);
            int installerActivations = 0;
            VerifiedCMakeInstaller CreateInstaller()
            {
                installerActivations++;
                return new VerifiedCMakeInstaller();
            }

            int catalogCode = await ToolingCommand.ExecuteWithInstallerAsync(["catalog"], CreateInstaller,
                null, null, cancellationToken);
            Check(catalogCode == 0 && installerActivations == 0, "read-only catalog must not activate the downloader");
            _ = output.GetStringBuilder().Clear();
            _ = error.GetStringBuilder().Clear();
            int code = await ToolingCommand.ExecuteWithInstallerAsync(["provision", "plan", path], CreateInstaller,
                [provider], [candidate], cancellationToken);
            Check(installerActivations == 1, "provisioning borrows the registered installer exactly once");
            Check(code == 0, "registered provider selected by actual provisioning command: " + error);
            ProvisioningPlan plan = JsonSerializer.Deserialize(output.ToString(), ProvisioningJson.Default.ProvisioningPlan)
                ?? throw new InvalidDataException("Expected a typed provisioning plan.");
            Check(plan.Entries.Length == 1 && plan.Entries[0].Candidate.Provider == provider.Id &&
                provider.Applies == 0 && !Directory.Exists(provider.Location(candidate)),
                "registered external provider plans read-only with existing approval contract");
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
            System.Environment.SetEnvironmentVariable("CMAKEWORKFLOW_TOOL_STORE", previousStore);
            temp.Delete(recursive: true);
        }

        await Console.Out.WriteLineAsync("PASS actual provisioning command with registered external provider.");
    }

    private static async Task ResolveAndApplyAsync(string root, CancellationToken cancellationToken)
    {
        ProvisioningHost host = new(ToolPlatform.Linux, RuntimeInformation.ProcessArchitecture.ToString());
        ProvisioningTarget target = new("synthetic", "core", "v2");
        SyntheticSdk primary = new("fixture-primary", root);
        SyntheticSdk alternate = new("fixture-alternate", root);
        ProvisioningCandidate runtime = Candidate("sample-runtime", primary.Id, host);
        ProvisioningCandidate sdk = Candidate("sample-sdk", primary.Id, host) with
        {
            Target = target,
            Dependencies = [new(runtime.Component, runtime.Version)],
            Priority = 10
        };
        ProvisioningCandidate other = sdk with { Provider = alternate.Id, Priority = 1 };
        ProvisioningCandidate windows = other with
        {
            CandidateId = "windows-sdk",
            Host = new(ToolPlatform.Windows, host.Architecture),
            Priority = 50
        };
        ProvisioningCandidate[] catalog = [windows, other, sdk, runtime];

        ToolingService tooling = new(new FakeRuntime(), new VerifiedCMakeInstaller());
        string resources = Path.Combine(root, "locks");
        ProvisioningEngine engine = tooling.CreateProvisioningEngine([alternate, primary], catalog,
            PackageManagerKind.None, resources);
        ProvisioningRequirement requirement = new(sdk.Component, sdk.Version, Target: target,
            RequiredVerification: ["SDK marker content"]);
        ProvisioningRequest request = Request(requirement);
        ProvisioningPlan plan = await engine.PlanAsync(request, cancellationToken);
        Check(plan.Entries.Select(entry => entry.Candidate.Component).SequenceEqual([runtime.Component, sdk.Component]),
            "dependencies plan before consumers");
        Check(plan.Entries[1].Candidate.Provider == primary.Id, "highest compatible provider priority");
        Check(!Directory.Exists(Path.Combine(root, primary.Id.Value)), "planning performed a write");
        ProvisioningPlan explicitPlan =
            await engine.PlanAsync(Request(requirement with { Provider = alternate.Id }), cancellationToken);
        Check(explicitPlan.Entries[1].Candidate.Provider == alternate.Id, "explicit provider selection");

        ProvisioningPlan reordered =
            await new ProvisioningEngine(host, [primary, alternate], catalog.Reverse(), resources)
                .PlanAsync(request, cancellationToken);
        string approval = ProvisioningEngine.ApprovalSha256(plan);
        Check(approval == ProvisioningEngine.ApprovalSha256(reordered), "stable across catalog ordering");
        ProvisioningPlan replay = JsonSerializer.Deserialize(
            JsonSerializer.SerializeToUtf8Bytes(plan, ProvisioningJson.Default.ProvisioningPlan),
            ProvisioningJson.Default.ProvisioningPlan)!;
        Check(approval == ProvisioningEngine.ApprovalSha256(replay), "AOT JSON plan round trip preserves approval");
        ProvisioningPlan forged = replay with
        {
            Entries = replay.Entries.SetItem(1, replay.Entries[1] with
            {
                Action = replay.Entries[1].Action! with { Arguments = ["additional install"] }
            })
        };
        await RejectAsync(() => engine.ApplyAsync(forged, approval, cancellationToken));
        await RejectAsync(() =>
            engine.ApplyAsync(forged, ProvisioningEngine.ApprovalSha256(forged), cancellationToken));
        await RejectAsync(() => engine.ApplyAsync(replay with
        {
            Request = request with { Recipe = request.Recipe with { Revision = "v2" } }
        }, approval, cancellationToken));
        await RejectAsync(() => new ProvisioningEngine(host, [alternate, primary], [other, runtime], resources)
            .ApplyAsync(replay, approval, cancellationToken));
        await RejectAsync(() =>
            engine.PlanAsync(Request(requirement, requirement with { Version = "2.0" }), cancellationToken));
        await RejectAsync(() => engine.PlanAsync(Request(requirement with
        {
            RequiredVerification = ["unavailable verification check"]
        }), cancellationToken));
        Check(primary.Applies == 0 && alternate.Applies == 0, "plan rejection preceded all effects");

        ProvisioningResult applied = await engine.ApplyAsync(replay, approval, cancellationToken);
        Check(primary.Applies == 2 && alternate.Applies == 0, "only approved provider installed");
        Check(applied.Outcomes.All(outcome => outcome.Observation.State == ProvisioningState.Installed),
            "provider effects verified");
        ProcessStartInfo child = new("fixture");
        applied.Binding!.ApplyTo(child);
        Check(child.Environment["SYNTHETIC_SDK_ROOT"] == primary.Location(sdk) &&
              System.Environment.GetEnvironmentVariable("SYNTHETIC_SDK_ROOT") is null,
            "binding touches only child process state");
        Check(
            applied.Binding.Instances.Select(instance => instance.Component)
                .SequenceEqual([runtime.Component, sdk.Component]),
            "binding preserves instance provenance");

        ImmutableArray<ProvisioningOutcome> reconciled =
            await engine.ReconcileAsync(replay, approval, cancellationToken);
        Check(reconciled.All(outcome => outcome.Observation.State == ProvisioningState.AlreadySatisfied),
            "reconciliation checks the originally selected instances");
    }

    private static async Task VerifyFailuresAsync(string root, CancellationToken cancellationToken)
    {
        ProvisioningHost host = new(ToolPlatform.Linux, "X64");
        SyntheticSdk readOnly = new("read-only", root) { Support = ProvisioningCapabilities.None };
        ProvisioningCandidate unavailable = Candidate("read-only-sdk", readOnly.Id, host);
        ProvisioningEngine inventory = new(host, [readOnly], [unavailable], root);
        Check((await inventory.DiscoverAsync(cancellationToken)).Single().Capabilities == ProvisioningCapabilities.None,
            "capability discovery distinguishes read-only providers");
        await RejectAsync(() => inventory.PlanAsync(Request(new ProvisioningRequirement(unavailable.Component,
            RequiredCapabilities: ProvisioningCapabilities.Install)), cancellationToken));
        ProvisioningPlan plan = await inventory.PlanAsync(Request(new ProvisioningRequirement(unavailable.Component)),
            cancellationToken);
        ProvisioningResult result =
            await inventory.ApplyAsync(plan, ProvisioningEngine.ApprovalSha256(plan), cancellationToken);
        Check(result.Outcomes.Single().Observation.State == ProvisioningState.Unsupported && readOnly.Applies == 0,
            "missing installation capability is explicit");

        SyntheticSdk damaged = new("damaged", root) { PublishCorrupt = true };
        ProvisioningCandidate sdk = Candidate("damaged-sdk", damaged.Id, host);
        ProvisioningEngine engine = new(host, [damaged], [sdk], root);
        plan = await engine.PlanAsync(Request(new ProvisioningRequirement(sdk.Component)), cancellationToken);
        result = await engine.ApplyAsync(plan, ProvisioningEngine.ApprovalSha256(plan), cancellationToken);
        Check(
            result.Binding is null &&
            result.Outcomes.Single().Observation.State == ProvisioningState.VerificationFailed,
            "failed evidence check blocks binding");

        ProvisioningInstance instance = new(sdk.Component, damaged.Id, root, sdk.Version, []);
        Check(ProvisioningBinding.Compose(ToolPlatform.Linux,
            [
                new(ProvisioningContributionKind.Variable, "SDK_ROOT", "/first"),
                new(ProvisioningContributionKind.Variable, "sdk_root", "/second")
            ], [instance]).Contributions.Length == 2,
            "Unix environment variable names are case-sensitive");
        await RejectAsync(() => Task.FromResult(ProvisioningBinding.Compose(ToolPlatform.Windows,
        [
            new(ProvisioningContributionKind.Variable, "SDK_ROOT", "first"),
            new(ProvisioningContributionKind.Variable, "sdk_root", "second")
        ], [instance])));
    }

    private static async Task ReconcileAndExcludeAsync(string root, CancellationToken cancellationToken)
    {
        ProvisioningHost host = new(ToolPlatform.Linux, "X64");
        string resourceDirectory = Path.Combine(root, "shared resources");
        SyntheticSdk uncertain = new("external", root) { IsExternal = true, Interrupt = true };
        ProvisioningCandidate sdk = Candidate("external-sdk", uncertain.Id, host);
        ProvisioningEngine first = new(host, [uncertain], [sdk], resourceDirectory);
        ProvisioningPlan plan =
            await first.PlanAsync(Request(new ProvisioningRequirement(sdk.Component)), cancellationToken);
        string approval = ProvisioningEngine.ApprovalSha256(plan);
        ProvisioningResult result = await first.ApplyAsync(plan, approval, cancellationToken);
        Check(result.Outcomes.Single().Observation.State == ProvisioningState.UnknownExternalOutcome,
            "uncertain external interruption is explicit");

        ProvisioningEngine reopened = new(host, [uncertain], [sdk], resourceDirectory);
        Check((await reopened.ReconcileAsync(plan, approval, cancellationToken)).Single().Observation.State ==
              ProvisioningState.UnknownExternalOutcome, "missing external evidence remains unresolved");
        result = await reopened.ApplyAsync(plan, approval, cancellationToken);
        Check(
            result.Outcomes.Single().Observation.State == ProvisioningState.RequiresUserAction &&
            uncertain.Applies == 1,
            "reopening the engine cannot replay an uncertain effect");
        ProvisioningEngine differentResources =
            new(host, [uncertain], [sdk], Path.Combine(root, "another resource directory"));
        await RejectAsync(() => differentResources.ApplyAsync(plan, approval, cancellationToken));

        SyntheticSdk managed = new("atomic", root) { Interrupt = true };
        ProvisioningCandidate atomic = Candidate("atomic-sdk", managed.Id, host);
        ProvisioningEngine atomicEngine = new(host, [managed], [atomic], resourceDirectory);
        ProvisioningPlan atomicPlan =
            await atomicEngine.PlanAsync(Request(new ProvisioningRequirement(atomic.Component)), cancellationToken);
        string atomicApproval = ProvisioningEngine.ApprovalSha256(atomicPlan);
        Check((await atomicEngine.ApplyAsync(atomicPlan, atomicApproval, cancellationToken)).Outcomes.Single()
            .Observation.State == ProvisioningState.Interrupted, "interrupted atomic publication");
        Check((await atomicEngine.ReconcileAsync(atomicPlan, atomicApproval, cancellationToken)).Single()
            .Observation.State == ProvisioningState.Incomplete, "unpublished atomic installation is incomplete");
        managed.Interrupt = false;
        Check((await atomicEngine.ApplyAsync(atomicPlan, atomicApproval, cancellationToken)).Binding is not null,
            "retry of an unchanged, unpublished atomic action");

        using CancellationTokenSource blocked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using ProvisioningResources firstLease =
            await ProvisioningResources.AcquireAsync(resourceDirectory, ["shared-installer"], cancellationToken);
        Task<ProvisioningResources> secondLease =
            ProvisioningResources.AcquireAsync(resourceDirectory, ["shared-installer"], blocked.Token);
        Check(!secondLease.IsCompleted, "second owner cannot enter the same provisioning resource");
        await blocked.CancelAsync();
        try
        {
            using ProvisioningResources unexpected = await secondLease;
            throw new UnreachableException("Conflicting installer resource lease was granted.");
        }
        catch (OperationCanceledException) when (blocked.IsCancellationRequested)
        {
        }
    }

    private static async Task VerifyPackageAdapterAsync(string root, CancellationToken cancellationToken)
    {
        FakeRuntime runtime = new() { PackageWorks = true };
        runtime.Add("apt-get", "apt 2.0");
        ToolingService service = new(runtime, new FakeInstaller(runtime));
        ToolingPlan legacy = await service.PlanAsync(["cmake"], PackageManagerKind.Apt, false, root, cancellationToken);
        await RejectAsync(() => service.ExecuteAsync(legacy with
        {
            Steps = [.. legacy.Steps.Where(step => step.Method != "package-index")]
        }, cancellationToken));
        await RejectAsync(() => service.ExecuteAsync(legacy with
        {
            Steps =
            [
                .. legacy.Steps.Select(step => step.Method == "package"
                    ? step with { Arguments = ["install", "unreviewed"] }
                    : step)
            ]
        }, cancellationToken));
        Check(runtime.Calls.All(call => call.Args is ["--version"]), "legacy plans cannot inject package actions");

        ProvisioningEngine engine =
            service.CreateProvisioningEngine(manager: PackageManagerKind.Apt, resourceDirectory: root);
        ProvisioningPlan plan = await engine.PlanAsync(
            Request(new ProvisioningRequirement(new("cmake"), Provider: new("apt"))),
            cancellationToken);
        Check(plan.Entries.Single().Action?.Preparation?.Arguments is ["update"],
            "APT index refresh appears in the reviewed plan");
        Check(
            (await engine.ApplyAsync(plan, ProvisioningEngine.ApprovalSha256(plan), cancellationToken))
            .Binding is not null,
            "built-in package adapter uses the shared lifecycle");
    }

    private static ProvisioningCandidate Candidate(string component, ProvisioningProviderId provider,
        ProvisioningHost host) =>
        new(new(component), provider, component, "1.0", host, null, [], [new("revision", "fixture-v1")],
            ["SDK marker content"]);

    private static ProvisioningRequest Request(params ProvisioningRequirement[] requirements) =>
        new(Guid.NewGuid(), new("external-sdk", "v1"), [.. requirements]);

    private static async Task RejectAsync(Func<Task> action)
    {
        try
        {
            await action();
            throw new UnreachableException("An incompatible provisioning plan or binding was accepted.");
        }
        catch (InvalidDataException)
        {
        }
    }

    private static void Check(bool condition, string description)
    {
        if (!condition)
        {
            throw new UnreachableException(description);
        }
    }

    private sealed class SyntheticSdk(string name, string root) : IProvisioningProvider
    {
        public ProvisioningProviderId Id { get; } = new(name);

        public ProvisioningCapabilities Support { get; init; } =
            ProvisioningCapabilities.Install | ProvisioningCapabilities.Bind | ProvisioningCapabilities.Reconcile;

        public ProvisioningCapabilities Capabilities => Support;
        public int Applies { get; private set; }
        public bool IsExternal { get; init; }
        public bool PublishCorrupt { get; init; }
        public bool Interrupt { get; set; }

        internal string Location(ProvisioningCandidate candidate) =>
            Path.Combine(root, Id.Value, candidate.Component.Value);

        public async Task<ProvisioningObservation> InspectAsync(ProvisioningCandidate candidate,
            CancellationToken cancellationToken)
        {
            string marker = Path.Combine(Location(candidate), "sdk.info");
            return File.Exists(marker)
                ? (await File.ReadAllTextAsync(marker, cancellationToken) == candidate.Version
                    ? new(ProvisioningState.AlreadySatisfied, new(candidate.Component, Id, Location(candidate),
                        candidate.Version,
                        [new("marker", marker)]))
                    : new(ProvisioningState.VerificationFailed,
                        Diagnostic: "SDK marker content differs from the release."))
                : new(ProvisioningState.Incomplete);
        }

        public Task<ProvisioningAction?>
            PlanAsync(ProvisioningCandidate candidate, CancellationToken cancellationToken) =>
            Task.FromResult<ProvisioningAction?>(new(ProvisioningMechanism.Configuration, "install-sdk", null, [],
                candidate.Inputs, ["publish SDK metadata"], ProvisioningPrivilege.CurrentUser, ["shared-installer"],
                Location(candidate),
                IsExternal ? ProvisioningRecovery.InspectOnly : ProvisioningRecovery.AtomicPublication));

        public async Task<ProvisioningObservation> ApplyAsync(ProvisioningCandidate candidate,
            ProvisioningAction action,
            CancellationToken cancellationToken)
        {
            Applies++;
            if (Interrupt)
            {
                throw new OperationCanceledException("Synthetic installation interrupted.");
            }

            string location = Location(candidate);
            string staging = location + ".staging";
            _ = Directory.CreateDirectory(staging);
            await File.WriteAllTextAsync(Path.Combine(staging, "sdk.info"),
                PublishCorrupt ? "invalid metadata" : candidate.Version, cancellationToken);
            Directory.Move(staging, location);
            return new(ProvisioningState.Installed);
        }

        public async Task<ProvisioningObservation> ReconcileAsync(ProvisioningCandidate candidate,
            ProvisioningAction action,
            CancellationToken cancellationToken)
        {
            ProvisioningObservation observation = await InspectAsync(candidate, cancellationToken);
            return IsExternal && observation.State == ProvisioningState.Incomplete
                ? new(ProvisioningState.UnknownExternalOutcome)
                : observation;
        }

        public Task<ImmutableArray<ProvisioningContribution>> BindAsync(ProvisioningCandidate candidate,
            ProvisioningInstance instance,
            CancellationToken cancellationToken) =>
            Task.FromResult<ImmutableArray<ProvisioningContribution>>(candidate.Component.Value == "sample-sdk"
                ?
                [
                    new(ProvisioningContributionKind.SdkRoot, "sample-sdk", instance.InstanceId),
                    new(ProvisioningContributionKind.Variable, "SYNTHETIC_SDK_ROOT", instance.InstanceId)
                ]
                : []);
    }
}