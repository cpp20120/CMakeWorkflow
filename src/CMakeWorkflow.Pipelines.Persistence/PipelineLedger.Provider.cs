using System.Globalization;
using Microsoft.Data.Sqlite;

namespace CMakeWorkflow.Pipelines.Persistence;

public sealed partial class PipelineLedger
{
    private const string ProviderSchema = """
                                          CREATE TABLE pipeline_provider_attempts (
                                              operation_id TEXT NOT NULL,
                                              stage_id TEXT NOT NULL,
                                              run_id INTEGER NOT NULL CHECK(run_id>0),
                                              run_attempt INTEGER NOT NULL CHECK(run_attempt>0),
                                              PRIMARY KEY(operation_id,stage_id),
                                              FOREIGN KEY(operation_id,stage_id) REFERENCES pipeline_stages(operation_id,stage_id)
                                          ) STRICT, WITHOUT ROWID;
                                          """;

    private static void InsertProviderAttempt(SqliteConnection connection, string operation, string stage,
        PipelineProviderAttempt pinned, SqliteTransaction tx)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
                              INSERT INTO pipeline_provider_attempts(operation_id,stage_id,run_id,run_attempt)
                              VALUES($operation,$stage,$run,$attempt);
                              """;
        Add(command, "$operation", operation);
        Add(command, "$stage", stage);
        Add(command, "$run", pinned.RunId);
        Add(command, "$attempt", pinned.RunAttempt);
        _ = command.ExecuteNonQuery();
    }

    private static string ProviderReference(PipelineDocument document, string stageId, PipelineProviderAttempt pinned)
    {
        PipelineGitHubActionsStage github = GitHubDefinition(document, stageId);
        return pinned.RunId <= 0 ||
               (github.Mode == "attach"
                   ? pinned.RunId != github.RunId || pinned.RunAttempt != github.RunAttempt
                   : pinned.RunAttempt != 1)
            ? throw new InvalidDataException("Persisted GitHub attempt differs from the admitted pipeline.")
            : string.Create(CultureInfo.InvariantCulture,
                $"github:{github.Repository}:{github.Workflow}:{pinned.RunId}:{pinned.RunAttempt}:{github.ExpectedHeadSha}");
    }

    private static PipelineProviderAttempt ReadHistoricalProvider(PipelineDocument document, string stageId,
        string reference)
    {
        PipelineGitHubActionsStage github = GitHubDefinition(document, stageId);
        PipelineProviderAttempt pinned;
        if (github.Mode == "attach")
        {
            pinned = new(github.RunId, github.RunAttempt);
        }
        else
        {
            string prefix = $"github:{github.Repository}:{github.Workflow}:";
            string suffix = $":1:{github.ExpectedHeadSha}";
            if (!reference.StartsWith(prefix, StringComparison.Ordinal) ||
                !reference.EndsWith(suffix, StringComparison.Ordinal) ||
                reference.Length <= prefix.Length + suffix.Length ||
                !long.TryParse(reference.AsSpan(prefix.Length, reference.Length - prefix.Length - suffix.Length),
                    NumberStyles.None, CultureInfo.InvariantCulture, out long run))
            {
                throw new InvalidDataException("Invalid historical GitHub dispatch binding.");
            }

            pinned = new(run, 1);
        }

        return ProviderReference(document, stageId, pinned) == reference
            ? pinned
            : throw new InvalidDataException("Historical GitHub reference differs from the native attempt.");
    }

    private static PipelineGitHubActionsStage GitHubDefinition(PipelineDocument document, string stageId) =>
        document.Stages.SingleOrDefault(stage => stage.Id == stageId)?.GitHubActions
        ?? throw new InvalidDataException("Pipeline provider attempt does not name a GitHub stage.");
}