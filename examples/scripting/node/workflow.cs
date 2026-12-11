#:project ../../../src/CMakeWorkflow.Scripting/CMakeWorkflow.Scripting.csproj
using System.Collections.Immutable;
using System.Security.Cryptography;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Scripting;

if (args is not [string scenario, string root, string approvedNodeLock, .. string[] variants])
{
    Console.Error.WriteLine("Expected SCENARIO ROOT NODE_LOCK [OTHER_NODE_LOCKS_OR_VSCODE_LOCKS]");
    return 2;
}

Workflow workflow = Workflow.Define("node-" + scenario, ".");
NodeOperationRef[] final = scenario switch
{
    "standalone" => [Standalone()],
    "library" => [Library()],
    "pnpm" => Monorepo(),
    "frontend" => Frontend(),
    "matrix" => Matrix(),
    "extension" => Extension(),
    _ => throw new ArgumentException("Expected standalone, library, pnpm, frontend, matrix or extension.")
};
return await WorkflowScript.ExportAsync(workflow.ComposeNode(final));

NodeOperationRef Standalone()
{
    ImmutableArray<NodeExecutionInput> inputs = Hash(["package.json", "package-lock.json", "build.mjs", "test.mjs", "sample.test.mjs"]);
    NodeOperationRef restore = Step("restore", ".", NodeOperationKind.Restore, inputs);
    NodeOperationRef build = Step("build", ".", NodeOperationKind.Build, inputs, [restore], [new("bundle", "@run/bundle.js")]);
    NodeOperationRef test = Step("test", ".", NodeOperationKind.Test, inputs, [build], [JUnit("@run/test.xml")]);
    return Step("package", ".", NodeOperationKind.Package, inputs, [test], [new("tarball", "pack/cmwf-execution-fixture-1.0.0.tgz")]);
}

NodeOperationRef Library()
{
    const string project = "library";
    ImmutableArray<NodeExecutionInput> inputs = ProjectFiles(project, "index.ts", "tsconfig.json", "library.test.mjs");
    NodeOperationRef restore = Step("restore", project, NodeOperationKind.Restore, inputs, network: NodeNetworkPolicy.AllowRegistry);
    NodeOperationRef check = Step("typecheck", project, NodeOperationKind.TypeCheck, inputs, [restore]);
    NodeOperationRef build = Step("compile", project, NodeOperationKind.Compile, inputs, [check],
        [new("declarations", "library/dist/index.d.ts"), new("module", "library/dist/index.js")]);
    NodeOperationRef test = Step("test", project, NodeOperationKind.Test, inputs, [build], [JUnit()]);
    return Step("package", project, NodeOperationKind.Package, inputs, [test],
        [new("tarball", "library/pack/cmwf-typed-library-1.0.0.tgz")]);
}

NodeOperationRef[] Frontend()
{
    const string project = "frontend";
    ImmutableArray<NodeExecutionInput> inputs = ProjectFiles(project, "index.html", "src.ts", "tsconfig.json",
        "app.test.mjs", "eslint.config.js", "vite.config.mjs");
    NodeOperationRef restore = Step("restore", project, NodeOperationKind.Restore, inputs, network: NodeNetworkPolicy.AllowRegistry);
    NodeOperationRef check = Step("typecheck", project, NodeOperationKind.TypeCheck, inputs, [restore]);
    NodeOperationRef lint = Step("lint", project, NodeOperationKind.Lint, inputs, [restore], arguments: ["app.test.mjs"]);
    NodeOperationRef test = Step("test", project, NodeOperationKind.Test, inputs, [check], [JUnit()]);
    NodeOperationRef build = Step("production", project, NodeOperationKind.ViteBuild, inputs, [check],
        [new("html", "frontend/dist/index.html"), new("bundle", "frontend/dist/assets/app.js")]);
    return [lint, test, build];
}

NodeOperationRef[] Monorepo()
{
    ImmutableArray<NodeExecutionInput> inputs = Hash(["package.json", "pnpm-workspace.yaml", "pnpm-lock.yaml",
        "packages/core/package.json", "packages/app/package.json", "packages/core/test.mjs", "packages/app/test.mjs",
        "test-suite.mjs"]);
    NodeOperationRef restore = Step("restore", ".", NodeOperationKind.Restore, inputs);
    NodeOperationRef core = Step("core-test", "packages/core", NodeOperationKind.Test, inputs, [restore], [JUnit()]);
    NodeOperationRef app = Step("app-test", "packages/app", NodeOperationKind.Test, inputs, [core], [JUnit()]);
    return [app];
}

