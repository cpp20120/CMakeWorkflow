using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Host.Execution;

internal static class NodeProcessContract
{
    internal static void Validate(ProcessWorkflowNode step, WorkspaceReadPaths? paths)
    {
        NodeExecutionSpec node = step.Node!;
        if (step.Executable is not null || step.WorkingDirectory is not null ||
            !Digest(node.ToolchainLock) || node.Kind == NodeOperationKind.Unspecified ||
            !Enum.IsDefined(node.Kind) || !Enum.IsDefined(node.Lifecycle) || !Enum.IsDefined(node.Network) ||
            !Enum.IsDefined(node.Profile) || node.Inputs.IsDefaultOrEmpty || node.Inputs.Length > 256 ||
            node.Artifacts.IsDefault || node.Artifacts.Length > 32 ||
            step.Arguments?.Any(arg => arg.Length > 4096 || arg.Contains('\0', StringComparison.Ordinal)) == true)
        {
            throw new InvalidDataException("Invalid typed Node.js process step.");
        }

        if (node.Project != ".")
        {
            RequireRelative(node.Project);
        }

        if (paths is not null)
        {
            _ = paths.Require(Path.Combine(paths.WorkspaceDirectory, node.Project));
        }

        HashSet<string> inputs = new(StringComparer.Ordinal);
        foreach (NodeExecutionInput input in node.Inputs)
        {
            if (input is null || !Digest(input.Sha256) || !inputs.Add(input.Path))
            {
                throw new InvalidDataException("Invalid or duplicate Node.js input fingerprint.");
            }

            RequireRelative(input.Path);
        }

        string manifest = node.Project == "." ? "package.json" : node.Project + "/package.json";
        if (!inputs.Contains(manifest))
        {
            throw new InvalidDataException("Node.js steps require a fingerprint for the selected package.json.");
        }

        HashSet<string> outputs = new(StringComparer.Ordinal);
        foreach (NodeExecutionArtifact artifact in node.Artifacts)
        {
            if (artifact is null || !Identifier(artifact.Name) || !outputs.Add(artifact.Name) ||
                artifact.Name.EndsWith(".normalized", StringComparison.Ordinal) ||
                (artifact.ReportFormat is { } format && !Enum.IsDefined(format)))
            {
                throw new InvalidDataException("Invalid or duplicate Node.js artifact declaration.");
            }

            RequireRelative(artifact.Path);
        }

        if (node.Cache && !CacheEligible(node))
        {
            throw new InvalidDataException(
                "A cached Node.js step requires a pinned offline entry point and one run-local data output.");
        }

        if (node.Kind is NodeOperationKind.Test or NodeOperationKind.ExternalTest or NodeOperationKind.ExtensionTest &&
            !node.Artifacts.Any(output =>
                output.Required && output.ReportFormat is { } format && format is not (NodeTestReportFormat.Lcov
                    or NodeTestReportFormat.Istanbul or NodeTestReportFormat.Discovery)))
        {
            throw new InvalidDataException("Test steps require a structured report artifact.");
        }

        bool vscode = node.Kind is NodeOperationKind.ExtensionTest or NodeOperationKind.VsCodeCli;
        if (vscode != (node.VsCode is not null))
        {
            throw new InvalidDataException("VS Code steps require a distribution and isolation policy.");
        }

        if (node.VsCode is { } extension)
        {
            if (!Digest(extension.DistributionLock) || !Enum.IsDefined(extension.Display))
            {
                throw new InvalidDataException("Invalid VS Code distribution lock or display policy.");
            }

            if (extension.TestWorkspace != ".")
            {
                RequireRelative(extension.TestWorkspace);
            }

            if (node.Kind == NodeOperationKind.ExtensionTest || extension.TestEntry is not null)
            {
                RequireRelative(extension.TestEntry);
            }
        }

        if (node.Kind is NodeOperationKind.EntryPoint or NodeOperationKind.LocalTool or NodeOperationKind.ExternalTest
            or
            NodeOperationKind.Publish or NodeOperationKind.PublishPlan)
        {
            RequireRelative(node.Entry);
        }
        else if (node.Entry is not null && !Identifier(node.Entry))
        {
            throw new InvalidDataException("Invalid Node.js script name.");
        }

        if (node.Kind == NodeOperationKind.Script && node.Entry is null)
        {
            throw new InvalidDataException("A script node requires a declared package script name.");
        }

        if (node.Kind is NodeOperationKind.EntryPoint or NodeOperationKind.ExternalTest &&
            !inputs.Contains(node.Project == "." ? node.Entry! : node.Project + "/" + node.Entry))
        {
            throw new InvalidDataException(
                "Node.js entry points require a fingerprint for the executable source file.");
        }

        if (node.Kind is NodeOperationKind.Publish or NodeOperationKind.PublishPlan &&
            !inputs.Contains(node.Project == "." ? node.Entry! : node.Project + "/" + node.Entry))
        {
            throw new InvalidDataException("Publication requires a fingerprinted local npm archive.");
        }

        if (node.VsCode?.TestEntry is { } testEntry && !inputs.Contains(testEntry))
        {
            throw new InvalidDataException("VS Code test entry points must be fingerprinted.");
        }

        bool publish = node.Kind == NodeOperationKind.Publish;
        if (node.AuthorizePublication != publish || (publish &&
                                                     (node.Network != NodeNetworkPolicy.AllowRegistry ||
                                                      !Uri.TryCreate(node.Registry, UriKind.Absolute, out Uri? uri) ||
                                                      uri.Scheme != Uri.UriSchemeHttps ||
                                                      uri.UserInfo.Length != 0 || uri.Query.Length != 0 ||
                                                      uri.Fragment.Length != 0)) ||
            (!publish && node.Registry is not null))
        {
            throw new InvalidDataException(
                "Publication requires a separate authorized operation and an explicit HTTPS registry.");
        }

        if (step.Environment is { } environment && environment.Keys.Any(key => !Identifier(key) ||
                                                                               !(key.StartsWith("CMWF_INPUT_",
                                                                                       StringComparison.Ordinal) ||
                                                                                   key is "CI" or "TZ" or "LANG")))
        {
            throw new InvalidDataException(
                "Only CI, TZ, LANG and declared CMWF_INPUT_* overrides are supported in Node.js manifests.");
        }
    }

