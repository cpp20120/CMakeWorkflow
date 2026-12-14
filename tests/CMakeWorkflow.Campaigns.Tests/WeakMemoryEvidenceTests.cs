using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Campaigns.Mutation;
using CMakeWorkflow.Campaigns.WeakMemory;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Core;

internal static class WeakMemoryEvidenceTests
{
    private static WeakMemoryDefinitionEvidence Definition(string source) =>
        new(source, "deque", source, "c++", 30, null,
        [
            new("deque/baseline/publication", ["SUCCESS"]),
            new("deque/deque-relax-publication/publication", ["USER ASSERT FAILED", "DATA RACE"])
        ]);

    private static WeakMemoryObservations Observations()
    {
        WeakMemoryObservations observed = new() { RelacyRevision = "unknown", CompilerVersion = "fixture" };
        observed.Sources.Add("include/deque.hpp", new string('a', 64));
        observed.Checks.Add(new("deque/baseline/publication", "baseline", true, "SUCCESS", ["SUCCESS"], 0, 0,
            "sched_full", 0, 200, "deque-baseline.hpp", "baseline", false));
        observed.Checks.Add(new("deque/deque-relax-publication/publication", "counterexample", true, "DATA RACE",
            ["USER ASSERT FAILED", "DATA RACE"], 86, 17, "sched_bound", 2, 200, "deque-deque-relax-publication.hpp",
            "mutant", false));
        return observed;
    }

    internal static void Codec()
    {
        WeakMemoryDefinitionEvidence definition = Definition("source");
        byte[] admitted = definition.Encode();
        Check(admitted.AsSpan().SequenceEqual(WeakMemoryDefinitionEvidence.Decode(admitted).Encode()),
            "Definition roundtrip.");
        WeakMemoryObservations observed = Observations();
        WeakMemoryResultEvidence result = observed.Result(Guid.NewGuid().ToString("N"), new string('b', 64),
            "succeeded",
            MutationNativeRun.Hash(observed.Project(definition)));
        Check(!observed.Project(definition).AsSpan().Contains((byte)'\r'), "Projection must use LF on every OS.");
        Check(WeakMemoryNativeDocuments.MatchesProjection(definition, result with
        {
            ReportSha256 = MutationNativeRun.Hash(WeakMemoryObservations.Project(definition, result, "\r\n"))
        }), "Previously emitted Windows projection identity was rejected.");
        result.VerifyPlan(definition, historical: false);
        byte[] frame = result.Encode();
        WeakMemoryResultEvidence decoded = WeakMemoryResultEvidence.Decode(frame);
        Check(frame.AsSpan().SequenceEqual(decoded.Encode()) && decoded.Checks[0].Executions == 0 &&
              decoded.Checks[0].ContextBound == 0 &&
              decoded.Checks[1].Expected.SequenceEqual(["USER ASSERT FAILED", "DATA RACE"]),
            "Result roundtrip lost exact observations.");
        WeakMemoryResultEvidence failed = result with
        {
            Status = "failed",
            Checks =
            [
                result.Checks[0] with
                {
                    MatchedExpectation = false, Status = "NO_CHECKER_RESULT", Executions = null, Search = null,
                    ContextBound = null, Depth = null, TimedOut = true
                }
            ]
        };
        WeakMemoryCheckEvidence absent = WeakMemoryResultEvidence.Decode(failed.Encode()).Checks.Single();
        Check(
            absent.Executions is null && absent.ContextBound is null && absent.Depth is null && absent.TimedOut == true,
            "Absent checker counters became zero.");
        Reject(() => (result with { Checks = [result.Checks[0], result.Checks[0]] }).Encode());
        Reject(() => (result with { Checks = [result.Checks[0] with { TimedOut = true }] }).Encode());
        Reject(() =>
        {
            (result with { Checks = [result.Checks[0]] }).VerifyPlan(definition, historical: false);
            return [];
        });
        Reject(() =>
        {
            (result with { Checks = [result.Checks[1], result.Checks[0]] }).VerifyPlan(definition, historical: false);
            return [];
        });
        DateTimeOffset now = DateTimeOffset.UtcNow;
        CampaignTerminalEvidence terminal =
            new("weak-memory", "report.json", result.ReportSha256, now, now, "succeeded")
            {
                TrialJournal = result.TrialJournal,
                TrialEvidenceSha256 = new string('c', 64),
                DefinitionDocumentId = result.DefinitionDocumentId,
                DefinitionBlobId = new string('d', 64),
                ResultDocumentId = new string('e', 64),
                ResultBlobId = new string('f', 64)
            };
        Check(CampaignTerminalEvidence.Decode(terminal.Encode()) == terminal, "Weak-memory terminal roundtrip.");
        Reject(() => (terminal with { DefinitionDocumentId = null, DefinitionBlobId = null }).Encode());
        Console.WriteLine("Weak-memory native codec and admission prefix checks passed.");
    }