NodeOperationRef[] Matrix()
{
    ImmutableArray<NodeExecutionInput> inputs = Hash(["package.json", "package-lock.json", "runner.ts"]);
    return [.. new[] { approvedNodeLock }.Concat(variants).Select((identity, index) =>
        Step("external-" + index, ".", NodeOperationKind.ExternalTest, inputs,
            artifacts: [new("test", "@run/results.json", ReportFormat: NodeTestReportFormat.Structured),
                new("attachment", "@run/attachment.json")], entry: "runner.ts",
            arguments: ["run", "--suite", "editor"], nodeLock: identity))];
}

NodeOperationRef[] Extension()
{
    if (variants.Length < 1)
    {
        throw new ArgumentException("The extension workflow requires at least one pinned VS Code distribution lock.");
    }

    const string project = "extension";
    ImmutableArray<NodeExecutionInput> inputs = ProjectFiles(project, "extension.ts", "extension.test.cjs", "electron-test.cjs",
        "README.md", ".vscodeignore", "tsconfig.json");
    NodeOperationRef restore = Step("restore", project, NodeOperationKind.Restore, inputs, network: NodeNetworkPolicy.AllowRegistry);
    NodeOperationRef compile = Step("compile", project, NodeOperationKind.Compile, inputs, [restore]);
    NodeOperationRef unit = Step("unit", project, NodeOperationKind.Test, inputs, [compile], [JUnit()]);
    VsCodeDisplayPolicy display = Environment.GetEnvironmentVariable("CMWF_EXAMPLE_XVFB") == "1"
        ? VsCodeDisplayPolicy.HeadlessXvfb : VsCodeDisplayPolicy.Desktop;
    NodeOperationRef[] integration = [.. variants.Select((identity, index) => Step("electron-" + index, project,
        NodeOperationKind.ExtensionTest, inputs, [unit],
        [new("integration", "@run/electron.json", ReportFormat: NodeTestReportFormat.Structured)],
        vscode: new(identity, "extension", "extension/electron-test.cjs", display)))];
    return [Step("vsix", project, NodeOperationKind.Vsix, inputs, integration,
        [new("extension", "extension/pack/cmwf-extension-fixture-1.0.0.vsix")])];
}

NodeOperationRef Step(string name, string project, NodeOperationKind kind, ImmutableArray<NodeExecutionInput> inputs,
    NodeOperationRef[]? after = null, ImmutableArray<NodeExecutionArtifact> artifacts = default,
    string? entry = null, ImmutableArray<string> arguments = default, string? nodeLock = null,
    NodeNetworkPolicy network = NodeNetworkPolicy.Offline, VsCodeExecutionSpec? vscode = null)
{
    NodeExecutionSpec specification = new(project, nodeLock ?? approvedNodeLock, kind)
    {
        Inputs = inputs, Entry = entry, Artifacts = artifacts.IsDefault ? [] : artifacts, Network = network, VsCode = vscode
    };
    return workflow.Node(new(name, specification)
    {
        TimeoutSeconds = kind == NodeOperationKind.Restore ? 180 : 90,
        Resources = kind == NodeOperationKind.ExtensionTest ? ["desktop"] : [],
        Arguments = arguments.IsDefault ? [] : arguments
    }, after);
}

static NodeExecutionArtifact JUnit(string path = "@run/results.xml") => new("test", path, ReportFormat: NodeTestReportFormat.JUnit);

ImmutableArray<NodeExecutionInput> ProjectFiles(string project, params string[] paths) =>
    Hash(["test-suite.mjs", project + "/package.json", project + "/package-lock.json", .. paths.Select(path => project + "/" + path)]);

ImmutableArray<NodeExecutionInput> Hash(string[] paths) =>
    [.. paths.Order(StringComparer.Ordinal).Select(path =>
        new NodeExecutionInput(path, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, path))))))];
