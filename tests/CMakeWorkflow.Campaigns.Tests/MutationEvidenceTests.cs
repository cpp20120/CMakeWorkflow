using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Campaigns.Mutation;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Core;

internal static class MutationEvidenceTests
{
    private static MutationDefinitionEvidence Definition(string source) =>
        new(source, "all", "c++", "123", 48, 36, 30, new string('a', 64));

    private static MutationObservations Observations()
    {
        MutationObservations value = new();
        value.Baseline.Add(new("graph", "PASS", "baseline\n"));
        value.Mutants.Add(new("graph-drop", "graph", "task_graph", "KILLED(property)", 0.125, "property failed:\n"));
        return value;
    }

    internal static void Codec()
    {
        MutationDefinitionEvidence definition = Definition("source");
        byte[] frame = definition.Encode();
        Check(MutationDefinitionEvidence.Decode(frame) == definition, "Mutation definition roundtrip failed.");
        MutationObservations observations = Observations();
        MutationResultEvidence result = new(Guid.NewGuid().ToString("N"), new string('b', 64), "succeeded",
            MutationNativeRun.Hash(observations.Project(definition)), observations.Baseline, observations.Mutants);
        byte[] encoded = result.Encode();
        MutationResultEvidence decoded = MutationResultEvidence.Decode(encoded);
        Check(encoded.AsSpan().SequenceEqual(decoded.Encode()) && decoded.Mutants.Single().Seconds == 0.125 &&
              decoded.Mutants.Single().Output == "property failed:\n", "Mutation result roundtrip lost observations.");
        Reject(() => (definition with { Suite = "queue" }).Encode());
        Reject(() => (definition with { TimeoutSeconds = 0 }).Encode());
        Reject(() => (result with { Mutants = [result.Mutants[0], result.Mutants[0]] }).Encode());
        Reject(() => (result with { Mutants = [result.Mutants[0] with { Seconds = double.NaN }] }).Encode());
        Reject(() => (result with { Mutants = [result.Mutants[0] with { Status = "SURVIVED" }] }).Encode());
        Reject(() => (result with { Mutants = [result.Mutants[0] with { Model = "unobserved" }] }).Encode());
        CampaignTerminalEvidence terminal = new("mutation", "report.json", result.ReportSha256,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "succeeded")
        {
            TrialJournal = result.TrialJournal,
            TrialEvidenceSha256 = new string('c', 64),
            DefinitionDocumentId = result.DefinitionDocumentId,
            DefinitionBlobId = new string('d', 64),
            ResultDocumentId = new string('e', 64),
            ResultBlobId = new string('f', 64)
        };
        Check(CampaignTerminalEvidence.Decode(terminal.Encode()) == terminal, "Mutation terminal v5 roundtrip failed.");
        Reject(() => (terminal with { DefinitionDocumentId = null, DefinitionBlobId = null }).Encode());
        Console.WriteLine("Protocol mutation native codec checks passed.");
    }

    internal static async Task RunAsync(string root)
    {
        Codec();
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(2));
        CancellationToken ct = deadline.Token;
        string run = Directory.CreateDirectory(Path.Combine(root, "native-mutation")).FullName;
        string reportPath = Path.Combine(run, "report.json");
        string marker = Path.Combine(run, CampaignTerminalEvidence.DirectoryName, CampaignTerminalEvidence.FileName);
        MutationDefinitionEvidence definition = Definition(run);
        CampaignTerminalEvidence first = await FreshAsync();
        byte[] originalProjection = await File.ReadAllBytesAsync(reportPath, ct);
        Check(MutationNativeRun.Hash(originalProjection) == first.ReportSha256,
            "Mutation public report differs from terminal hash.");
        File.Delete(reportPath);
        await CampaignTrialEvidence.VerifyAsync(run, first, null, ct);
        (MutationDefinitionEvidence input, MutationResultEvidence output) =
            await MutationNativeDocuments.ReadAsync(run, first, null, ct);
        Check(input == definition && output.Mutants.Single().Status == "KILLED(property)",
            "Native mutation needs its JSON projection.");
        string blob = MutationNativeDocuments.BlobPath(run, first.TrialJournal!, first.ResultBlobId!);
        byte[] resultBytes = await File.ReadAllBytesAsync(blob, ct);
        byte[] changed = [.. resultBytes];
        changed[^1] ^= 1;
        await File.WriteAllBytesAsync(blob, changed, ct);
        await RejectAsync(() => MutationNativeDocuments.ReadAsync(run, first, null, ct));
        await File.WriteAllBytesAsync(blob, resultBytes, ct);
        CampaignTerminalEvidence second = await FreshAsync();
        Check(first.TrialJournal != second.TrialJournal, "Repeated campaign reused immutable invocation roots.");
        _ = await MutationNativeDocuments.ReadAsync(run, first, null, ct);
        _ = await MutationNativeDocuments.ReadAsync(run, second, null, ct);

