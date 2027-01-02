using CMakeWorkflow.Application;
using CMakeWorkflow.Client;
using CMakeWorkflow.Client.Workflows;
using CMakeWorkflow.Framework;
using CMakeWorkflow.Developer.Workspaces;
using CMakeWorkflow.Scripting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

if (args is not [string workspace, string version, .. string[] connection] || connection is not ([] or [_] or ["--stdio", _]))
{
    throw new ArgumentException("Expected WORKSPACE SDK_VERSION [LOCAL_HOST_ENDPOINT | --stdio HOST_EXECUTABLE]");
}

workspace = Path.GetFullPath(workspace);
_ = Directory.CreateDirectory(workspace);
string source = Path.Combine(workspace, "sdk-author.cs");
await File.WriteAllTextAsync(source, $$"""
    #:package CMakeWorkflow.Scripting@{{version}}
    using CMakeWorkflow.Scripting;

    if (args is not ["@literal", "--help"])
    {
        throw new ArgumentException("Literal script arguments were not preserved.");
    }
    Console.WriteLine("typed author diagnostic");
    Workflow workflow = Workflow.Define("sdk-probe", ".");
    ContextRef context = workflow.Context("probe", "build/gcc-debug", spec => spec.ConfigurePreset = "gcc-debug");
    NodeRef configure = workflow.Configure("configure", context);
    TargetBuildRef build = workflow.Build("build", context, "worker", [configure]);
    NodeRef test = workflow.CTest("test", context, [build]);
    return await WorkflowScript.ExportAsync(workflow.Compose([test]));
    """);

HostApplicationBuilder builder = Host.CreateApplicationBuilder();
_ = ApplicationComposition.Configure(builder, [new WorkflowScriptModule(), new ArtifactStoreModule()]);
using IHost host = builder.Build();
await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
IWorkflowScriptService scripts = scope.ServiceProvider.GetRequiredService<IWorkflowScriptService>();
using MemoryStream output = new();
using MemoryStream diagnostics = new();
using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(8));
ScriptCompilationRequest compile = new(source, ["@literal", "--help"], TimeSpan.FromMinutes(3));

WorkflowManifest manifest = await scripts.CompileAsync(compile, output, diagnostics, deadline.Token);
Check(Encoding.UTF8.GetString(output.ToArray()).Contains("typed author diagnostic", StringComparison.Ordinal), "Script diagnostic forwarding");
Check(manifest.Domain == "cmake" && manifest.ToDefinition().Nodes.Count == 3, "Typed script manifest shape");
AuthoredWorkflowArtifact json = await scripts.ExportAsync(manifest, new(workspace, ScriptArtifactFormat.ExternalJson), deadline.Token);
Check((await File.ReadAllBytesAsync(json.Path, deadline.Token)).SequenceEqual(manifest.CopyBytes()) && json.Sha256 == manifest.Sha256, "Exact external JSON artifact");
Check(await scripts.ExportAsync(manifest, new(workspace, ScriptArtifactFormat.ExternalJson), deadline.Token) == json, "Idempotent exact JSON save");

AuthoredWorkflowArtifact binary = await scripts.ExportAsync(manifest, new(workspace, ScriptArtifactFormat.CanonicalBinary), deadline.Token);
byte[] frame = await File.ReadAllBytesAsync(binary.Path, deadline.Token);
Check(frame[0] == 0 && binary.Sha256 == Convert.ToHexStringLower(SHA256.HashData(frame)), "Canonical frame digest");
await RefuseAsync<IOException>(async () => _ = await scripts.ExportAsync(manifest, new(workspace, ScriptArtifactFormat.CanonicalBinary), deadline.Token));
Check((await File.ReadAllBytesAsync(binary.Path, deadline.Token)).SequenceEqual(frame), "Binary no-overwrite");
await RefuseAsync<InvalidOperationException>(async () => _ = await scripts.CompileAsync(compile with { Arguments = ["wrong"] }, output, diagnostics, deadline.Token));
using CancellationTokenSource canceled = new();
canceled.Cancel();
await RefuseAsync<OperationCanceledException>(async () => _ = await scripts.CompileAsync(compile, output, diagnostics, canceled.Token));

