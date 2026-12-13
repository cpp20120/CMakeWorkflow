namespace CMakeWorkflow.Core.Persistence;

internal static class DocumentCatalogSchema
{
    private const string Prefix = """
                                  CREATE TABLE documents (
                                      id TEXT PRIMARY KEY NOT NULL CHECK(length(id)=64),
                                      codec INTEGER NOT NULL CHECK(codec IN (
                                  """;

    private const string Columns = """
                                   )),
                                       schema_version INTEGER NOT NULL,
                                       blob TEXT NOT NULL CHECK(length(blob)=64),
                                       canonical TEXT CHECK(canonical IS NULL OR length(canonical)=64),
                                       stored_length INTEGER NOT NULL CHECK(stored_length BETWEEN 1 AND 16777224),
                                       CHECK((codec=1 AND schema_version IN (1,2) AND canonical IS NULL)
                                           OR (codec=2 AND schema_version=2 AND canonical IS NOT NULL)
                                   """;

    private const string Suffix = """
                                  )
                                  ) STRICT;
                                  CREATE INDEX documents_by_blob ON documents(blob);
                                  CREATE TABLE retention (
                                      role INTEGER NOT NULL CHECK(role IN (1,2)),
                                      name TEXT NOT NULL,
                                      document TEXT NOT NULL REFERENCES documents(id) ON DELETE RESTRICT,
                                      PRIMARY KEY(role,name)
                                  ) STRICT;
                                  CREATE INDEX retention_by_document ON retention(document);
                                  CREATE TABLE equivalence (
                                      legacy TEXT NOT NULL REFERENCES documents(id) ON DELETE CASCADE,
                                      binary TEXT NOT NULL REFERENCES documents(id) ON DELETE CASCADE,
                                      projection TEXT NOT NULL CHECK(length(projection)=64),
                                      PRIMARY KEY(legacy,binary)
                                  ) STRICT;
                                  PRAGMA application_id=1129142084;
                                  """;

    private const string Workflow = " OR (codec=3 AND schema_version IN (1,2) AND canonical IS NOT NULL)";
    private const string Plan = " OR (codec=4 AND schema_version=1 AND canonical IS NOT NULL)";
    private const string Report = " OR (codec=5 AND schema_version=1 AND canonical IS NOT NULL)";

    private const string Pipeline = " OR (codec=6 AND schema_version=1 AND canonical IS NOT NULL)";

    internal const string Prototype = Prefix + "1,2" + Columns + Suffix + " PRAGMA user_version=1;";

    internal const string ProductionWorkflow =
        Prefix + "1,2,3" + Columns + Workflow + Suffix + " PRAGMA user_version=2;";

    internal const string Execution =
        Prefix + "1,2,3,4" + Columns + Workflow + Plan + Suffix + " PRAGMA user_version=3;";

    internal const string Terminal =
        Prefix + "1,2,3,4,5" + Columns + Workflow + Plan + Report + Suffix + " PRAGMA user_version=4;";

    internal const string PipelineManifest = Prefix + "1,2,3,4,5,6" + Columns + Workflow + Plan + Report + Pipeline +
                                             Suffix + " PRAGMA user_version=5;";

    private const string Campaign = " OR (codec IN (7,8,9,10) AND schema_version=1 AND canonical IS NOT NULL)";

    internal const string CampaignEvidence =
        Prefix + "1,2,7,8,9,10" + Columns + Campaign + Suffix + " PRAGMA user_version=6;";

    private const string Mutation = " OR (codec IN (11,12) AND schema_version=1 AND canonical IS NOT NULL)";

    internal const string MutationEvidence =
        Prefix + "1,2,11,12" + Columns + Mutation + Suffix + " PRAGMA user_version=7;";

    private const string QueueMutation = " OR (codec IN (13,14) AND schema_version=1 AND canonical IS NOT NULL)";

    internal const string QueueMutationEvidence =
        Prefix + "1,2,13,14" + Columns + QueueMutation + Suffix + " PRAGMA user_version=8;";

    private const string WeakMemory = " OR (codec IN (15,16) AND schema_version=1 AND canonical IS NOT NULL)";

    internal const string WeakMemoryEvidence =
        Prefix + "1,2,15,16" + Columns + WeakMemory + Suffix + " PRAGMA user_version=9;";

    internal const string HistoricalNumericalEvidence = Prefix + "1,2,9,17" + Columns +
                                                        " OR (codec IN (9,17) AND schema_version=1 AND canonical IS NOT NULL)" +
                                                        Suffix + " PRAGMA user_version=10;";

    internal const string HistoricalAuthority = Prefix + "9,17,18,19,20,21" + Columns +
                                                " OR (codec IN (9,17,18,19,20,21) AND schema_version=1 AND canonical IS NOT NULL)" +
                                                Suffix + """
                                                          CREATE TRIGGER historical_reference_update BEFORE UPDATE ON retention
                                                             WHEN OLD.role=1 OR NEW.role=1 BEGIN SELECT RAISE(ABORT,'Immutable historical reference'); END;
                                                          CREATE TRIGGER historical_reference_delete BEFORE DELETE ON retention
                                                             WHEN OLD.role=1 BEGIN SELECT RAISE(ABORT,'Immutable historical reference'); END;
                                                          CREATE TRIGGER historical_sealed_append BEFORE INSERT ON retention
                                                             WHEN NEW.role=1 AND NEW.name>='numerical/' AND NEW.name<'numerical0'
                                                               AND EXISTS(SELECT 1 FROM retention WHERE role=1 AND name='measurement-seal')
                                                               AND NOT EXISTS(SELECT 1 FROM retention WHERE role=1 AND name=NEW.name AND document=NEW.document)
                                                             BEGIN SELECT RAISE(ABORT,'Sealed historical measurements'); END;
                                                          PRAGMA user_version=11;
                                                         """;

    internal const string WorkspaceEvidence = Prefix + "25" + Columns +
                                              " OR (codec=25 AND schema_version=1 AND canonical IS NOT NULL)" + Suffix +
                                              """
                                               CREATE TRIGGER workspace_reference_update BEFORE UPDATE ON retention
                                                  WHEN OLD.role=1 OR NEW.role=1 BEGIN SELECT RAISE(ABORT,'Immutable Workspace reference'); END;
                                               CREATE TRIGGER workspace_reference_delete BEFORE DELETE ON retention
                                                  WHEN OLD.role=1 BEGIN SELECT RAISE(ABORT,'Immutable Workspace reference'); END;
                                               PRAGMA user_version=13;
                                              """;

    internal const string HistoricalSeries = Prefix + "22,23,24" + Columns +
                                             " OR (codec IN (22,23,24) AND schema_version=1 AND canonical IS NOT NULL)" +
                                             Suffix + " PRAGMA user_version=12;";
}