        string legacy = Directory.CreateDirectory(Path.Combine(root, "legacy-mutation")).FullName;
        string legacyReport = Path.Combine(legacy, "report.json");
        string legacyMarker = Path.Combine(legacy, CampaignTerminalEvidence.DirectoryName,
            CampaignTerminalEvidence.FileName);
        MutationDefinitionEvidence legacyDefinition = Definition(legacy) with { CatalogSha256 = null };
        MutationObservations observed = Observations();
        CampaignTrialEvidence historical = CampaignTrialEvidence.Begin(legacy, "mutation", legacyReport,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["source"] = legacy,
                ["suite"] = "all",
                ["compiler"] = "c++",
                ["seed"] = "123",
                ["cases"] = "48",
                ["steps"] = "36",
                ["timeoutSeconds"] = "30"
            });
        await ObserveAsync(historical, legacy, ct);
        byte[] projection = observed.Project(legacyDefinition);
        await File.WriteAllBytesAsync(legacyReport, projection, ct);
        CampaignTerminalEvidence old = await historical.SealAsync(new("mutation", "report.json",
            MutationNativeRun.Hash(projection),
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "succeeded"));
        byte[] oldBytes = old.Encode();
        await File.WriteAllBytesAsync(legacyMarker, oldBytes, ct);
        string plan = legacy + ".plan";
        string approval = await MutationStorageMigration.PlanAsync(legacy, plan, ct);
        string backup = legacy + ".backup";
        await RejectAsync(() => MutationStorageMigration.ApplyAsync(legacy, plan, new string('0', 64), backup,
            static _ => Task.CompletedTask, ct));
        await InterruptAsync("mutation-migration-before-commit");
        byte[] beforeCommit = await File.ReadAllBytesAsync(legacyMarker, ct);
        Check(oldBytes.AsSpan().SequenceEqual(beforeCommit), "Precommit interruption changed authority.");
        await InterruptAsync("mutation-migration-after-commit");
        CampaignTerminalEvidence migrated =
            CampaignTerminalEvidence.Decode(await File.ReadAllBytesAsync(legacyMarker, ct));
        Check(migrated.HistoricalTerminalSha256 == MutationNativeRun.Hash(oldBytes) &&
              migrated.TrialJournal == old.TrialJournal &&
              migrated.TrialEvidenceSha256 == old.TrialEvidenceSha256 && migrated.ReportSha256 == old.ReportSha256,
            "Mutation migration changed historical identities.");
        File.Delete(legacyReport);
        await MutationStorageMigration.ApplyAsync(legacy, plan, approval, backup, static _ => Task.CompletedTask, ct);
        await CampaignTrialEvidence.VerifyAsync(legacy, migrated, null, ct);
        (MutationDefinitionEvidence migratedDefinition, MutationResultEvidence migratedResult) =
            await MutationNativeDocuments.ReadAsync(legacy, migrated, null, ct);
        Check(migratedDefinition == legacyDefinition && migratedResult.Mutants.Single() == observed.Mutants.Single(),
            "Historical mutation migration changed observations.");
        Console.WriteLine("Protocol mutation native publication and historical migration checks passed.");

        async Task<CampaignTerminalEvidence> FreshAsync()
        {
            MutationObservations fresh = Observations();
            int code = await MutationNativeRun.RunAsync(reportPath, definition, fresh, async trials =>
            {
                await ObserveAsync(trials, run, ct);
                return 0;
            }, ct);
            Check(code == 0, "Mutation native fixture failed.");
            return CampaignTerminalEvidence.Decode(await File.ReadAllBytesAsync(marker, ct));
        }

        async Task InterruptAsync(string point)
        {
            try
            {
                await MutationStorageMigration.ApplyAsync(legacy, plan, approval, backup,
                    seen => seen == point ? throw new OperationCanceledException(point) : Task.CompletedTask, ct);
            }
            catch (OperationCanceledException exception) when (exception.Message == point)
            {
                return;
            }

            throw new InvalidOperationException("Mutation migration missed fault boundary: " + point);
        }
    }

    private static async Task ObserveAsync(CampaignTrialEvidence trials, string run, CancellationToken ct)
    {
        CommandResult observed =
            await trials.RunAsync("cmake", ["-E", "echo", "observed"], run, TimeSpan.FromSeconds(30), null, ct);
        Check(observed.ExitCode == 0, "Mutation trial fixture did not execute.");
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

        throw new InvalidOperationException("Invalid mutation codec input accepted.");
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

        throw new InvalidOperationException("Invalid mutation evidence accepted.");
    }

    private static void Check(bool success, string message)
    {
        if (!success)
        {
            throw new InvalidOperationException(message);
        }
    }
}