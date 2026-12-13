using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Campaigns.Mutation;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Core;

internal static class QueueMutationEvidenceTests
{
    private static QueueMutationDefinitionEvidence Definition(string source) =>
        new(source, "c++", "123", 48, 36, 30, new string('a', 64), new string('b', 64));

    private static QueueMutationObservations Observations()
    {
        QueueMutationObservations value = new();
        value.Results.AddRange([
            new("baseline", "PASS", "baseline\n"),
            new("discard-push-payload", "KILLED(assertion)", "first\n"),
            new("discard-pop-payload", "KILLED(assertion)", "second\n"),
            new("lie-about-full-push", "KILLED(assertion)", "third\n"),
            new("lie-about-successful-pop", "KILLED(assertion)", "last\n")
        ]);
        return value;
    }

    internal static void Codec()
    {
        QueueMutationDefinitionEvidence definition = Definition("source");
        Check(QueueMutationDefinitionEvidence.Decode(definition.Encode()) == definition,
            "Queue definition roundtrip failed.");
        QueueMutationObservations observed = Observations();
        QueueMutationResultEvidence result = new(Guid.NewGuid().ToString("N"), new string('c', 64), "succeeded",
            MutationNativeRun.Hash(QueueMutationObservations.Project(definition, observed.Results)), observed.Results,
            null);
        Check(!QueueMutationObservations.Project(definition, observed.Results).AsSpan().Contains((byte)'\r'),
            "Queue projection must use LF on every OS.");
        Check(QueueMutationNativeDocuments.MatchesProjection(definition, result with
        {
            ReportSha256 =
            MutationNativeRun.Hash(QueueMutationObservations.Project(definition, observed.Results, "\r\n"))
        }), "Previously emitted Windows queue projection identity was rejected.");
        byte[] bytes = result.Encode();
        QueueMutationResultEvidence decoded = QueueMutationResultEvidence.Decode(bytes);
        Check(bytes.AsSpan().SequenceEqual(decoded.Encode()) && decoded.Observations.SequenceEqual(observed.Results),
            "Queue result roundtrip lost observation order or output.");
        Reject(() => (definition with { SourceTextSha256 = null }).Encode());
        Reject(() => (definition with { TimeoutSeconds = 0 }).Encode());
        Reject(() => (result with { Observations = [result.Observations[1], result.Observations[0]] }).Encode());
        Reject(() => (result with { Observations = [result.Observations[0]] }).Encode());
        Reject(() =>
            (result with
            {
                Observations = [.. result.Observations.Take(4), result.Observations[4] with { Status = "PASS" }]
            }).Encode());
        QueueMutationResultEvidence compile = result with
        {
            Status = "failed",
            Observations = [],
            CompileFailure = new("baseline", 1, false, "compiler error")
        };
        Check(QueueMutationResultEvidence.Decode(compile.Encode()).CompileFailure == compile.CompileFailure,
            "Observed compiler failure was lost.");
        Reject(() => (compile with { CompileFailure = new("baseline", 0, false, "") }).Encode());
        CampaignTerminalEvidence terminal = new("mutation", "report.json", result.ReportSha256,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "succeeded")
        {
            IsQueueMutation = true,
            TrialJournal = result.TrialJournal,
            TrialEvidenceSha256 = new string('c', 64),
            DefinitionDocumentId = result.DefinitionDocumentId,
            DefinitionBlobId = new string('d', 64),
            ResultDocumentId = new string('e', 64),
            ResultBlobId = new string('f', 64)
        };
        Check(CampaignTerminalEvidence.Decode(terminal.Encode()) == terminal &&
              !terminal.Encode().AsSpan().SequenceEqual((terminal with { IsQueueMutation = false }).Encode()),
            "Queue terminal subtype was lost or aliases v5.");
        Reject(() => (terminal with { Campaign = "fuzz" }).Encode());
        Console.WriteLine("Queue mutation native codec checks passed.");
    }

    internal static async Task RunAsync(string root)
    {
        Codec();
        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(2));
        CancellationToken ct = deadline.Token;
        string run = Directory.CreateDirectory(Path.Combine(root, "native-queue-mutation")).FullName;
        string reportPath = Path.Combine(run, "report.json");
        string marker = Path.Combine(run, CampaignTerminalEvidence.DirectoryName, CampaignTerminalEvidence.FileName);
        QueueMutationDefinitionEvidence definition = Definition(run);
        CampaignTerminalEvidence first = await FreshAsync();
        Check(
            first.IsQueueMutation && MutationNativeRun.Hash(await File.ReadAllBytesAsync(reportPath, ct)) ==
            first.ReportSha256,
            "Queue projection or terminal subtype changed.");
        File.Delete(reportPath);
        await CampaignTrialEvidence.VerifyAsync(run, first, null, ct);
        (QueueMutationDefinitionEvidence input, QueueMutationResultEvidence output) =
            await QueueMutationNativeDocuments.ReadAsync(run, first, null, ct);
        Check(input == definition && output.Observations.SequenceEqual(Observations().Results),
            "Queue native read requires its projection.");
        await RejectAsync(() => MutationNativeDocuments.ReadAsync(run, first, null, ct));
        string blob = MutationNativeDocuments.BlobPath(run, first.TrialJournal!, first.ResultBlobId!);
        byte[] original = await File.ReadAllBytesAsync(blob, ct);
        byte[] changed = [.. original];
        changed[^1] ^= 1;
        await File.WriteAllBytesAsync(blob, changed, ct);
        await RejectAsync(() => QueueMutationNativeDocuments.ReadAsync(run, first, null, ct));
        await File.WriteAllBytesAsync(blob, original, ct);
        CampaignTerminalEvidence second = await FreshAsync();
        Check(first.TrialJournal != second.TrialJournal, "Queue mutation reused immutable trial roots.");
        _ = await QueueMutationNativeDocuments.ReadAsync(run, first, null, ct);
        _ = await QueueMutationNativeDocuments.ReadAsync(run, second, null, ct);

