using CMakeWorkflow.Application;
using CMakeWorkflow.Framework;
using CMakeWorkflow.PluginSdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

if (args is not [string commandAssembly, string authorAssembly, string providerAssembly, string workspace, string expectedJson, string expectedBinary, .. string[] locks] || locks.Length is not (0 or 2))
{
    throw new ArgumentException("Expected COMMAND_ASSEMBLY AUTHOR_ASSEMBLY PROVIDER_ASSEMBLY WORKSPACE EXPECTED_JSON EXPECTED_BINARY [NODE_LOCK SDK_LOCK]");
}

HostApplicationBuilder builder = Host.CreateApplicationBuilder();
_ = ApplicationComposition.Configure(builder, [new TrustedPluginModule()]);
using IHost host = builder.Build();
await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
ITrustedPluginService plugins = scope.ServiceProvider.GetRequiredService<ITrustedPluginService>();
IReadOnlyList<ModuleDescriptor> catalog = await plugins.DiscoverAsync(new([commandAssembly, providerAssembly]));
Check(catalog.Select(x => x.Id).SequenceEqual(["sample.commands", "sample.mixed"], StringComparer.Ordinal),
    "Deterministic metadata discovery");
await RefuseAsync<InvalidOperationException>(async () => _ = await plugins.DiscoverAsync(new([commandAssembly, commandAssembly])));
PluginInvocationRequest invoke = new("sample.commands", "sample.join", new Version(1, 0), [commandAssembly],
    new TextCommandRequest(["one", "@literal", "--help"]));
TextCommandResult joined = await plugins.InvokeAsync(invoke);
Check(joined == new TextCommandResult(0, "one|@literal|--help" + Environment.NewLine), "Literal argument semantics");
TextCommandResult count = await plugins.InvokeAsync(invoke with { CommandId = "sample.count" });
Check(count == new TextCommandResult(0, "3" + Environment.NewLine), "Independent extension key");
await RefuseAsync<InvalidOperationException>(async () => _ = await plugins.InvokeAsync(invoke with { MinimumVersion = new Version(2, 0) }));
Check(await plugins.InvokeAsync(invoke) == joined, "Reactivation after refusal");

string scratch = Path.Combine(workspace, "typed-plugin-" + Guid.NewGuid().ToString("N"));
_ = Directory.CreateDirectory(scratch);
string json = Path.Combine(scratch, "author.json");
string binary = Path.Combine(workspace, "typed-plugin-" + Guid.NewGuid().ToString("N") + ".capnp");
try
{
    AuthoredWorkflowArtifact authored = await plugins.AuthorJsonAsync(new(authorAssembly, json));
    byte[] expected = await File.ReadAllBytesAsync(expectedJson);
    Check((await File.ReadAllBytesAsync(authored.Path)).SequenceEqual(expected), "Legacy external JSON byte parity");
    Check(authored.Sha256 == Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(expected)), "Author artifact digest");
    await RefuseAsync<IOException>(async () => _ = await plugins.AuthorJsonAsync(new(authorAssembly, json)));
    Check((await File.ReadAllBytesAsync(json)).SequenceEqual(expected), "No overwrite");

    PluginWorkflowRequest compose = new("sample.mixed", "sample.mixed.compose", new Version(1, 0), [providerAssembly],
        new TextCommandRequest([workspace, locks.Length == 0 ? new string('a', 64) : locks[0],
            locks.Length == 0 ? new string('b', 64) : locks[1]]), binary);
    await RefuseAsync<InvalidOperationException>(async () => _ = await plugins.ComposeBinaryAsync(compose with { MinimumVersion = new Version(2, 0) }));
    Check(!File.Exists(binary), "Incompatible provider does not publish");
    AuthoredWorkflowArtifact artifact = await plugins.ComposeBinaryAsync(compose);
    byte[] canonical = await File.ReadAllBytesAsync(expectedBinary);
    Check((await File.ReadAllBytesAsync(binary)).SequenceEqual(canonical), "Canonical binary frame parity");
    Check(artifact.Sha256 == Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(canonical)), "Binary artifact digest");
    await RefuseAsync<IOException>(async () => _ = await plugins.ComposeBinaryAsync(compose));
    Check((await File.ReadAllBytesAsync(binary)).SequenceEqual(canonical), "No overwrite of binary artifact");
    Check(!Directory.EnumerateFiles(workspace, Path.GetFileName(binary) + ".*.tmp").Any(), "No abandoned staging file");

    using CancellationTokenSource cancellation = new();
    cancellation.Cancel();
    await RefuseAsync<OperationCanceledException>(async () => _ = await plugins.InvokeAsync(invoke, cancellation.Token));
    await RefuseAsync<OperationCanceledException>(async () => _ = await plugins.ComposeBinaryAsync(compose, cancellation.Token));
}
finally
{
    Directory.Delete(scratch, recursive: true);
    File.Delete(binary);
}

Console.WriteLine("PASS package-only typed trusted plugin discovery/invoke/author/compose, binary and external JSON parity, refusal and cancellation.");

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
