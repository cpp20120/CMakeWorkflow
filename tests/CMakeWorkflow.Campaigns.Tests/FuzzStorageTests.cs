using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Campaigns.FuzzCorpus;
using CMakeWorkflow.Core;

internal static class FuzzStorageTests
{
    internal static async Task VerifyHistoricalMigrationAsync(string root, string? cli = null, string? fault = null)
    {
        foreach (bool binary in new[] { false, true })
        {
            string run = Path.Combine(root, binary ? "historical-v3" : "historical-inventory");
            string native = Directory.CreateDirectory(Path.Combine(run, CampaignTerminalEvidence.DirectoryName)).FullName;
            string corpus = Directory.CreateDirectory(Path.Combine(run, "corpus")).FullName;
            string seed = Path.Combine(corpus, "seed");
            await File.WriteAllTextAsync(seed, "original");
            string sha = await CommandExecution.Sha256Async(seed, default);
            string jsonInventory = Path.Combine(run, "final-corpus.json");
            await File.WriteAllTextAsync(jsonInventory, $$"""{"seed":"{{sha}}"}""");
            string? nativeDigest = null;
            if (binary)
            {
                string inventory = Path.Combine(native, FuzzCorpusInventory.FinalFile);
                await File.WriteAllBytesAsync(inventory, FuzzCorpusInventory.Encode(
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["seed"] = sha }));
                nativeDigest = await CommandExecution.Sha256Async(inventory, default);
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            FuzzRunReport report = new()
            {
                SchemaVersion = 1,
                NativeEvidenceVersion = 1,
                Layer = "ranges",
                Backend = "libfuzzer",
                Target = "dagflow_fuzz_ranges",
                StartedAt = now,
                FinishedAt = now,
                FinalInputs = 1,
                FinalCorpusSha256 = await CommandExecution.Sha256Async(jsonInventory, default),
                Status = "succeeded"
            };
            string projection = Path.Combine(run, "report.json");
            await File.WriteAllTextAsync(projection, JsonSerializer.Serialize(report, FuzzJson.Default.FuzzRunReport));
            string authority = Path.Combine(native, CampaignTerminalEvidence.FileName);
            CampaignTerminalEvidence old = new("fuzz", "report.json",
                await CommandExecution.Sha256Async(projection, default), now, now, report.Status)
            {
                FinalCorpusInventorySha256 = nativeDigest
            };
            byte[] original = old.Encode();
            await File.WriteAllBytesAsync(authority, original);
            string plan = run + ".plan";
            string backup = run + ".backup";
            using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(2));
            CancellationToken ct = deadline.Token;
            string approval = cli is null ? await FuzzStorageMigration.PlanAsync(run, plan, ct)
                : await CampaignFaultFixture.RunAsync(cli, root, ["dagflow", "fuzz", "storage", "plan", run, plan], ct);
            string[] apply = ["dagflow", "fuzz", "storage", "apply", run, plan, approval, backup, "--offline"];
            await ReachBoundaryAsync("fuzz-migration-before-commit");
            Check((await File.ReadAllBytesAsync(authority, ct)).AsSpan().SequenceEqual(original), "Precommit interruption changed fuzz authority.");
            await ReachBoundaryAsync("fuzz-migration-after-commit");
            File.Delete(projection);
            File.Delete(jsonInventory);
            if (cli is null)
            {
                await FuzzStorageMigration.ApplyAsync(run, plan, approval, backup, _ => Task.CompletedTask, ct);
            }
            else
            {
                _ = await CampaignFaultFixture.RunAsync(cli, root, apply, ct);
            }
            CampaignTerminalEvidence result = CampaignTerminalEvidence.Decode(await File.ReadAllBytesAsync(authority));
            Check(result.HistoricalTerminalSha256 == Convert.ToHexStringLower(SHA256.HashData(original)) &&
                result.ReportSha256 == old.ReportSha256 && result.FinalCorpusDocumentId is not null,
                "Fuzz migration changed the historical result identity.");
            Check(await FuzzRunCampaign.MergeAsync(run, run + ".merged", default) == 0,
                "Migrated corpus did not merge after deleting JSON projections.");

            async Task ReachBoundaryAsync(string point)
            {
                if (fault is not null)
                {
                    await CampaignFaultFixture.InterruptAsync(fault, root, apply, point, ct);
                    return;
                }
                try
                {
                    await FuzzStorageMigration.ApplyAsync(run, plan, approval, backup,
                        seen => seen == point ? throw new OperationCanceledException(point) : Task.CompletedTask, default);
                    throw new UnreachableException("Fuzz migration did not reach " + point);
                }
                catch (OperationCanceledException error) when (error.Message == point)
                {
                }
            }
        }
        Console.WriteLine("Historical JSON and v3 corpus migration passed across both commit boundaries.");
    }

    internal static async Task RunProductionAsync(string cli, string? fault = null)
    {
        cli = Path.GetFullPath(cli);
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(3));
        CancellationToken ct = deadline.Token;
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-native-fuzzer-");
        try
        {
            string root = temp.FullName;
            if (fault is not null)
            {
                await VerifyHistoricalMigrationAsync(root, cli, fault);
                await FuzzCorpusCasTests.RunProcessAcceptanceAsync(root, cli, fault, ct);
            }
            string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            string build = Directory.CreateDirectory(Path.Combine(root, "build")).FullName;
            string corpus = Directory.CreateDirectory(Path.Combine(root, "corpus")).FullName;
            string results = Path.Combine(root, "results");
            string query = Directory.CreateDirectory(Path.Combine(build, ".cmake", "api", "v1", "query")).FullName;
            await File.WriteAllTextAsync(Path.Combine(query, "codemodel-v2"), "", ct);
            await File.WriteAllTextAsync(Path.Combine(query, "cache-v2"), "", ct);
            await File.WriteAllTextAsync(Path.Combine(corpus, "seed"), "seed", ct);
            await File.WriteAllTextAsync(Path.Combine(source, "CMakeLists.txt"), """
                cmake_minimum_required(VERSION 3.26)
                project(NativeFuzz CXX)
                set(DAGFLOW_FUZZ_BACKEND libfuzzer CACHE STRING "Fixture backend")
                add_executable(dagflow_fuzz_ranges fixture.cpp)
                target_compile_options(dagflow_fuzz_ranges PRIVATE -fsanitize=fuzzer)
                target_link_options(dagflow_fuzz_ranges PRIVATE -fsanitize=fuzzer)
                """, ct);
            await File.WriteAllTextAsync(Path.Combine(source, "fixture.cpp"), """
                #include <cstddef>
                #include <cstdint>
                #include <cstdlib>
                extern "C" int LLVMFuzzerTestOneInput(const std::uint8_t* data, std::size_t count) {
                    if (count > 0 && std::getenv("CMWF_FIXTURE_FAIL_REPLAY") != nullptr) {
                        std::_Exit(71);
                    }
                    if (count > 1 && data[0] == 42 && data[1] == 43) {
                        asm volatile("" : : "r"(data) : "memory");
                    }
                    return 0;
                }
                """, ct);
            await RunAsync("cmake", ["-S", source, "-B", build, "-G", "Ninja", "-DCMAKE_CXX_COMPILER=clang++",
                "-DCMAKE_BUILD_TYPE=Release"]);
            await RunAsync(cli, ["context", "inspect", build, "--json"]);
            await RunAsync(cli, ["dagflow", "fuzz", "run", "--build-dir", build, "--layer", "ranges",
                "--corpus", corpus, "--duration", "1", "--timeout", "3", "--results-dir", results]);
            string run = Directory.GetDirectories(results).Single();
            string marker = Path.Combine(run, CampaignTerminalEvidence.DirectoryName, CampaignTerminalEvidence.FileName);
            CampaignTerminalEvidence terminal = CampaignTerminalEvidence.Decode(await File.ReadAllBytesAsync(marker, ct));
            Check(terminal.Status == "succeeded" && terminal.ResultDocumentId is not null && terminal.FinalCorpusDocumentId is not null && terminal.IsIndexedFuzzCorpus,
                "Production fuzz failed to publish indexed corpus evidence.");
            FuzzRunReport report = await FuzzRunCampaign.ReadReportAsync(run, null, ct);
            Check(report.CampaignExitCode == 0 && !report.ReplayOnly && report.ReplayedInputs > 0, "Fuzzer did not execute a normal campaign.");
            File.Delete(Path.Combine(run, "report.json"));
            File.Delete(Path.Combine(run, "final-corpus.json"));
            Directory.Delete(Path.Combine(run, "corpus"), recursive: true);
            byte[] orphanBytes = Guid.NewGuid().ToByteArray();
            string orphan = FuzzCorpusPayloads.BlobPath(run, Convert.ToHexStringLower(SHA256.HashData(orphanBytes)));
            await File.WriteAllBytesAsync(orphan, orphanBytes, ct);
            await RunAsync(cli, ["cas", FuzzCorpusPayloads.RootPath(run), "gc", "--apply"]);
            Check(!File.Exists(orphan), "Indexed corpus GC did not remove an unreferenced blob.");
            await RunAsync(cli, ["dagflow", "fuzz", "merge", "--run-dir", run, "--output", Path.Combine(root, "merged")]);
            await RunAsync(cli, ["dagflow", "fuzz", "triage", "--run-dir", run]);
            string db = Path.Combine(root, "history.sqlite");
            await RunAsync(cli, ["history", "import", run, "--db", db]);
            await RunAsync(cli, ["history", "import", run, "--db", db]);

            Dictionary<string, string?> failReplay = new(StringComparer.Ordinal) { ["CMWF_FIXTURE_FAIL_REPLAY"] = "1" };
            string failedResults = Path.Combine(root, "failed-results");
            await RunAsync(cli, ["dagflow", "fuzz", "run", "--build-dir", build, "--layer", "ranges",
                "--corpus", corpus, "--replay-only", "--timeout", "3", "--results-dir", failedResults], 1, failReplay);
            string failedRun = Directory.GetDirectories(failedResults).Single();
            FuzzRunReport failed = await FuzzRunCampaign.ReadReportAsync(failedRun, null, ct);
            Check(failed.IndexedCorpus && failed.FailedInputs.Count == 1, "The fixture did not retain a failed replay input.");
            Directory.Delete(Path.Combine(failedRun, "corpus"), recursive: true);
            File.Delete(Path.Combine(failedRun, "report.json"));
            File.Delete(Path.Combine(failedRun, "final-corpus.json"));
            await RunAsync(cli, ["dagflow", "fuzz", "triage", "--run-dir", failedRun], environment: failReplay);
            using (JsonDocument triage = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(failedRun, "triage.json"), ct)))
            {
                JsonElement finding = triage.RootElement.EnumerateArray().Single();
                Check(finding.GetProperty("artifact").GetString() == Path.Combine("corpus", failed.FailedInputs.Single()) &&
                    finding.GetProperty("exitCode").GetInt32() == 71 && finding.GetProperty("reproduced").GetBoolean(),
                    "Triage did not replay the failed input from the retained corpus.");
            }
            Check(!Directory.EnumerateDirectories(Path.Combine(failedRun, CampaignTerminalEvidence.DirectoryName), "corpus-view-*").Any(),
                "Triage left a materialized corpus view.");
            Console.WriteLine("Real libFuzzer, merge, failed-input triage and repeated History import passed without projections.");

            async Task RunAsync(string executable, string[] arguments, int exitCode = 0,
                IReadOnlyDictionary<string, string?>? environment = null)
            {
                CommandResult outcome = await CommandExecution.RunAsync(executable, arguments, root,
                    TimeSpan.FromMinutes(1), environment, ct);
                Check(outcome.ExitCode == exitCode && !outcome.TimedOut,
                    executable + " " + string.Join(" ", arguments) + ": " + outcome.Output + outcome.Stderr);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void Check(bool success, string message)
    {
        if (!success)
        {
            throw new UnreachableException(message);
        }
    }
}