    internal static async Task RunAsync(string root)
    {
        Codec();
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(2));
        CancellationToken ct = deadline.Token;
        string run = Directory.CreateDirectory(Path.Combine(root, "native-weak-memory")).FullName;
        string reportPath = Path.Combine(run, "report.json");
        string marker = Path.Combine(run, CampaignTerminalEvidence.DirectoryName, CampaignTerminalEvidence.FileName);
        WeakMemoryDefinitionEvidence definition = Definition(run);
        CampaignTerminalEvidence first = await FreshAsync();
        File.Delete(reportPath);
        await CampaignTrialEvidence.VerifyAsync(run, first, null, ct);
        (WeakMemoryDefinitionEvidence _, WeakMemoryResultEvidence result) =
            await WeakMemoryNativeDocuments.ReadAsync(run, first, null, ct);
        Check(result.Checks.Count == 2 && result.Checks[0].Executions == 0, "Native weak-memory read requires JSON.");
        string blob = MutationNativeDocuments.BlobPath(run, first.TrialJournal!, first.ResultBlobId!);
        byte[] original = await File.ReadAllBytesAsync(blob, ct);
        await File.AppendAllTextAsync(blob, " ", ct);
        await RejectAsync(() => WeakMemoryNativeDocuments.ReadAsync(run, first, null, ct));
        await File.WriteAllBytesAsync(blob, original, ct);
        CampaignTerminalEvidence second = await FreshAsync();
        Check(first.TrialJournal != second.TrialJournal, "Weak-memory invocation reused immutable roots.");
        _ = await WeakMemoryNativeDocuments.ReadAsync(run, first, null, ct);
        _ = await WeakMemoryNativeDocuments.ReadAsync(run, second, null, ct);

        string legacy = Directory.CreateDirectory(Path.Combine(root, "legacy-weak-memory")).FullName;
        string legacyReport = Path.Combine(legacy, "report.json");
        string legacyMarker = Path.Combine(legacy, CampaignTerminalEvidence.DirectoryName,
            CampaignTerminalEvidence.FileName);
        WeakMemoryDefinitionEvidence historicalDefinition = Definition(legacy) with { Plan = [] };
        CampaignTrialEvidence historical = CampaignTrialEvidence.Begin(legacy, "weak-memory", legacyReport,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["source"] = legacy,
                ["protocol"] = "deque",
                ["relacy"] = legacy,
                ["compiler"] = "c++",
                ["timeoutSeconds"] = "30",
                ["mutant"] = null
            });
        await ObserveAsync(historical, legacy, ct);
        byte[] publicReport = Observations().Project(historicalDefinition);
        await File.WriteAllBytesAsync(legacyReport, publicReport, ct);
        CampaignTerminalEvidence old = await historical.SealAsync(new("weak-memory", "report.json",
            MutationNativeRun.Hash(publicReport),
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "succeeded"));
        byte[] oldBytes = old.Encode();
        await File.WriteAllBytesAsync(legacyMarker, oldBytes, ct);
        string plan = legacy + ".plan";
        string approval = await MutationStorageMigration.PlanAsync(legacy, plan, "weak-memory", ct);
        string backup = legacy + ".backup";
        await RejectAsync(() => MutationStorageMigration.ApplyAsync(legacy, plan, new string('0', 64), backup,
            "weak-memory", static _ => Task.CompletedTask, ct));
        await InterruptAsync("weak-memory-migration-before-commit");
        byte[] beforeCommit = await File.ReadAllBytesAsync(legacyMarker, ct);
        Check(oldBytes.AsSpan().SequenceEqual(beforeCommit), "Precommit failure replaced authority.");
        await InterruptAsync("weak-memory-migration-after-commit");
        CampaignTerminalEvidence migrated =
            CampaignTerminalEvidence.Decode(await File.ReadAllBytesAsync(legacyMarker, ct));
        Check(migrated.HistoricalTerminalSha256 == MutationNativeRun.Hash(oldBytes) &&
              migrated.TrialJournal == old.TrialJournal &&
              migrated.TrialEvidenceSha256 == old.TrialEvidenceSha256 && migrated.ReportSha256 == old.ReportSha256,
            "Historical identities changed.");
        File.Delete(legacyReport);
        await MutationStorageMigration.ApplyAsync(legacy, plan, approval, backup, "weak-memory",
            static _ => Task.CompletedTask, ct);
        (WeakMemoryDefinitionEvidence input, WeakMemoryResultEvidence output) =
            await WeakMemoryNativeDocuments.ReadAsync(legacy, migrated, null, ct);
        Check(input.Plan.Count == 0 && output.Checks.Count == 2 && output.Checks.All(item => item.TimedOut is null),
            "Historical migration fabricated a plan or unknown timeout flags.");
        Console.WriteLine("Weak-memory native publication and historical migration checks passed.");

        async Task<CampaignTerminalEvidence> FreshAsync()
        {
            int code = await MutationNativeRun.RunWeakMemoryAsync(reportPath, definition, Observations(),
                async trials =>
                {
                    await ObserveAsync(trials, run, ct);
                    return 0;
                }, ct);
            Check(code == 0, "Native weak-memory fixture failed.");
            return CampaignTerminalEvidence.Decode(await File.ReadAllBytesAsync(marker, ct));
        }

        async Task InterruptAsync(string point)
        {
            try
            {
                await MutationStorageMigration.ApplyAsync(legacy, plan, approval, backup, "weak-memory",
                    seen => seen == point ? throw new OperationCanceledException(point) : Task.CompletedTask, ct);
            }
            catch (OperationCanceledException exception) when (exception.Message == point)
            {
                return;
            }

            throw new InvalidOperationException("Weak-memory migration missed fault boundary: " + point);
        }
    }

    private static async Task ObserveAsync(CampaignTrialEvidence trials, string run, CancellationToken ct)
    {
        CommandResult command =
            await trials.RunAsync("cmake", ["-E", "echo", "observed"], run, TimeSpan.FromSeconds(30), null, ct);
        Check(command.ExitCode == 0, "Fixture command failed.");
    }

    private static void Reject(Func<byte[]> action)
    {
        try
        {
            _ = action();
        }
        catch (InvalidDataException)
        {
            return;
        }

        throw new InvalidOperationException("Invalid weak-memory codec input accepted.");
    }

    private static async Task RejectAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (InvalidDataException)
        {
            return;
        }

        throw new InvalidOperationException("Invalid weak-memory evidence accepted.");
    }

    private static void Check(bool success, string message)
    {
        if (!success)
        {
            throw new InvalidOperationException(message);
        }
    }
}