string processSource = Path.Combine(workspace, "sdk-process-author.cs");
await File.WriteAllTextAsync(processSource, $$"""
    #:package CMakeWorkflow.Scripting@{{version}}
    using CMakeWorkflow.Contracts.Docker;
    using CMakeWorkflow.Scripting;

    Workflow workflow = Workflow.Define("sdk-process", ".");
    return await WorkflowScript.ExportAsync(workflow.ComposeDocker([
        new("version") { Docker = new(DockerOperationKind.ComposeVersion) }
    ]));
    """);
WorkflowManifest processManifest = await scripts.CompileAsync(new(processSource, [], TimeSpan.FromMinutes(3)), output, diagnostics, deadline.Token);
string processOutput = Directory.CreateDirectory(Path.Combine(workspace, "process-artifacts")).FullName;
AuthoredWorkflowArtifact processFrame = await scripts.ExportAsync(processManifest, new(processOutput, ScriptArtifactFormat.CanonicalBinary), deadline.Token);
Check(processManifest.Domain == "process" && processManifest.ToDockerDefinition().Nodes.Length == 1, "Typed process manifest");

if (connection.Length != 0)
{
    // A real, independently started Host is supplied by the test/consumer.
    // Preparation never grants admission; only the explicit StartAsync below does.
    await using ClientSession session = await ClientSession.ConnectAsync(connection, workspace, deadline.Token);
    CMakeWorkflowClient client = session.Client;
    string requestId = ScriptExecutionRequest.ResolveRequestId("sdk-script-" + Guid.NewGuid().ToString("N"));
    ScriptPreparationRequest preparation = new(ScriptExecutionRequest.DefaultResultsDirectory(requestId), ".", 2, ["test"]);
    ScriptPreparedWorkflow preflight = await scripts.PrepareAsync(manifest, client.Workflows, preparation, deadline.Token);
    Check(preflight.Preflight is { Valid: true } && preflight.Preflight.Nodes.Select(x => x.Id).SequenceEqual(["configure", "build", "test"], StringComparer.Ordinal), "Real preflight graph");
    ScriptExecutionPlan plan = await scripts.PrepareExecutionAsync(manifest, client.Workflows, new(requestId, preparation), deadline.Token);
    Check(plan.CanStart && plan.Preparation.Prepared.ManifestSha256 == binary.Sha256, "Identical canonical binary admission");
    Check(!(await client.Operations.ListAsync(ct: deadline.Token)).Items.Any(x => x.ClientRequestId == requestId), "Prepare-only did not dispatch");
    WorkflowOperation operation = await scripts.StartAsync(plan, client, deadline.Token);
    OperationSnapshot terminal = await operation.WaitForCompletionAsync(ct: deadline.Token);
    Check(terminal.State == "succeeded", "Real native DAG succeeded");
    ArtifactCas store = scope.ServiceProvider.GetRequiredService<Func<string, ArtifactCas>>()(Path.Combine(workspace, "controller-cas"));
    await store.InitializeIndexedAsync(deadline.Token);
    CasOperation stashed = await store.ImportAsync(operation, deadline.Token);
    Check(stashed.OperationId == operation.OperationId && stashed.Pinned && stashed.NativeReportBlobId is not null,
        "Native operation evidence stashed through connected SDK");
    CasArtifactDownload downloaded = await store.FetchAsync(operation.OperationId, "report",
        Path.Combine(workspace, "controller-stashed-report.json"), deadline.Token);
    Check(downloaded.Sha256 == stashed.ReportDigest &&
        downloaded.Sha256 == Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(downloaded.Path, deadline.Token))),
        "Verified native operation report downloaded from local CAS");
    await session.CloseAsync();
    await using ClientSession reconnected = await ClientSession.ConnectAsync(connection, workspace, deadline.Token);
    WorkflowOperation replay = await scripts.RecoverAsync(plan, reconnected.Client, deadline.Token);
    Check(replay.OperationId == operation.OperationId, "Reconnect exact durable admission");
    Check((await replay.WaitForCompletionAsync(ct: deadline.Token)).State == "succeeded", "Recovered operation terminal state");
    Console.WriteLine("PASS real SDK preflight, binary admission, durable completion and reconnect/replay.");
    // CI's Docker qualification runner supplies the actual Compose executable.
    // The local stdio smoke is independent of Docker availability.
    if (connection is [_])
    {
        ScriptPreparationRequest processPreparation = new("sdk-process-results", ".", 1, []);
        await RefuseAsync<ArgumentException>(async () => _ = await scripts.PrepareAsync(processManifest,
            reconnected.Client.Workflows, processPreparation with { Only = ["version"] }, deadline.Token));
        ScriptPreparedWorkflow staged = await scripts.PrepareAsync(processManifest, reconnected.Client.Workflows,
            processPreparation, deadline.Token);
        Check(staged.Preflight is null && staged.Prepared.ManifestSha256 == processFrame.Sha256, "Process preparation digest");
        string processId = ScriptExecutionRequest.ResolveRequestId("sdk-process-" + Guid.NewGuid().ToString("N"));
        ScriptExecutionPlan processPlan = await scripts.PrepareExecutionAsync(processManifest, reconnected.Client.Workflows,
            new(processId, processPreparation), deadline.Token);
        Check(!(await reconnected.Client.Operations.ListAsync(ct: deadline.Token)).Items.Any(x => x.ClientRequestId == processId),
            "Process preparation did not dispatch");
        WorkflowOperation admitted = await scripts.StartAsync(processPlan, reconnected.Client, deadline.Token);
        Check((await admitted.WaitForCompletionAsync(ct: deadline.Token)).State == "succeeded", "Real Docker/Compose operation succeeded");
        await reconnected.CloseAsync();
        await using ClientSession recovery = await ClientSession.ConnectAsync(connection, workspace, deadline.Token);
        Check((await scripts.RecoverAsync(processPlan, recovery.Client, deadline.Token)).OperationId == admitted.OperationId,
            "Process recovery finds exact existing operation");
        Console.WriteLine("PASS typed real process preparation, admission and durable recovery.");
    }
}

