#:project ../../../src/CMakeWorkflow.Scripting/CMakeWorkflow.Scripting.csproj
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using CMakeWorkflow.Client.DotNet;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Scripting;

if (args is not [string scenario, string root, string toolchainLock, .. string[] options])
{
    await Console.Error.WriteLineAsync("Expected SCENARIO ROOT DOTNET_LOCK [TFM_OR_RID ...]");
    return 2;
}

string project = scenario switch
{
    "console" => "console/Hello.csproj",
    "solution" => "solution/CMakeWorkflow.Fixture.slnx",
    "multitarget" => "multitarget/Library.csproj",
    "package" => "package/Package.csproj",
    "web" => "web/Web.csproj",
    "aot" => "aot/Aot.csproj",
    "tests" => "tests/Tests.csproj",
    "selfhost" => "CMakeWorkflow.slnx",
    _ => throw new ArgumentException("Expected console, solution, multitarget, package, web, aot, tests or selfhost.")
};

Workflow workflow = Workflow.Define("dotnet-" + scenario, ".");
string[] configurationFiles = ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "global.json"];
ImmutableArray<NodeExecutionInput> selfHostInputs = scenario == "selfhost"
    ? await SelfHostInputsAsync()
    : [];
DotNetOperationRef restore = Step("restore", DotNetOperationKind.Restore);
DotNetOperationRef[] roots = scenario switch
{
    "console" => ConsoleWorkflow(),
    "solution" => [Step("build", DotNetOperationKind.Build, [restore], configuration: "Release",
        artifacts: [Artifact("app", "solution/App/bin/Release/net10.0/App.dll")])],
    "multitarget" => Matrix(options.Length == 0 ? ["net8.0", "net10.0"] : options, DotNetOperationKind.Build, restore),
    "package" => [Step("pack", DotNetOperationKind.Pack, [restore], outputDirectory: "packages",
        artifacts: [Artifact("package", "packages/CMakeWorkflow.Fixture.Package.1.0.0.nupkg")])],
    "web" => WebWorkflow(),
    "aot" => NativeMatrix(options.Length == 0 ? [Runtime()] : options),
    "tests" => Matrix(options.Length == 0 ? ["net10.0"] : options, DotNetOperationKind.Test, restore),
    "selfhost" => SelfHost(restore),
    _ => throw new UnreachableException()
};
return await WorkflowScript.ExportAsync(workflow.ComposeDotNet(roots));

DotNetOperationRef[] NativeMatrix(string[] dimensions) =>
    [.. dimensions.Select((dimension, index) =>
    {
        string id = "variant-" + index;
        const string directory = "@run/publish";
        string executable = "Aot" + (dimension.StartsWith("win-", StringComparison.Ordinal) ? ".exe" : "");
        DotNetOperationRef nativeRestore = Step(id + "-restore", DotNetOperationKind.Restore, rid: dimension);
        DotNetOperationRef publish = Step(id, DotNetOperationKind.Publish, [nativeRestore], rid: dimension, nativeAot: true,
            outputDirectory: directory, artifacts: [Artifact("native", directory + "/" + executable)]);
        return dimension == Runtime() ? Step(id + "-run", DotNetOperationKind.ExecuteNative, [publish],
            configuration: null, projectOverride: ".", entry: "@dep/" + id + "/native") : publish;
    })];

DotNetOperationRef[] Matrix(string[] dimensions, DotNetOperationKind kind, DotNetOperationRef dependency) =>
    [.. dimensions.Select((dimension, index) =>
    {
        string id = "variant-" + index;
        return scenario == "multitarget"
            ? Step(id, kind, [dependency], framework: dimension,
                artifacts: [Artifact("library", $"multitarget/bin/Release/{dimension}/Library.dll")])
            : Step(id, kind, [dependency], framework: dimension, artifacts: [TestReport()]);
    })];

DotNetOperationRef[] ConsoleWorkflow()
{
    DotNetOperationRef build = Step("build", DotNetOperationKind.Build, [restore]);
    DotNetOperationRef run = Step("run", DotNetOperationKind.Run, [build], noBuild: true);
    DotNetOperationRef publish = Step("publish", DotNetOperationKind.Publish, [build],
        outputDirectory: "publish", artifacts: [Artifact("app", "publish/Hello.dll")]);
    return [run, publish];
}

