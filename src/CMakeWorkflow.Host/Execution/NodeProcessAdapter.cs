using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Node.Tooling;

namespace CMakeWorkflow.Host.Execution;

/// <summary>Materializes an admitted Node.js request into the shared supervised process launch.</summary>
internal static class NodeProcessAdapter
{
    private static readonly string[] ConfigurationNames =
        ["package.json", ".npmrc", ".yarnrc", ".yarnrc.yml", ".pnpmfile.cjs", ".pnpmfile.mjs", "pnpm-workspace.yaml"];

    private static readonly string[] LockNames =
        ["npm-shrinkwrap.json", "package-lock.json", "pnpm-lock.yaml", "yarn.lock"];

    internal static async Task<ProcessStartInfo> PrepareAsync(ProcessWorkflowNode step, WorkspaceReadPaths paths,
        string output, string log, CancellationToken cancellationToken, NodeToolchainService? toolchains = null)
    {
        NodeExecutionSpec node = step.Node!;
        string directory = paths.Require(Path.Combine(paths.WorkspaceDirectory, node.Project));
        await VerifyInputsAsync(node, directory, paths, cancellationToken);
        NodeToolchainInstallation tools =
            await (toolchains ?? new NodeToolchainService()).VerifyAsync(node.ToolchainLock, cancellationToken);
        string installationRoot = FindInstallationRoot(directory, paths, tools.PackageManager.Flavor);
        if (node.Kind == NodeOperationKind.Restore && !paths.Contains(installationRoot))
        {
            throw new InvalidDataException("Node.js restore root is outside the Workspace.");
        }

        string runInput = paths.Require(Path.Combine(output, Path.GetFileNameWithoutExtension(log) + ".inputs"));
        _ = Directory.CreateDirectory(runInput);
        foreach (NodeExecutionArtifact artifact in node.Artifacts)
        {
            string declared = paths.Require(NodeArtifactPublisher.Source(artifact, paths, runInput));
            if (Path.Exists(declared))
            {
                throw new InvalidDataException("A declared Node.js output already exists: " + artifact.Path);
            }
        }

        ProcessStartInfo launch = node.VsCode is { } vscode
            ? await VsCodeProcessAdapter.PrepareAsync(step, vscode, directory, runInput, paths, cancellationToken)
            : await PrepareNodeAsync(step, paths, tools, directory, installationRoot, runInput, cancellationToken);
        foreach ((string key, string value) in step.Environment ?? [])
        {
            launch.Environment[key] = value;
        }

        launch.Environment["CMWF_ARTIFACT_DIRECTORY"] = runInput;
        return launch;
    }

    private static async Task<ProcessStartInfo> PrepareNodeAsync(ProcessWorkflowNode step, WorkspaceReadPaths paths,
        NodeToolchainInstallation tools, string directory, string installationRoot, string runInput,
        CancellationToken cancellationToken)
    {
        NodeExecutionSpec node = step.Node!;
        bool manager = false;
        List<string> args = [];
        string cwd = directory;
        switch (node.Kind)
        {
            case NodeOperationKind.Restore:
                RefuseArguments(step);
                string lockfile = RequiredLock(installationRoot, tools.PackageManager.Flavor);
                string lockRelative = Path.GetRelativePath(paths.WorkspaceDirectory, lockfile)
                    .Replace(Path.DirectorySeparatorChar, '/');
                if (!node.Inputs.Any(input => input.Path == lockRelative))
                {
                    throw new InvalidDataException("Restore requires a fingerprint for its package manager lockfile.");
                }

                manager = true;
                cwd = installationRoot;
                args.AddRange(NodePackageInvocations.Restore(tools.PackageManager.Flavor, node));
                break;
            case NodeOperationKind.Script:
            case NodeOperationKind.Build:
            case NodeOperationKind.Test:
                string script = node.Entry ?? (node.Kind == NodeOperationKind.Build ? "build" : "test");
                await RequireScriptAsync(paths, directory, script, cancellationToken);
                manager = true;
                args.AddRange(NodePackageInvocations.Script(tools.PackageManager.Flavor, script, step.Arguments ?? []));
                break;
            case NodeOperationKind.EntryPoint:
            case NodeOperationKind.ExternalTest:
                AddProfile(node.Profile, runInput, args);
                args.Add(RequiredFile(paths, directory, node.Entry!));
                args.AddRange(step.Arguments ?? []);
                break;
            case NodeOperationKind.Compile:
            case NodeOperationKind.TypeCheck:
            case NodeOperationKind.Lint:
            case NodeOperationKind.FormatCheck:
            case NodeOperationKind.ViteBuild:
            case NodeOperationKind.LocalTool:
            case NodeOperationKind.Vsix:
                (string entry, string[] defaults) = LocalTool(node);
                AddProfile(node.Profile, runInput, args);
                args.Add(ResolveLocalTool(paths, directory, installationRoot, entry));
                args.AddRange(defaults);
                if (node.Kind == NodeOperationKind.Vsix)
                {
                    RefuseArguments(step);
                    args.Add("--out");
                    args.Add(SingleOutput(node, paths, directory, ".vsix"));
                }

                args.AddRange(step.Arguments ?? []);
                break;
            case NodeOperationKind.Package:
                RefuseArguments(step);
                manager = true;
                args.AddRange(NodePackageInvocations.Package(tools.PackageManager.Flavor, node,
                    SingleOutput(node, paths, directory, ".tgz")));
                break;
            case NodeOperationKind.PublishPlan:
            case NodeOperationKind.Publish:
                RefuseArguments(step);
                manager = true;
                args.AddRange(NodePackageInvocations.Publish(tools.PackageManager.Flavor, node,
                    RequiredFile(paths, directory, node.Entry!)));
                break;
            case NodeOperationKind.Unspecified:
            case NodeOperationKind.ExtensionTest:
            case NodeOperationKind.VsCodeCli:
            default:
                throw new InvalidDataException("Unsupported Node.js operation.");
        }

        ProcessStartInfo start = tools.Environment.CreateStartInfo(manager, cwd, args);
        string cache = paths.Require(Path.Combine(paths.WorkspaceDirectory, ".cmakeworkflow", "node-cache"));
        NodePackageInvocations.Configure(start, tools.PackageManager.Flavor, node, cache, runInput);
        return start;
    }

