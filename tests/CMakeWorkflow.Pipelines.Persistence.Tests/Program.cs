PipelineMigrationTests.CheckCodec();
if (args is ["--pipeline-codec-tests"])
{
    return;
}

if (args is ["--pipeline-native-migration-tests", string cli, string fault])
{
    await PipelineMigrationTests.RunAsync(cli, fault);
    return;
}

PipelineLedgerTests.Run();
await PipelineMigrationTests.RunAsync();