Check(ScriptExecutionRequest.DefaultResultsDirectory("fixed") == ".cmakeworkflow/script-results/" +
    Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("fixed"))), "Default output identity");
Console.WriteLine("PASS package-only typed trusted script compile, diagnostic streams, artifact export, refusal and cancellation.");

static void Check(bool condition, string description)
{
    if (!condition)
    {
        throw new InvalidOperationException(description);
    }
}

static async Task RefuseAsync<T>(Func<Task> operation) where T : Exception
{
    try
    {
        await operation();
    }
    catch (T)
    {
        return;
    }
    throw new InvalidOperationException("Expected refusal: " + typeof(T).Name);
}


// This is test/consumer-owned bootstrap of the essential stdio Host, not
// CLI-based application dispatch or parsing. The SDK consumes the RPC streams.
internal sealed class ClientSession(CMakeWorkflowClient client, Process? process = null, Task<string>? stderr = null) : IAsyncDisposable
{
    private bool closed;
    public CMakeWorkflowClient Client { get; } = client;

    public static async Task<ClientSession> ConnectAsync(string[] connection, string workspace, CancellationToken ct)
    {
        if (connection is [string endpoint])
        {
            return new(await CMakeWorkflowClient.ConnectAsync(new(endpoint, workspace), ct));
        }

        if (connection is not ["--stdio", string executable])
        {
            throw new ArgumentException("Expected explicit Host executable or endpoint.");
        }

        ProcessStartInfo start = new(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("host");
        start.ArgumentList.Add("serve");
        start.ArgumentList.Add("--stdio");
        Process host = Process.Start(start) ?? throw new InvalidOperationException("Stdio Host did not start.");
        Task<string> diagnostics = host.StandardError.ReadToEndAsync();
        try
        {
            CMakeWorkflowClient connected = await CMakeWorkflowClient.ConnectStreamsAsync(host.StandardOutput.BaseStream,
                host.StandardInput.BaseStream, workspace, ct);
            return new(connected, host, diagnostics);
        }
        catch
        {
            if (!host.HasExited)
            {
                host.Kill(entireProcessTree: true);
            }

            await host.WaitForExitAsync();
            Console.Error.WriteLine(await diagnostics);
            host.Dispose();
            throw;
        }
    }

    public async Task CloseAsync()
    {
        if (closed)
        {
            return;
        }

        closed = true;
        try
        {
            await Client.DisposeAsync();
            if (process is not null)
            {
                using CancellationTokenSource stopDeadline = new(TimeSpan.FromSeconds(15));
                await process.WaitForExitAsync(stopDeadline.Token);
                if (process.ExitCode != 0)
                {
                    throw new InvalidOperationException("Stdio Host failed: " + await stderr!);
                }
            }
        }
        finally
        {
            if (process is not null)
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }

                process.Dispose();
            }
        }
    }

    public async ValueTask DisposeAsync() => await CloseAsync();
}
