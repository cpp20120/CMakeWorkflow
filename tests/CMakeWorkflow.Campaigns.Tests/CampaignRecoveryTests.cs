using System.Diagnostics;
using System.Text.Json;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Campaigns;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Storage.Documents.Workspaces;

internal static class CampaignRecoveryTests
{
    internal static async Task RunAsync(string cli, string fault)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(8));
        CancellationToken ct = deadline.Token;
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-p8-campaigns-");
        try
        {
            string root = temp.FullName;
            string source = Path.Combine(root, "source");
            string relacy = Path.Combine(root, "relacy");
            await WriteAsync(source, "include/dagflow/dagflow.hpp", "");
            await WriteAsync(source, "include/dagflow/detail/ring_mpmc.hpp", """
                                                                             #if 0
                                                                             bool push_impl(U&& value) noexcept {
                                                                                 cell.value = std::forward<U>(value);
                                                                             } else if (difference < 0) {
                                                                                     return false;
                                                                             }
                                                                             value = std::move(cell.value);
                                                                             cell.sequence.store(position + N, std::memory_order_release);
                                                                                 return true;
                                                                             #endif
                                                                             """);
            await WriteAsync(source, "tests/concurrent_history_property_tests.cpp", """
                #include <fstream>
                #include <string_view>
                int main(int, char** argv) {
                    std::ofstream("children", std::ios::app) << argv[0] << '\n';
                    return std::string_view(argv[0]).find("/baseline/") == std::string_view::npos ? 86 : 0;
                }
                """);
            foreach (string unit in new[]
                     {
                         "thread_pool", "scheduler", "parking_lot", "idle_accounting",
                         "task_scope", "runtime_memory", "runtime_diagnostics"
                     })
            {
                await WriteAsync(source, $"src/{unit}.cpp", "");
            }

            await WriteAsync(source, "src/task_graph.cpp", """
                                                           int count_tokens() {
                                                               struct { int tokens; } node{2};
                                                               int count = 0;
                                                               for (int token = 0; token < 3; ++token) {
                                                                   if (token >= node.tokens) break;
                                                                   ++count;
                                                               }
                                                               return count;
                                                           }
                                                           """);
            await WriteAsync(source, "tests/reference_graph_model_property_tests.cpp", """
                #include <cstdio>
                #include <fstream>
                int count_tokens();
                int main(int, char** argv) {
                    std::ofstream("children", std::ios::app) << argv[0] << '\n';
                    if (count_tokens() == 2) return 0;
                    std::puts("property failed: token count");
                    return 86;
                }
                """);
            await WriteAsync(source, "include/dagflow/detail/chase_lev_deque.hpp", """
                #if 0
                DAGFLOW_FUZZ_POINT(deque_before_publish);
                    bottom_.store(b + 1, std::memory_order_release);
                #endif
                """);
            await WriteAsync(source, "tests/weak_memory/model_support.hpp", "");
            await WriteAsync(source, "tests/weak_memory/deque_relacy_tests.cpp", """
                #include <cstdio>
                #include <fstream>
                #include <string_view>
                int main(int, char** argv) {
                    std::ofstream("children", std::ios::app) << argv[0] << ' ' << argv[1] << '\n';
                    bool baseline = std::string_view(argv[0]).ends_with("deque-baseline");
                    std::printf("WEAK_MEMORY_CONFIG %s search=sched_full context_bound=0 depth=5\n", argv[1]);
                    std::printf("WEAK_MEMORY_RESULT %s %s executions=1\n", argv[1], baseline ? "SUCCESS" : "DATA RACE");
                    return baseline ? 0 : 86;
                }
                """);
            await WriteAsync(relacy, "relacy/relacy.hpp", "");
            string children = Path.Combine(source, "children");
            (string Domain, string[] Options, string Compile, string Check, int Executions)[] domains =
            [
                ("mutation", ["--suite", "graph-drop-last-token"], "trial-00000001", "trial-00000011", 2),
                ("mutation", ["--suite", "queue"], "trial-00000001", "trial-00000002", 5),
                ("weak-memory", ["--protocol", "deque", "--relacy", relacy], "trial-00000003", "trial-00000004", 6)
            ];
            foreach ((string domain, string[] options, string compile, string check, int executions) in domains)
            {
                (string Point, string? Operation, CampaignRecoveryState State)[] boundaries =
                [
                    ("campaign-after-admission", null, CampaignRecoveryState.Admitted),
                    ("campaign-before-intent", compile, CampaignRecoveryState.CommittedOutcome),
                    ("campaign-after-intent", check, CampaignRecoveryState.UnknownExternalOutcome),
                    ("campaign-after-outcome", check, CampaignRecoveryState.CommittedOutcome),
                    ("campaign-after-result", null, CampaignRecoveryState.PublishedResult),
                    ("campaign-after-terminal", null, CampaignRecoveryState.Terminal)
                ];
                foreach ((string point, string? operation, CampaignRecoveryState state) in boundaries)
                {
                    string run = Path.Combine(root, Guid.NewGuid().ToString("N"));
                    string report = Path.Combine(run, "report.json");
                    string active = Path.Combine(run, CampaignTerminalEvidence.DirectoryName, "active-trial");
                    File.Delete(children);
                    await CampaignFaultFixture.InterruptAsync(fault, root,
                        [
                            "dagflow", domain, "run", "--source-dir", source, "--cxx", "c++", "--report", report,
                            .. options
                        ],
                        point, ct, operation, async () =>
                        {
                            CampaignRecoveryStatus busy =
                                await CampaignService.ResumeAsync(new(run, await File.ReadAllTextAsync(active, ct)),
                                    ct);
                            Check(busy.State == CampaignRecoveryState.InvalidEvidence,
                                "Concurrent recovery acquired an active writer.");
                        });
                    string id = await File.ReadAllTextAsync(active, ct);
                    CampaignRecoveryRequest request = new(run, id);
                    CampaignRecoveryStatus inspected = await CampaignService.InspectAsync(request, ct);
                    CampaignRecoveryState expected = point == "campaign-before-intent" && compile == "trial-00000001"
                        ? CampaignRecoveryState.Admitted
                        : state;
                    Check(inspected.State == expected, $"Unexpected {domain} state at {point}: {inspected}");
                    Check(!File.Exists(report), "Inspection or a pre-projection publication wrote the report.");
                    CampaignTrialEvidence.Snapshot before = await CampaignTrialEvidence.InspectAsync(run, id, null, ct);
                    if (state == CampaignRecoveryState.UnknownExternalOutcome)
                    {
                        if (domain == "mutation" && options[1] == "graph-drop-last-token")
                        {
                            await VerifyInterruptedRetentionAsync(Path.Combine(root, "retention-catalog"),
                                before.Directory, cli, ct);
                        }

                        CampaignRecoveryStatus blocked = await CampaignService.ResumeAsync(request, ct);
                        Check(blocked.State == CampaignRecoveryState.UnknownExternalOutcome &&
                              blocked.Operation == check &&
                              !File.Exists(children), "Unknown command was executed by recovery.");
                        continue;
                    }

                    if (point == "campaign-after-admission")
                    {
                        await CampaignFaultFixture.InterruptAsync(fault, root,
                            ["dagflow", "recovery", "resume", run, id], "campaign-before-intent", ct,
                            "trial-00000001", async () =>
                            {
                                CampaignRecoveryStatus busy = await CampaignService.ResumeAsync(request, ct);
                                Check(busy.State == CampaignRecoveryState.InvalidEvidence,
                                    "Two resume callers owned one trial.");
                            });
                        string input = Path.Combine(source, "include", "substituted.hpp");
                        await File.WriteAllTextAsync(input, "changed", ct);
                        CampaignRecoveryStatus changed = await CampaignService.ResumeAsync(request, ct);
                        Check(changed.State == CampaignRecoveryState.InvalidEvidence,
                            "Changed admitted inputs permitted a launch.");
                        File.Delete(input);
                    }

                    if (point == "campaign-after-outcome")
                    {
                        string log = Path.Combine(before.Directory, "logs", check + ".stdout");
                        byte[] bytes = await File.ReadAllBytesAsync(log, ct);
                        File.Delete(log);
                        Check(
                            (await CampaignService.InspectAsync(request, ct)).State ==
                            CampaignRecoveryState.InvalidEvidence,
                            "Missing committed output was accepted.");
                        await File.WriteAllBytesAsync(log, bytes, ct);
                        string executable = before.Commands[^1].Intent.Argv[0];
                        long length = new FileInfo(executable).Length;
                        await File.AppendAllTextAsync(executable, "changed", ct);
                        CampaignRecoveryStatus changed = await CampaignService.ResumeAsync(request, ct);
                        Check(changed.State == CampaignRecoveryState.InvalidEvidence,
                            "Changed executable permitted dispatch.");
                        await using FileStream stream = File.OpenWrite(executable);
                        stream.SetLength(length);
                    }

                    string json =
                        await CampaignFaultFixture.RunAsync(cli, root, ["dagflow", "recovery", "resume", run, id], ct);
                    using JsonDocument resumed = JsonDocument.Parse(json[(json.AsSpan().LastIndexOf('\n') + 1)..]);
                    Check(resumed.RootElement.GetProperty("state").GetString() == "Terminal" &&
                          resumed.RootElement.GetProperty("terminalStatus").GetString() == "succeeded", json);
                    CampaignTrialEvidence.Snapshot after = await CampaignTrialEvidence.InspectAsync(run, id, null, ct);
                    Check(before.Commands.Select(x => x.Digest()).SequenceEqual(after.Commands
                        .Take(before.Commands.Count)
                        .Select(x => x.Digest())), "Committed command identity changed during recovery.");
                    Check((await File.ReadAllLinesAsync(children, ct)).Length == executions,
                        "Committed child command ran twice.");
                    string authority = Path.Combine(run, CampaignTerminalEvidence.DirectoryName,
                        CampaignTerminalEvidence.FileName);
                    byte[] terminal = await File.ReadAllBytesAsync(authority, ct);
                    File.Delete(report);
                    _ = await CampaignFaultFixture.RunAsync(cli, root, ["dagflow", "recovery", "resume", run, id], ct);
                    byte[] current = await File.ReadAllBytesAsync(authority, ct);
                    Check(terminal.SequenceEqual(current) &&
                          (await File.ReadAllLinesAsync(children, ct)).Length == executions &&
                          File.Exists(report), "Recovery was not idempotent.");
                }

                Console.WriteLine($"{domain} {options[1]} passed process-termination recovery.");
            }

            string failedRun = Path.Combine(root, "protocol-compile-failure");
            string failedReport = Path.Combine(failedRun, "report.json");
            await CampaignFaultFixture.InterruptAsync(fault, root,
            [
                "dagflow", "mutation", "run", "--source-dir", source, "--suite", "graph-drop-last-token",
                "--cxx", "cmake", "--report", failedReport
            ], "campaign-after-outcome", ct, "trial-00000001");
            string failedId =
                await File.ReadAllTextAsync(
                    Path.Combine(failedRun, CampaignTerminalEvidence.DirectoryName, "active-trial"), ct);
            _ = await CampaignFaultFixture.RunAsync(cli, root, ["dagflow", "recovery", "resume", failedRun, failedId],
                ct);
            byte[] terminalFrame = await File.ReadAllBytesAsync(Path.Combine(failedRun,
                CampaignTerminalEvidence.DirectoryName,
                CampaignTerminalEvidence.FileName), ct);
            CampaignTerminalEvidence failed = CampaignTerminalEvidence.Decode(terminalFrame);
            Check(failed.Status == "failed" && failed.TrialJournal == failedId,
                "Observed protocol build failure lost its terminal identity.");
            MutationResultEvidence result =
                (await CMakeWorkflow.Campaigns.Mutation.MutationNativeDocuments.ReadAsync(failedRun, failed, null, ct))
                .Result;
            Check(result.Baseline is [{ Status: "BUILD_ERROR" }] && result.Mutants.Count == 0,
                "The resumed protocol build failure lost its typed observation.");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static async Task VerifyInterruptedRetentionAsync(string catalogPath, string trialDirectory, string cli,
        CancellationToken ct)
    {
        WorkspaceCatalog catalog = new(catalogPath);
        TenantId tenant = new(Guid.NewGuid());
        PrincipalId owner = new(Guid.NewGuid());
        WorkspaceId workspace = (await catalog.CreateAsync(Guid.NewGuid(), tenant, owner, "interrupted-trial", ct))
            .Descriptor.Id;
        string documents = Path.Combine(trialDirectory, "documents");
        WorkspaceStorageDomain domain = new(new(Guid.NewGuid()), WorkspaceStorageKind.Campaign, documents,
            "document-catalog-7",
            WorkspaceStorageCapabilities.Documents, tenant, owner, WorkspaceStorageMode.Dedicated, null);
        _ = await catalog.RegisterAsync(Guid.NewGuid(), workspace, new(1), new(Guid.NewGuid()), domain, ct);
        string database = Path.Combine(documents, "documents.sqlite");
        byte[] before = await File.ReadAllBytesAsync(database, ct);
        string json = await CampaignFaultFixture.RunAsync(cli, trialDirectory,
            ["workspace", "--catalog", catalogPath, "retention", "inspect", workspace.Value.ToString("D"), "--offline"],
            ct);
        using JsonDocument result = JsonDocument.Parse(json);
        JsonElement observation = result.RootElement;
        JsonElement analysis = observation.GetProperty("analysis");
        Check(observation.GetProperty("consistency").GetString() == "Offline" &&
              !analysis.GetProperty("complete").GetBoolean() &&
              observation.GetProperty("roots").EnumerateArray().Any(item =>
                  item.GetProperty("root").GetProperty("protection").GetString() == "Unresolved") &&
              analysis.GetProperty("resources").EnumerateArray().All(item =>
                  item.GetProperty("classification").GetString() != "UnreachableInVerifiedScope"), json);
        byte[] after = await File.ReadAllBytesAsync(database, ct);
        Check(before.AsSpan().SequenceEqual(after), "Inspecting the interrupted trial changed its Document Store.");
    }

    private static Task WriteAsync(string root, string relative, string text)
    {
        string path = Path.Combine(root, relative);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return File.WriteAllTextAsync(path, text);
    }

    private static void Check(bool success, string reason)
    {
        if (!success)
        {
            throw new UnreachableException(reason);
        }
    }
}