    private static void AddProfile(NodeDiagnosticProfile profile, string output, List<string> args)
    {
        if (profile == NodeDiagnosticProfile.None)
        {
            return;
        }

        bool cpu = profile == NodeDiagnosticProfile.Cpu;
        args.Add(cpu ? "--cpu-prof" : "--heap-prof");
        args.Add((cpu ? "--cpu-prof-dir=" : "--heap-prof-dir=") + output);
        args.Add((cpu ? "--cpu-prof-name=" : "--heap-prof-name=") + (cpu ? "node.cpuprofile" : "node.heapprofile"));
    }

    private static (string Path, string[] Args) LocalTool(NodeExecutionSpec node) => node.Kind switch
    {
        NodeOperationKind.Compile => ("node_modules/typescript/bin/tsc", []),
        NodeOperationKind.TypeCheck => ("node_modules/typescript/bin/tsc", ["--noEmit"]),
        NodeOperationKind.Lint => ("node_modules/eslint/bin/eslint.js", []),
        NodeOperationKind.FormatCheck => ("node_modules/prettier/bin/prettier.cjs", ["--check"]),
        NodeOperationKind.ViteBuild => ("node_modules/vite/bin/vite.js", ["build"]),
        NodeOperationKind.Vsix => ("node_modules/@vscode/vsce/vsce", ["package"]),
        NodeOperationKind.LocalTool when node.Entry!.StartsWith("node_modules/", StringComparison.Ordinal) => (
            node.Entry, []),
        NodeOperationKind.LocalTool or NodeOperationKind.Unspecified or NodeOperationKind.Restore
            or NodeOperationKind.Script or
            NodeOperationKind.EntryPoint or NodeOperationKind.Build or NodeOperationKind.Test
            or NodeOperationKind.Package or
            NodeOperationKind.PublishPlan or NodeOperationKind.Publish or NodeOperationKind.ExternalTest or
            NodeOperationKind.ExtensionTest or NodeOperationKind.VsCodeCli =>
            throw new InvalidDataException("A local tool must be a JavaScript entry point below node_modules."),
        _ => throw new InvalidDataException("A local tool must be a JavaScript entry point below node_modules.")
    };

    private static string ResolveLocalTool(WorkspaceReadPaths paths, string directory, string installationRoot,
        string entry)
    {
        string path = paths.Require(Path.Combine(directory, entry));
        return File.Exists(path) ? path : RequiredFile(paths, installationRoot, entry);
    }

    private static string SingleOutput(NodeExecutionSpec node, WorkspaceReadPaths paths, string directory,
        string suffix)
    {
        NodeExecutionArtifact output =
            node.Artifacts.SingleOrDefault(item => item.Path.EndsWith(suffix, StringComparison.Ordinal)) ??
            throw new InvalidDataException("Declare the expected " + suffix + " output.");
        string file = paths.Require(Path.Combine(paths.WorkspaceDirectory, output.Path));
        string relative = Path.GetRelativePath(directory, file);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            Path.IsPathRooted(relative) || File.Exists(file))
        {
            throw new InvalidDataException("Package outputs must be fresh files inside the project.");
        }

