using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.CMake.Toolchains;

namespace CMakeWorkflow.Host.Tests.Durability;

internal static class ManagedProvisioningFaultTests
{
    internal static async Task RunAsync(string cli, string faultCli, string? verifiedStore)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(verifiedStore is null ? 25 : 12));
        CancellationToken ct = deadline.Token;
        DirectoryInfo scratch = Directory.CreateTempSubdirectory("cmwf-provision-fault-");
        try
        {
            verifiedStore ??= await PrepareStoreAsync(cli, scratch.FullName, ct);
            await VerifyTypedPlanAsync(cli, verifiedStore, scratch.FullName, ct);
            string fresh = Path.Combine(scratch.FullName, "fresh");
            string plan = Path.Combine(scratch.FullName, "tools.capnp");
            string replay = Path.Combine(scratch.FullName, "review-again.capnp");
            string[] flags = ["--profile", "cmake-ninja", "--tool-policy", "ManagedOnly"];
            (string planResult, string approvalOutput) = await RunCommandAsync(cli, fresh,
                ["tooling", "plan", .. flags, "--binary-plan", plan, "--json"], ct);
            using (JsonDocument reviewed = JsonDocument.Parse(planResult))
            {
                Check(!reviewed.RootElement.GetProperty("ready").GetBoolean(),
                    "Provisioning fault fixture is already installed.");
            }

            string approval = ReadApproval(approvalOutput, "Binary plan approval: ");
            string[] apply =
                ["tooling", "setup", .. flags, "--binary-plan", plan, "--yes", "--plan-sha", approval, "--json"];
            await InterruptAsync(faultCli, fresh, apply, "before-tool-publication", scratch.FullName, ct);
            (string afterStop, _) = await RunCommandAsync(cli, fresh,
                ["tooling", "plan", .. flags, "--binary-plan", replay, "--json"], ct);
            using (JsonDocument pending = JsonDocument.Parse(afterStop))
            {
                Check(!pending.RootElement.GetProperty("ready").GetBoolean() &&
                      pending.RootElement.GetProperty("tools").EnumerateArray()
                          .All(tool => !tool.GetProperty("installed").GetBoolean()),
                    "Unpublished installation satisfied managed verification.");
            }

            byte[] expectedPlan = await File.ReadAllBytesAsync(plan, ct);
            byte[] actualPlan = await File.ReadAllBytesAsync(replay, ct);
            Check(expectedPlan.AsSpan().SequenceEqual(actualPlan),
                "Incomplete staging changed the reviewed plan.");
            (string installed, _) = await RunCommandAsync(cli, fresh, apply, ct);
            using (JsonDocument completed = JsonDocument.Parse(installed))
            {
                Check(completed.RootElement.GetProperty("success").GetBoolean(), "Approved tooling retry failed.");
            }

            string[] lockArgs = ["--binary", "--profile", "linux-clang", "--generator", "Ninja Multi-Config", "--json"];
            (string resolved, _) = await RunCommandAsync(cli, verifiedStore, ["tooling", "resolve", .. lockArgs], ct);
            using JsonDocument resolution = JsonDocument.Parse(resolved);
            string environment = resolution.RootElement.GetProperty("environmentSha256").GetString()!;
            string lockFile = Path.Combine(verifiedStore, "manifests", environment + ".capnp");
            Check(!File.Exists(lockFile), "The fault fixture requires an unpublished environment lock.");
            string[] publish = ["tooling", "lock", .. lockArgs, "--approve-sha", environment];
            await InterruptAsync(faultCli, verifiedStore, publish, "before-environment-publication", scratch.FullName,
                ct);
            Check(!File.Exists(lockFile), "Interrupted environment publication left a visible lock.");
            _ = await RunCommandAsync(cli, verifiedStore, publish, ct);
            _ = await RunCommandAsync(cli, verifiedStore,
                ["tooling", "verify", "--environment-lock", environment, "--json"], ct);
            await MeasureAdmissionAsync(verifiedStore, environment, ct);

            string project = Directory.CreateDirectory(Path.Combine(scratch.FullName, "project")).FullName;
            await File.WriteAllTextAsync(Path.Combine(project, "vcpkg.json"), /*lang=json,strict*/ """
                {"builtin-baseline":"84bab45d415d22042bd0b9081aea57f362da3f35","dependencies":["cxxopts"]}
                """, ct);
            string dependencyPlan = Path.Combine(scratch.FullName, "deps.capnp");
            (string dependencyResult, _) = await RunCommandAsync(cli, verifiedStore,
            [
                "tooling", "vcpkg", "plan", project, "--binary-plan", dependencyPlan, "--environment-lock", environment
            ], ct);
            string dependency = dependencyResult.Trim();
            string[] provision =
            [
                "tooling", "vcpkg", "install", project, "--yes", "--plan-sha", dependency,
                "--binary-plan", dependencyPlan, "--environment-lock", environment
            ];
            string receipt = Path.Combine(verifiedStore, "vcpkg", "projects", dependency, "receipt.capnp");
            await InterruptAsync(faultCli, verifiedStore, provision, "before-dependency-receipt", scratch.FullName, ct);
            Check(!File.Exists(receipt), "Interrupted dependency install left a visible receipt.");
            _ = await RunCommandAsync(cli, verifiedStore, provision, ct);
            Check(File.Exists(receipt), "Approved dependency retry did not publish its receipt.");
            _ = await RunCommandAsync(cli, verifiedStore, provision, ct);
            Console.WriteLine("Real managed tool, environment lock and vcpkg receipt publication interrupts passed.");
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    private static async Task MeasureAdmissionAsync(string store, string environment, CancellationToken ct)
    {
        const string storeVariable = "CMAKEWORKFLOW_TOOL_STORE";
        string? previous = Environment.GetEnvironmentVariable(storeVariable);
        Environment.SetEnvironmentVariable(storeVariable, store);
        try
        {
            WorkflowToolchainProvider provider = new();
            WorkflowToolchainBinding binding =
                new(EnvironmentProfileId: "linux-managed-clang", Generator: "Ninja Multi-Config")
                {
                    EnvironmentLockSha256 = environment
                };
            for (int sample = 1; sample <= 3; sample++)
            {
                long start = Stopwatch.GetTimestamp();
                _ = await provider.ResolveAsync(binding, ct);
                TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
                await Console.Out.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                    $"lock-reverification linux-x64 sample={sample} elapsed_ms={elapsed.TotalMilliseconds:F2}"));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(storeVariable, previous);
        }
    }

    private static async Task<string> PrepareStoreAsync(string cli, string scratch, CancellationToken ct)
    {
        string store = Path.Combine(scratch, "verified");
        string plan = Path.Combine(scratch, "bootstrap.capnp");
        string[] flags =
            ["--profile", "linux-clang", "--profile", "vcpkg", "--tool-policy", "ManagedOnly", "--binary-plan", plan];
        (_, string approvalOutput) = await RunCommandAsync(cli, store, ["tooling", "plan", .. flags, "--json"], ct);
        string approval = ReadApproval(approvalOutput, "Binary plan approval: ");
        _ = await RunCommandAsync(cli, store, ["tooling", "setup", .. flags, "--yes", "--plan-sha", approval, "--json"],
            ct);
        return store;
    }

    private static async Task VerifyTypedPlanAsync(string cli, string store, string scratch, CancellationToken ct)
    {
        string request = Path.Combine(scratch, "verified-request.json");
        string plan = Path.Combine(scratch, "verified-plan.json");
        await File.WriteAllTextAsync(request, /*lang=json,strict*/ """
                                                                   {"operationId":"92181c6a-8d76-40fa-a558-eac3088c3519","recipe":{"id":"managed-fault-fixture","revision":"1"},
                                                                   "requirements":[{"component":{"value":"ninja"},"version":"1.13.1","provider":{"value":"managed-release"}}]}
                                                                   """, ct);
        (string document, string error) =
            await RunCommandAsync(cli, store, ["tooling", "provision", "plan", request], ct);
        await File.WriteAllTextAsync(plan, document, ct);
        string approval = ReadApproval(error, "Provisioning plan SHA-256: ");
        (string applied, _) = await RunCommandAsync(cli, store,
            ["tooling", "provision", "apply", plan, "--plan-sha", approval], ct);
        using JsonDocument result = JsonDocument.Parse(applied);
        Check(
            result.RootElement.GetProperty("outcomes")[0].GetProperty("observation").GetProperty("state").GetString() ==
            "AlreadySatisfied" &&
            result.RootElement.GetProperty("binding").GetProperty("instances").GetArrayLength() == 1,
            "Typed provisioning did not verify and bind the existing pinned Ninja installation.");
        _ = await RunCommandAsync(cli, store, ["tooling", "provision", "reconcile", plan, "--plan-sha", approval], ct);
        Console.WriteLine("Native typed plan verified and bound existing managed Ninja.");
    }

    private static string ReadApproval(string output, string prefix) =>
        output.Split('\n').Single(line => line.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..].Trim();

    private static async Task InterruptAsync(string cli, string store, string[] args, string boundary, string scratch,
        CancellationToken ct)
    {
        string marker = Path.Combine(scratch, boundary);
        ProcessStartInfo info = Info(cli, store, args);
        info.Environment["CMAKEWORKFLOW_TEST_PROVISION_BOUNDARY"] = boundary;
        info.Environment["CMAKEWORKFLOW_TEST_PROVISION_MARKER"] = marker;
        using Process child =
            Process.Start(info) ?? throw new InvalidOperationException("Could not start provisioning.");
        Task<string> stdout = child.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderr = child.StandardError.ReadToEndAsync(ct);
        try
        {
            while (!File.Exists(marker) && !child.HasExited)
            {
                await Task.Delay(50, ct);
            }

            if (child.HasExited)
            {
                throw new InvalidOperationException("Provisioner exited before " + boundary + ": " + await stdout +
                                                    await stderr);
            }

            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync(ct);
            Check(await File.ReadAllTextAsync(marker, ct) == boundary && child.ExitCode != 0,
                "Process kill did not interrupt the expected boundary.");
        }
        finally
        {
            Stop(child);
        }
    }

    private static async Task<(string Output, string Error)> RunCommandAsync(string cli, string store, string[] args,
        CancellationToken ct)
    {
        using Process child = Process.Start(Info(cli, store, args)) ??
                              throw new InvalidOperationException("Could not start tooling.");
        Task<string> stdout = child.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderr = child.StandardError.ReadToEndAsync(ct);
        try
        {
            await child.WaitForExitAsync(ct);
            string output = await stdout;
            string error = await stderr;
            return child.ExitCode == 0 ? (output, error) : throw new InvalidOperationException(output + error);
        }
        finally
        {
            Stop(child);
        }
    }

    private static ProcessStartInfo Info(string cli, string store, string[] args)
    {
        ProcessStartInfo info = new(cli) { RedirectStandardOutput = true, RedirectStandardError = true };
        info.Environment["CMAKEWORKFLOW_TOOL_STORE"] = store;
        foreach (string arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        return info;
    }

    private static void Stop(Process child)
    {
        if (!child.HasExited)
        {
            child.Kill(entireProcessTree: true);
        }
    }

    private static void Check(bool condition, string description)
    {
        if (!condition)
        {
            throw new InvalidDataException(description);
        }
    }
}