        string legacy = Directory.CreateDirectory(Path.Combine(root, "legacy-queue-mutation")).FullName;
        string legacyReport = Path.Combine(legacy, "report.json");
        string legacyMarker = Path.Combine(legacy, CampaignTerminalEvidence.DirectoryName,
            CampaignTerminalEvidence.FileName);
        QueueMutationDefinitionEvidence legacyDefinition =
            Definition(legacy) with { CatalogSha256 = null, SourceTextSha256 = null };
        QueueMutationObservations observed = Observations();
        CampaignTrialEvidence historical = CampaignTrialEvidence.Begin(legacy, "mutation", legacyReport,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["source"] = legacy,
                ["suite"] = "queue",
                ["compiler"] = "c++",
                ["seed"] = "123",
                ["cases"] = "48",
                ["steps"] = "36",
                ["timeoutSeconds"] = "30"
            });
        await ObserveAsync(historical, legacy, ct);
        byte[] projection = QueueMutationObservations.Project(legacyDefinition, observed.Results);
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
        Check(oldBytes.AsSpan().SequenceEqual(beforeCommit), "Queue precommit interruption changed authority.");
        await InterruptAsync("mutation-migration-after-commit");
        CampaignTerminalEvidence migrated =
            CampaignTerminalEvidence.Decode(await File.ReadAllBytesAsync(legacyMarker, ct));
        Check(migrated.IsQueueMutation && migrated.HistoricalTerminalSha256 == MutationNativeRun.Hash(oldBytes) &&
              migrated.TrialJournal == old.TrialJournal && migrated.TrialEvidenceSha256 == old.TrialEvidenceSha256 &&
              migrated.ReportSha256 == old.ReportSha256, "Queue migration changed historical identities.");
        File.Delete(legacyReport);
        await MutationStorageMigration.ApplyAsync(legacy, plan, approval, backup, static _ => Task.CompletedTask, ct);
        (QueueMutationDefinitionEvidence migratedDefinition, QueueMutationResultEvidence migratedResult) =
            await QueueMutationNativeDocuments.ReadAsync(legacy, migrated, null, ct);
        Check(migratedDefinition == legacyDefinition && migratedResult.Observations.SequenceEqual(observed.Results) &&
              migratedResult.CompileFailure is null, "Queue migration changed or invented observations.");
        // The real production queue path observes a compiler failure before any baseline result.
        string failedRun = Directory.CreateDirectory(Path.Combine(root, "queue-compile-failure")).FullName;
        string header = Path.Combine(failedRun, "include/dagflow/detail/ring_mpmc.hpp");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(header)!);
        await File.WriteAllTextAsync(header, "// queue compiler failure fixture", ct);
        string failedReport = Path.Combine(failedRun, "report.json");
        int failedCode = await CMakeWorkflow.Campaigns.CampaignService.MutationAsync(
            new(failedRun, "queue", "cmake", "123", 48, 36, 30, failedReport), ct);
        CampaignTerminalEvidence failed = CampaignTerminalEvidence.Decode(await File.ReadAllBytesAsync(Path.Combine(
            failedRun,
            CampaignTerminalEvidence.DirectoryName, CampaignTerminalEvidence.FileName), ct));
        await CampaignTrialEvidence.VerifyAsync(failedRun, failed, null, ct);
        QueueMutationResultEvidence failure =
            (await QueueMutationNativeDocuments.ReadAsync(failedRun, failed, null, ct)).Result;
        Check(failedCode == 2 && failed.Status == "failed" && failure.Observations.Count == 0 &&
              failure.CompileFailure is { Name: "baseline" },
            "Production queue compiler failure lost native evidence.");
        Console.WriteLine("Queue mutation native publication and historical migration checks passed.");

        async Task<CampaignTerminalEvidence> FreshAsync()
        {
            QueueMutationObservations fresh = Observations();
            int code = await MutationNativeRun.RunQueueAsync(reportPath, definition, fresh, async trials =>
            {
                await ObserveAsync(trials, run, ct);
                return 0;
            }, ct);
            Check(code == 0, "Queue native fixture failed.");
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

            throw new InvalidOperationException("Queue migration missed fault boundary: " + point);
        }
    }

    private static async Task ObserveAsync(CampaignTrialEvidence trials, string run, CancellationToken ct)
    {
        CommandResult observed =
            await trials.RunAsync("cmake", ["-E", "echo", "observed"], run, TimeSpan.FromSeconds(30), null, ct);
        Check(observed.ExitCode == 0, "Queue trial fixture did not execute.");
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

        throw new InvalidOperationException("Invalid queue codec input accepted.");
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

        throw new InvalidOperationException("Invalid queue evidence accepted.");
    }

    private static void Check(bool success, string message)
    {
        if (!success)
        {
            throw new InvalidOperationException(message);
        }
    }
}