    internal static bool CacheEligible(NodeExecutionSpec node) =>
        node.Kind == NodeOperationKind.EntryPoint && node.Network == NodeNetworkPolicy.Offline &&
        node.Lifecycle == NodeLifecyclePolicy.Disabled && node.Profile == NodeDiagnosticProfile.None &&
        node.Artifacts is [{ Required: true, ReportFormat: null } artifact] &&
        artifact.Path.StartsWith("@run/", StringComparison.Ordinal) &&
        node.Inputs.Any(input => input.Path == (node.Project == "." ? node.Entry : node.Project + "/" + node.Entry));

    private static bool Identifier(string? value) => value is { Length: > 0 and <= 128 } &&
                                                     char.IsAsciiLetterOrDigit(value[0]) &&
                                                     value.All(character =>
                                                         char.IsAsciiLetterOrDigit(character) ||
                                                         character is '.' or '_' or '-' or ':');

    private static bool Digest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    private static void RequireRelative(string? path)
    {
        if (path is not { Length: > 0 and <= 4096 } || path.Contains('\\', StringComparison.Ordinal) ||
            path.Contains(':', StringComparison.Ordinal) ||
            path.Any(char.IsControl) ||
            path.Split('/').Any(part => part is "" or "." or ".." || part.TrimEnd(' ', '.') != part))
        {
            throw new InvalidDataException("Expected a confined Workspace-relative Node.js path.");
        }
    }
}