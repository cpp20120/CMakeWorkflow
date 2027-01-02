using System.Diagnostics;
using System.Text.Json;

if (args is not [string baseline, string candidate])
{
    await Console.Error.WriteLineAsync("Usage: p17-cli-compatibility.cs BASELINE_CLI CANDIDATE_CLI");
    return 2;
}

baseline = Path.GetFullPath(baseline);
candidate = Path.GetFullPath(candidate);
DirectoryInfo root = Directory.CreateTempSubdirectory("p17-cli-compat-");
try
{
    string catalog = Path.Combine(root.FullName, "catalog");
    string missing = Path.Combine(root.FullName, "missing");
    string[][] cases =
    [
        [], ["--help"], ["unknown-command"], ["plugin"], ["plugin", "author"], ["kit", "--help"],
        ["format", "--help"], ["lint", "--help"], ["analyze", "--help"], ["project", "--help"],
        ["experiment", "help"], ["pipeline", "storage", "help"], ["script", "--help"],
        ["remote", "--help"], ["cas"], ["host", "--help"], ["history", "--html", "not-html"],
        ["env", "--help"], ["tooling", "--help"], ["setup", "--unknown"],
        ["tooling", "node", "--help"], ["tooling", "dotnet", "--help"], ["tooling", "vscode", "--help"],
        ["dagflow", "profile", "--help"], ["profile", "--help"], ["profile", "help"], ["profile", "unknown"],
        ["new", "--help"], ["restore", "--help"], ["inspect", "--help"], ["doctor", "--help"],
        ["configure", "--help"], ["build", "--help"], ["test", "--help"], ["run", "--help"],
        ["benchmark", "--help"], ["pack", "--help"], ["dagflow", "help"],
        ["mutation", "--help"], ["weak-memory", "--help"], ["fuzz", "--help"],
        ["context", "inspect"], ["context", "inspect", missing, "--json"],
        ["context", "inspect", "@literal-path"], ["context", "inspect", "--"],
        ["context", "inspect", "--help"], ["plugin", "author", missing, Path.Combine(root.FullName, "not-created.json")],
        ["workspace", "--catalog", catalog, "unknown"], ["workflow", "unknown"],
        ["workflow", "node", "tests", "failed", missing], ["workflow", "docker", "plan", root.FullName, missing],
        ["workflow", "dotnet", "plan", root.FullName, missing], ["target", "--help"]
    ];
    int passed = 0;
    foreach (string[] command in cases)
    {
        Observation expected = await RunAsync(baseline, root.FullName, catalog, command);
        Observation actual = await RunAsync(candidate, root.FullName, catalog, command);
        CheckEqual(expected, actual, command);
        passed++;
    }

    // Create one isolated authority and compare actual mixed-provider discovery
    // using the same read-only workspace identity and fixture for both CLIs.
    string mixed = Path.Combine(root.FullName, "mixed");
    _ = Directory.CreateDirectory(mixed);
    await File.WriteAllTextAsync(Path.Combine(mixed, "CMakeLists.txt"), "cmake_minimum_required(VERSION 3.20)\nproject(probe NONE)\n");
    await File.WriteAllTextAsync(Path.Combine(mixed, "package.json"), """
        {"name":"probe","version":"1.0.0","packageManager":"npm@11.0.0"}
        """);
    await File.WriteAllTextAsync(Path.Combine(mixed, "Probe.csproj"), """
        <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>
        """);
    string[] create = ["workspace", "create", "p17-probe", "--tenant", Guid.NewGuid().ToString("D"),
        "--owner", Guid.NewGuid().ToString("D"), "--operation", Guid.NewGuid().ToString("D")];
    Observation created = await RunAsync(baseline, root.FullName, catalog, create);
    if (created.ExitCode != 0)
    {
        throw new InvalidOperationException("Baseline could not create isolated workspace: " + created.Error);
    }

    using JsonDocument document = JsonDocument.Parse(created.Output);
    string id = document.RootElement.GetProperty("workspace").GetProperty("id").GetString()!;
    string[] discovery = ["workspace", "projects", id, mixed, "--json"];
    Observation before = await RunAsync(baseline, root.FullName, catalog, discovery);
    Observation after = await RunAsync(candidate, root.FullName, catalog, discovery);
    CheckEqual(before, after, discovery);
    if (after.ExitCode != 0)
    {
        throw new InvalidOperationException("Mixed provider discovery failed: " + after.Error);
    }

    using JsonDocument discovered = JsonDocument.Parse(after.Output);
    string[] kinds = [.. discovered.RootElement.GetProperty("projects").EnumerateArray().Select(
        project => project.GetProperty("id").GetProperty("ecosystem").GetProperty("value").GetString()!)];
    if (!kinds.Order(StringComparer.Ordinal).SequenceEqual(["cmake", "dotnet", "nodejs"]))
    {
        throw new InvalidOperationException("Expected exactly three built-in ecosystem providers.");
    }

    await Console.Out.WriteLineAsync($"PASS {passed} exact CLI exit/stdout/stderr cases and mixed CMake/.NET/Node discovery.");
    return 0;
}
finally
{
    root.Delete(recursive: true);
}

static void CheckEqual(Observation expected, Observation actual, string[] command)
{
    if (expected != actual)
    {
        throw new InvalidOperationException($"CLI compatibility failed: {string.Join(' ', command)}\n" +
            $"baseline exit={expected.ExitCode}, stdout={expected.Output}, stderr={expected.Error}\n" +
            $"candidate exit={actual.ExitCode}, stdout={actual.Output}, stderr={actual.Error}");
    }
}

static async Task<Observation> RunAsync(string cli, string workingDirectory, string catalog, string[] args)
{
    bool managed = string.Equals(Path.GetExtension(cli), ".dll", StringComparison.OrdinalIgnoreCase);
    ProcessStartInfo info = new(managed ? "dotnet" : cli)
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        WorkingDirectory = workingDirectory
    };
    info.Environment["CMAKEWORKFLOW_WORKSPACE_CATALOG"] = catalog;
    info.Environment["CMAKEWORKFLOW_TOOL_STORE"] = Path.Combine(workingDirectory, "tools");
    if (managed)
    {
        info.ArgumentList.Add(cli);
    }

    foreach (string argument in args)
    {
        info.ArgumentList.Add(argument);
    }

    using Process process = Process.Start(info) ?? throw new InvalidOperationException("CLI failed to launch.");
    using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
    Task<string> output = process.StandardOutput.ReadToEndAsync(deadline.Token);
    Task<string> error = process.StandardError.ReadToEndAsync(deadline.Token);
    try
    {
        await Task.WhenAll(process.WaitForExitAsync(deadline.Token), output, error);
    }
    catch (OperationCanceledException) when (deadline.IsCancellationRequested)
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
        }

        await process.WaitForExitAsync(CancellationToken.None);
        throw new TimeoutException("CLI case exceeded its deadline: " + string.Join(' ', args));
    }

    return new(process.ExitCode, await output, await error);
}

internal sealed record Observation(int ExitCode, string Output, string Error);