DotNetOperationRef[] WebWorkflow()
{
    DotNetOperationRef build = Step("build", DotNetOperationKind.Build, [restore]);
    DotNetOperationRef testRestore = Step("restore-tests", DotNetOperationKind.Restore, [build], projectOverride: "tests/Tests.csproj");
    DotNetOperationRef test = Step("test", DotNetOperationKind.Test, [testRestore], framework: "net10.0",
        projectOverride: "tests/Tests.csproj", artifacts: [TestReport()]);
    DotNetOperationRef publish = Step("publish", DotNetOperationKind.Publish, [test], outputDirectory: "publish",
        artifacts: [Artifact("web", "publish/Web.dll")]);
    return [publish];
}

DotNetOperationRef[] SelfHost(DotNetOperationRef dependency)
{
    string cli = Path.Combine(root, "src/CMakeWorkflow/bin/Release/net10.0",
        OperatingSystem.IsWindows() ? "CMakeWorkflow.exe" : "CMakeWorkflow");
    (string Name, string Assembly, ImmutableArray<string> Arguments)[] testAssemblies =
    [
        ("host",
            "tests/CMakeWorkflow.Host.Tests/bin/Release/net10.0/CMakeWorkflow.Host.Tests.dll", ["--process-domain-wire-tests"]),
        ("integration",
            "tests/CMakeWorkflow.IntegrationTests/bin/Release/net10.0/CMakeWorkflow.IntegrationTests.dll", [cli, "--dotnet-authoring"]),
        ("persistence",
            "tests/CMakeWorkflow.Pipelines.Persistence.Tests/bin/Release/net10.0/CMakeWorkflow.Pipelines.Persistence.Tests.dll", []),
        ("tooling",
            "tests/CMakeWorkflow.Tooling.Tests/bin/Release/net10.0/CMakeWorkflow.Tooling.Tests.dll", [])
    ];
    DotNetOperationRef build = Step("strict-release", DotNetOperationKind.Build, [dependency], configuration: "Release",
        artifacts: [.. testAssemblies.Select(test => Artifact(test.Name, "@assembly/" + test.Assembly))],
        globalProperties: ImmutableSortedDictionary<string, string>.Empty.Add("TreatWarningsAsErrors", "true"));
    DotNetOperationRef validate = Step("architecture-validation", DotNetOperationKind.MsBuild, [build],
        projectOverride: "eng/Architecture.proj", targets: ["Validate"]);
    DotNetOperationRef[] tests = [.. testAssemblies.Select(test => Step("test-" + test.Name,
        DotNetOperationKind.ExecuteAssembly, [build, validate], configuration: null, projectOverride: ".",
        entry: "@dep/strict-release/" + test.Name,
        arguments: test.Arguments))];
    const string cliProject = "src/CMakeWorkflow/CMakeWorkflow.csproj";
    const string output = "@run/native";
    string hostArtifact = output + "/CMakeWorkflow" + (OperatingSystem.IsWindows() ? ".exe" : "");
    DotNetOperationRef prepareNative = Step("restore-native", DotNetOperationKind.Restore, tests, rid: Runtime(),
        projectOverride: cliProject);
    DotNetOperationRef publish = Step("nativeaot", DotNetOperationKind.Publish, [prepareNative], projectOverride:
        cliProject, rid: Runtime(), nativeAot: true, outputDirectory: output, artifacts: [Artifact("host", hostArtifact)],
        globalProperties: ImmutableSortedDictionary<string, string>.Empty.Add("TreatWarningsAsErrors", "true"));
    DotNetOperationRef execute = Step("nativeaot-smoke", DotNetOperationKind.ExecuteNative, [publish],
        configuration: null, projectOverride: ".", entry: "@dep/nativeaot/host",
        arguments: ["workflow", "dotnet", "dependencies", root, "src/CMakeWorkflow/obj/project.assets.json"]);
    return [execute];
}

static string Runtime() => RuntimeInformation.RuntimeIdentifier;