        _ = Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        return file;
    }

    private static void RefuseArguments(ProcessWorkflowNode step)
    {
        if (step.Arguments is { Count: > 0 })
        {
            throw new InvalidDataException(
                "Restore, packaging and publication use their typed options without forwarded flags.");
        }
    }

    private static string RequiredFile(WorkspaceReadPaths paths, string directory, string name)
    {
        string path = paths.Require(Path.Combine(directory, name));
        return File.Exists(path)
            ? path
            : throw new FileNotFoundException("Required Node.js entry point is not installed.", path);
    }

    private static string FindInstallationRoot(string directory, WorkspaceReadPaths paths, NodeManagerFlavor flavor)
    {
        foreach (string parent in Ancestors(directory, paths.WorkspaceDirectory))
        {
            if (File.Exists(RequiredLock(parent, flavor)))
            {
                return parent;
            }
        }

        return directory;
    }

    private static string RequiredLock(string directory, NodeManagerFlavor flavor) =>
        Path.Combine(directory, flavor switch
        {
            NodeManagerFlavor.BundledNpm or NodeManagerFlavor.Npm => File.Exists(Path.Combine(directory,
                "npm-shrinkwrap.json"))
                ? "npm-shrinkwrap.json"
                : "package-lock.json",
            NodeManagerFlavor.Pnpm => "pnpm-lock.yaml",
            NodeManagerFlavor.YarnClassic or NodeManagerFlavor.YarnModern => "yarn.lock",
            _ => throw new InvalidDataException("Unknown Node.js package manager.")
        });

    private static IEnumerable<string> Ancestors(string directory, string workspace)
    {
        for (string? parent = directory; parent is not null; parent = Path.GetDirectoryName(parent))
        {
            yield return parent;
            if (DirectoryIdentity.PathComparer.Equals(parent, workspace))
            {
                break;
            }
        }
    }

    internal static async Task VerifyInputsAsync(NodeExecutionSpec node, string directory, WorkspaceReadPaths paths,
        CancellationToken cancellationToken)
    {
        foreach (NodeExecutionInput input in node.Inputs)
        {
            await using FileStream stream = OperationArtifactFile.OpenRead(paths.WorkspaceDirectory,
                Path.Combine(paths.WorkspaceDirectory, input.Path));
            if (stream.Length > 256L * 1024 * 1024 ||
                !Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken))
                    .Equals(input.Sha256, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Node.js input changed after planning: " + input.Path);
            }
        }

        HashSet<string> expected = new(node.Inputs.Select(input => input.Path), StringComparer.Ordinal);
        foreach (string parent in Ancestors(directory, paths.WorkspaceDirectory))
        {
            foreach (string name in ConfigurationNames.Concat(LockNames))
            {
                string source = Path.Combine(parent, name);
                string relative = Path.GetRelativePath(paths.WorkspaceDirectory, source)
                    .Replace(Path.DirectorySeparatorChar, '/');
                if (File.Exists(source) && !expected.Contains(relative))
                {
                    throw new InvalidDataException("Undeclared Node.js configuration input: " + relative);
                }

                if (name == ".yarnrc.yml" && File.Exists(source))
                {
                    await using FileStream file = OperationArtifactFile.OpenRead(paths.WorkspaceDirectory, source);
                    if (file.Length > 64 * 1024)
                    {
                        throw new InvalidDataException("Yarn configuration exceeds the supported size.");
                    }

                    byte[] bytes = new byte[(int)file.Length];
                    await file.ReadExactlyAsync(bytes, cancellationToken);
                    string contents = System.Text.Encoding.UTF8.GetString(bytes);
                    if (contents.Contains("plugins", StringComparison.Ordinal) ||
                        contents.Contains("yarnPath", StringComparison.Ordinal))
                    {
                        throw new InvalidDataException(
                            "Admitted Yarn execution requires configuration without custom plugins or launchers.");
                    }
                }
            }
        }
    }

    private static async Task RequireScriptAsync(WorkspaceReadPaths paths, string directory, string name,
        CancellationToken cancellationToken)
    {
        await using FileStream stream =
            OperationArtifactFile.OpenRead(paths.WorkspaceDirectory, Path.Combine(directory, "package.json"));
        if (stream.Length > 1024 * 1024)
        {
            throw new InvalidDataException("Node.js package.json exceeds the supported size.");
        }

        using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!document.RootElement.TryGetProperty("scripts", out JsonElement scripts) ||
            scripts.ValueKind != JsonValueKind.Object || !scripts.TryGetProperty(name, out JsonElement script) ||
            script.ValueKind != JsonValueKind.String)
        {
            throw new InvalidDataException("The selected package does not declare script '" + name + "'.");
        }
    }
}