DotNetOperationRef Step(string id, DotNetOperationKind kind, DotNetOperationRef[]? after = null,
    string? configuration = "Release", string? framework = null, string? rid = null, bool nativeAot = false,
    string? entry = null, ImmutableArray<string> arguments = default, ImmutableArray<string> targets = default,
    ImmutableArray<NodeExecutionArtifact> artifacts = default, ImmutableSortedDictionary<string, string>? globalProperties = null,
    string? projectOverride = null, string? outputDirectory = null, bool noBuild = false)
{
    string selectedProject = projectOverride ?? project;
    DotNetExecutionSpec spec = new(selectedProject, toolchainLock, kind)
    {
        Inputs = scenario == "selfhost" && selectedProject != "."
            ? selfHostInputs.Add(ReadFingerprint(selectedProject))
            : Fingerprint(selectedProject, kind == DotNetOperationKind.ExecuteAssembly &&
                entry?.StartsWith("@dep/", StringComparison.Ordinal) != true ? entry : null),
        Configuration = configuration,
        Framework = framework,
        RuntimeIdentifier = rid,
        NativeAot = nativeAot,
        Entry = entry,
        Targets = targets.IsDefault ? [] : targets,
        OutputDirectory = outputDirectory,
        NoRestore = kind != DotNetOperationKind.Restore,
        NoBuild = noBuild,
        Artifacts = artifacts.IsDefault ? [] : artifacts,
        GlobalProperties = globalProperties,
        TestRunner = DotNetTestRunner.Auto
    };
    return workflow.DotNet(new(id, spec)
    {
        TimeoutSeconds = scenario == "selfhost" ? 1800 : 600,
        Arguments = arguments.IsDefault ? [] : arguments
    }, after);
}

NodeExecutionArtifact Artifact(string name, string path) => new(name, path);

static NodeExecutionArtifact TestReport() => new("tests", "@run/tests.trx", ReportFormat: NodeTestReportFormat.Trx);

async Task<ImmutableArray<NodeExecutionInput>> SelfHostInputsAsync()
{
    ImmutableArray<NodeExecutionInput>.Builder inputs = ImmutableArray.CreateBuilder<NodeExecutionInput>();
    foreach (string directory in new[] { "benchmarks", "eng", "examples", "fixtures", "schemas", "src", "tests", "tools" })
    {
        if (Directory.Exists(Path.Combine(root, directory)))
        {
            inputs.Add(await DotNetInputTrees.CaptureAsync(root, directory));
        }
    }

    foreach (string path in configurationFiles.Concat([".editorconfig", "NuGet.Config", "nuget.config"])
                 .Where(path => File.Exists(Path.Combine(root, path))).Distinct(StringComparer.OrdinalIgnoreCase))
    {
        inputs.Add(ReadFingerprint(path));
    }

    return inputs.ToImmutable();
}

ImmutableArray<NodeExecutionInput> Fingerprint(string selectedProject, string? assembly)
{
    if (selectedProject == ".")
    {
        return assembly is null ? [] : [ReadFingerprint(assembly)];
    }

    string full = Path.GetFullPath(Path.Combine(root, selectedProject));
    IEnumerable<string> files;
    if (File.Exists(full) && full.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
    {
        files = Directory.EnumerateFiles(Path.GetDirectoryName(full)!, "*.csproj", SearchOption.AllDirectories)
            .Concat([full, .. configurationFiles
                .Select(name => Path.Combine(root, name)).Where(File.Exists)]);
    }
    else
    {
        string directory = File.Exists(full) ? Path.GetDirectoryName(full)! : full;
        files = Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories) :
            Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories);
    }
    string[] selected = [.. files.Where(path => !Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(part => part.Equals("bin", StringComparison.OrdinalIgnoreCase) || part.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                         part.Equals(".git", StringComparison.OrdinalIgnoreCase) || part.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
                         part.Equals("out", StringComparison.OrdinalIgnoreCase) || part.Equals(".cmakeworkflow", StringComparison.OrdinalIgnoreCase)))
        .Select(path => Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'))
        .Concat(assembly is null ? [] : [assembly])
        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    return selected.Length > 256
        ? throw new InvalidOperationException($"The selected project input set contains {selected.Length} files; the workflow limit is 256.")
        : [.. selected.Select(ReadFingerprint)];
}

NodeExecutionInput ReadFingerprint(string path) => new(path,
    Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, path)))));
