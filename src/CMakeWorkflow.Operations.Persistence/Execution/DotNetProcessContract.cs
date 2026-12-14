using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Host.Execution;

/// <summary>Structural validation for the .NET v1 typed process manifest.</summary>
internal static class DotNetProcessContract
{
    internal const string InputTreePrefix = "@tree/";
    internal const string ManagedAssemblyPrefix = "@assembly/";
    internal const string DependencyPrefix = "@dep/";

    private static readonly HashSet<string> ProjectExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".csproj", ".fsproj", ".vbproj", ".sln", ".slnx", ".slnf"
    };

    private static readonly HashSet<string> BuildServerProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "UseSharedCompilation", "UseRazorBuildServer"
    };

    internal static void Validate(ProcessWorkflowNode step, WorkspaceReadPaths? paths)
    {
        DotNetExecutionSpec spec = step.DotNet!;
        bool externalTest = IsExternalTest(spec);
        if (step.Executable is not null || step.WorkingDirectory is not null || step.Node is not null ||
            !Digest(spec.ToolchainLock) || !Enum.IsDefined(spec.Kind) || spec.Kind == DotNetOperationKind.Unspecified ||
            spec.Inputs.IsDefault || (spec.Inputs.Length == 0 && !UsesDependencyEntry(spec)) ||
            spec.Inputs.Length > 256 || spec.Artifacts.IsDefault || spec.Artifacts.Length > 32 ||
            spec.PackageSources.IsDefault || spec.PackageSources.Length > 32 || spec.Targets.IsDefault ||
            spec.Targets.Length > 64 ||
            spec.MaxCpuCount is < 1 or > 256 || spec.TestFilter?.Length > 4096 ||
            (spec.Binlog is not null && !Relative(spec.Binlog)) ||
            (spec.OutputDirectory is not null && !Relative(spec.OutputDirectory)) ||
            (spec.NuGetConfig is not null && !Relative(spec.NuGetConfig)) ||
            !Enum.IsDefined(spec.TestRunner) || !Enum.IsDefined(spec.Profile) ||
            (spec.NativeAot && spec.Kind != DotNetOperationKind.Publish) ||
            ((spec.Trimmed || spec.ReadyToRun || spec.SingleFile || spec.SelfContained.HasValue) &&
             spec.Kind != DotNetOperationKind.Publish) ||
            (spec.LockedRestore && spec.Kind != DotNetOperationKind.Restore) ||
            (spec.NoRestore && spec.Kind == DotNetOperationKind.Restore) ||
            (spec.NoBuild && spec.Kind is not (DotNetOperationKind.Test or DotNetOperationKind.Run
                or DotNetOperationKind.Publish or DotNetOperationKind.Pack or DotNetOperationKind.RunFile)) ||
            (spec.StaticGraphRestore && spec.Kind != DotNetOperationKind.Restore) ||
            (spec.ForceEvaluate && spec.Kind != DotNetOperationKind.Restore) ||
            (spec.Offline && spec.Kind != DotNetOperationKind.Restore) ||
            (spec.NuGetConfig is not null && spec.Kind != DotNetOperationKind.Restore) ||
            (spec.OutputDirectory is not null &&
             spec.Kind is not (DotNetOperationKind.Publish or DotNetOperationKind.Pack)) ||
            (spec.PackageSources.Length > 0 && spec.Kind != DotNetOperationKind.Restore) ||
            (spec.Targets.Length > 0 && spec.Kind != DotNetOperationKind.MsBuild) ||
            (spec.Kind != DotNetOperationKind.Test && (spec.TestFilter is not null || spec.ListTests ||
                                                       spec.TestRunner != DotNetTestRunner.Auto)) ||
            (!externalTest && spec.Entry is not null && spec.Kind is not (DotNetOperationKind.RunFile
                or DotNetOperationKind.ExecuteAssembly or DotNetOperationKind.Tool
                or DotNetOperationKind.ExecuteNative)) ||
            (spec.Kind == DotNetOperationKind.MsBuild && spec.Targets.IsDefaultOrEmpty) ||
            (spec.Kind is DotNetOperationKind.RunFile or DotNetOperationKind.Tool or DotNetOperationKind.ExecuteAssembly
                or DotNetOperationKind.ExecuteNative && string.IsNullOrWhiteSpace(spec.Entry)))
        {
            throw new InvalidDataException("Invalid typed .NET process step.");
        }

        ValidateOperationOptions(spec);
        if (spec.Project != ".")
        {
            RequireRelative(spec.Project);
        }

        string extension = Path.GetExtension(spec.Project);
        if (!externalTest && spec.Kind is not (DotNetOperationKind.RunFile or DotNetOperationKind.Tool
                or DotNetOperationKind.ExecuteAssembly or DotNetOperationKind.ExecuteNative) &&
            !ProjectExtensions.Contains(extension) && !IsLocalToolRestore(spec) &&
            !(spec.Kind == DotNetOperationKind.Restore &&
              extension.Equals(".cs", StringComparison.OrdinalIgnoreCase)) &&
            !(spec.Kind == DotNetOperationKind.MsBuild &&
              extension.Equals(".proj", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("The selected file type does not support this .NET operation.");
        }

        if (spec.Project != "." && paths is not null)
        {
            _ = paths.Require(Path.Combine(paths.WorkspaceDirectory, spec.Project));
        }

        if (step.Arguments?.Any(arg => arg.Length > 4096 || arg.Contains('\0', StringComparison.Ordinal)) == true ||
            step.Environment?.Any(item => string.IsNullOrWhiteSpace(item.Key) || item.Value is null) == true)
        {
            throw new InvalidDataException("Invalid .NET process arguments or environment.");
        }

        if (step.Environment?.Keys.Any(key =>
                !(key.StartsWith("CMWF_INPUT_", StringComparison.Ordinal) || key is "CI" or "TZ" or "LANG")) == true)
        {
            throw new InvalidDataException(
                "Only CI, TZ, LANG and declared CMWF_INPUT_* overrides are supported in .NET manifests.");
        }

        if (step.Arguments is { Count: > 0 } && !externalTest && spec.Kind is not (DotNetOperationKind.Run
                or DotNetOperationKind.RunFile or
                DotNetOperationKind.ExecuteAssembly or DotNetOperationKind.Tool or DotNetOperationKind.ExecuteNative))
        {
            throw new InvalidDataException("Arguments are supported only for explicit application and tool execution.");
        }

        HashSet<string> inputs = new(StringComparer.Ordinal);
        foreach (NodeExecutionInput input in spec.Inputs)
        {
            if (input is null || input.Path is null || !Digest(input.Sha256))
            {
                throw new InvalidDataException("Invalid .NET input fingerprint.");
            }

            RequireRelative(input.Path.StartsWith(InputTreePrefix, StringComparison.Ordinal)
                ? input.Path[InputTreePrefix.Length..]
                : input.Path);
            if (!inputs.Add(input.Path))
            {
                throw new InvalidDataException("Duplicate .NET input fingerprint.");
            }
        }

        if (spec.Project != "." && spec.Kind != DotNetOperationKind.Tool && !inputs.Contains(spec.Project))
        {
            throw new InvalidDataException("The selected .NET project or solution must be fingerprinted.");
        }

        if (externalTest)
        {
            ValidateExternalTest(spec, inputs);
        }

        if (spec.Kind is DotNetOperationKind.RunFile or DotNetOperationKind.ExecuteAssembly &&
            !UsesDependencyEntry(spec))
        {
            RequireRelative(spec.Entry!);
            if (!inputs.Contains(spec.Entry!))
            {
                throw new InvalidDataException("The selected .NET entry must be fingerprinted.");
            }
        }

        if (spec.Kind == DotNetOperationKind.ExecuteNative && !UsesDependencyEntry(spec))
        {
            RequireRelative(spec.Entry!);
            if (!inputs.Contains(spec.Entry!))
            {
                throw new InvalidDataException(
                    "The native executable entry must be fingerprinted or reference a required dependency artifact.");
            }
        }

        if (spec.Kind == DotNetOperationKind.Tool &&
            !inputs.Any(input => Path.GetFileName(input) == "dotnet-tools.json"))
        {
            throw new InvalidDataException(
                "A .NET tool operation requires a fingerprinted local dotnet-tools.json manifest.");
        }

        HashSet<string> artifacts = new(StringComparer.Ordinal);
        foreach (NodeExecutionArtifact artifact in spec.Artifacts)
        {
            if (artifact is null || artifact.Path is null || string.IsNullOrWhiteSpace(artifact.Name) ||
                artifact.Name.Length > 128 ||
                !artifacts.Add(artifact.Name) || (artifact.ReportFormat is { } format && !Enum.IsDefined(format)))
            {
                throw new InvalidDataException("Invalid .NET artifact declaration.");
            }

            RequireRelative(ArtifactPayloadPath(artifact));
            if (IsManagedAssemblyArtifact(artifact) &&
                (spec.Kind is not (DotNetOperationKind.Build or DotNetOperationKind.Rebuild
                     or DotNetOperationKind.Publish) ||
                 spec.NativeAot || spec.SingleFile || spec.Cache || !artifact.Required ||
                 artifact.ReportFormat is not null ||
                 !artifact.Path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException(
                    "A managed assembly bundle must declare a required .dll output from an uncached multi-file .NET build or publish.");
            }
        }

        if (spec.GlobalProperties?.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Key.Length > 128 ||
                                               pair.Value is null || pair.Value.Length > 4096 ||
                                               pair.Key.Contains('=', StringComparison.Ordinal) ||
                                               pair.Key.Contains(';', StringComparison.Ordinal)) == true)
        {
            throw new InvalidDataException("Invalid .NET global property.");
        }

        foreach (string target in spec.Targets)
        {
            if (string.IsNullOrWhiteSpace(target) || target.Length > 256 ||
                target.Contains(';', StringComparison.Ordinal) ||
                target.Contains('\0', StringComparison.Ordinal))
            {
                throw new InvalidDataException("Invalid explicit MSBuild target.");
            }
        }

        foreach (string source in spec.PackageSources)
        {
            if (!Uri.TryCreate(source, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("https" or "file") ||
                uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            {
                throw new InvalidDataException("Package sources must be explicit HTTPS or file URIs.");
            }
        }

        if (spec.Offline && (spec.PackageSources.IsDefaultOrEmpty ||
                             spec.PackageSources.Any(source =>
                                 !source.StartsWith("file:", StringComparison.OrdinalIgnoreCase))))
        {
            throw new InvalidDataException("Offline restore requires one or more explicit local file package sources.");
        }

        DotNetRestoreContract.Validate(spec);
        ValidateDiagnostics(spec);
        if (spec.Cache && !CacheEligible(spec))
        {
            throw new InvalidDataException("This .NET operation is not eligible for Action Cache.");
        }
    }

    private static void ValidateDiagnostics(DotNetExecutionSpec spec)
    {
        if (spec.Profile == DotNetDiagnosticProfile.Native &&
            spec.Kind is not (DotNetOperationKind.ExecuteAssembly or DotNetOperationKind.ExecuteNative))
        {
            throw new InvalidDataException(
                "Native profiling requires direct ExecuteAssembly or ExecuteNative execution.");
        }

        if (spec.Profile == DotNetDiagnosticProfile.EventPipe &&
            (spec.Kind is not (DotNetOperationKind.Run or DotNetOperationKind.RunFile
                 or DotNetOperationKind.ExecuteAssembly) ||
             spec.Artifacts.Count(artifact =>
                 artifact.Path.StartsWith("@run/", StringComparison.Ordinal) &&
                 artifact.Path.EndsWith(".nettrace", StringComparison.OrdinalIgnoreCase)) != 1))
        {
            throw new InvalidDataException(
                "EventPipe requires one declared run-local .nettrace artifact on an application execution operation.");
        }

        if (spec.Artifacts.Any(artifact => artifact.Name.StartsWith("dotnet.diagnostics.", StringComparison.Ordinal)))
        {
            throw new InvalidDataException(
                "The dotnet.diagnostics.* artifact names are reserved for generated diagnostic evidence.");
        }

        if (!Enum.IsDefined(spec.BinlogRetention) ||
            (spec.Binlog is null && spec.BinlogRetention != DotNetBinlogRetention.SanitizedEvidence))
        {
            throw new InvalidDataException(
                "A binary log retention policy requires explicit MSBuild binary log collection.");
        }

        if (spec.Binlog is not { } binlog)
        {
            if (spec.Artifacts.Any(artifact => artifact.Path.EndsWith(".binlog", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException(
                    "Publishing a .binlog artifact requires explicit binary log collection and PublishRaw retention.");
            }

            return;
        }

        if (spec.Kind is not (DotNetOperationKind.Build or DotNetOperationKind.Rebuild or DotNetOperationKind.Clean or
            DotNetOperationKind.Publish or DotNetOperationKind.Pack or DotNetOperationKind.MsBuild))
        {
            throw new InvalidDataException(
                "MSBuild binary logs are supported for build, rebuild, clean, publish, pack and explicit MSBuild operations. Restore logging is refused because it can disclose feed credentials.");
        }

        if (!binlog.EndsWith(".binlog", StringComparison.OrdinalIgnoreCase) || binlog.AsSpan().ContainsAny(';', '"'))
        {
            throw new InvalidDataException(
                "Expected a confined .binlog path without MSBuild logger argument separators.");
        }

        NodeExecutionArtifact[] raw =
            [.. spec.Artifacts.Where(artifact => artifact.Path.Equals(binlog, StringComparison.OrdinalIgnoreCase))];
        if (spec.BinlogRetention == DotNetBinlogRetention.PublishRaw)
        {
            if (raw is not [{ Required: true, ReportFormat: null } declared] || declared.Path != binlog ||
                spec.Artifacts.Any(artifact =>
                    artifact.Path != binlog && artifact.Path.EndsWith(".binlog", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException(
                    "Publishing a raw binary log requires exactly one matching, required artifact without a report formatter.");
            }
        }
        else if (raw.Length != 0 || spec.Artifacts.Any(artifact =>
                     artifact.Path.EndsWith(".binlog", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException(
                "Raw binary logs are excluded from artifacts unless BinlogRetention is explicitly PublishRaw. Remove the raw artifact to receive only structured evidence.");
        }
    }

    internal static bool UsesDependencyEntry(DotNetExecutionSpec spec) =>
        spec.Kind is DotNetOperationKind.ExecuteAssembly or DotNetOperationKind.ExecuteNative &&
        spec.Entry?.StartsWith(DependencyPrefix, StringComparison.Ordinal) == true;

    internal static bool IsManagedAssemblyArtifact(NodeExecutionArtifact artifact) =>
        artifact.Path.StartsWith(ManagedAssemblyPrefix, StringComparison.Ordinal);

    internal static string ArtifactPayloadPath(NodeExecutionArtifact artifact) => IsManagedAssemblyArtifact(artifact)
        ? artifact.Path[ManagedAssemblyPrefix.Length..]
        : artifact.Path;

    internal static bool IsExternalTest(DotNetExecutionSpec spec) =>
        spec.Kind == DotNetOperationKind.Test && spec.TestRunner == DotNetTestRunner.External;

    internal static bool IsLocalToolRestore(DotNetExecutionSpec spec) =>
        spec.Kind == DotNetOperationKind.Restore && Path.GetFileName(spec.Project) == "dotnet-tools.json";

    private static void ValidateOperationOptions(DotNetExecutionSpec spec)
    {
        if (spec.NativeAot && (spec.RuntimeIdentifier is null || spec.SelfContained == false || spec.ReadyToRun ||
                               spec.SingleFile))
        {
            throw new InvalidDataException(
                "NativeAOT publication requires an explicit RID and self-contained output. ReadyToRun and PublishSingleFile are unavailable for NativeAOT.");
        }

        if (spec.Trimmed && spec.SelfContained == false)
        {
            throw new InvalidDataException("Trimmed publication requires self-contained output.");
        }

        if ((spec.SingleFile || spec.ReadyToRun || spec.SelfContained == true) && spec.RuntimeIdentifier is null)
        {
            throw new InvalidDataException(
                "Self-contained, single-file and ReadyToRun publications require an explicit RID.");
        }

        if (spec.Kind == DotNetOperationKind.Run &&
            Path.GetExtension(spec.Project).ToUpperInvariant() is ".SLN" or ".SLNX" or ".SLNF")
        {
            throw new InvalidDataException(
                ".NET Run requires an executable project. Select a project instead of a solution.");
        }

        if (spec.Kind == DotNetOperationKind.RunFile &&
            !string.Equals(Path.GetExtension(spec.Entry), ".cs", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("RunFile requires a Workspace-relative C# source file.");
        }

        if (spec.Kind == DotNetOperationKind.Tool &&
            (spec.Entry is not { Length: > 0 and <= 128 } tool || !char.IsAsciiLetterOrDigit(tool[0]) ||
             tool.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '-' or '_'))))
        {
            throw new InvalidDataException("Tool requires an explicit local .NET tool command name.");
        }

        if (spec.Kind is DotNetOperationKind.Tool or DotNetOperationKind.ExecuteAssembly
                or DotNetOperationKind.ExecuteNative or DotNetOperationKind.FormatVerify ||
            IsLocalToolRestore(spec))
        {
            if (spec.Configuration is not null || spec.Platform is not null || spec.Framework is not null ||
                spec.RuntimeIdentifier is not null || spec.MaxCpuCount is not null ||
                spec.GlobalProperties is { Count: > 0 })
            {
                throw new InvalidDataException(
                    "The selected .NET operation does not accept MSBuild configuration, framework, RID, CPU or property settings.");
            }
        }

        if (IsLocalToolRestore(spec) && (spec.LockedRestore || spec.Offline || spec.StaticGraphRestore ||
                                         spec.ForceEvaluate || spec.Binlog is not null))
        {
            throw new InvalidDataException(
                "Local tool restore uses exact versions from dotnet-tools.json. Project restore and offline switches are unavailable for the SDK tool restore command.");
        }

        if (spec.GlobalProperties?.Any(property => BuildServerProperties.Contains(property.Key) &&
                                                   !string.Equals(property.Value, "false",
                                                       StringComparison.OrdinalIgnoreCase)) == true)
        {
            throw new InvalidDataException(
                ".NET operations disable shared Roslyn and Razor compilation servers. Remove the conflicting global property.");
        }
    }

    private static void ValidateExternalTest(DotNetExecutionSpec spec, HashSet<string> inputs)
    {
        if (spec.Project != "." || spec.Entry is not { } entry || !Relative(entry) || !inputs.Contains(entry))
        {
            throw new InvalidDataException(
                "An external .NET test requires Project '.', a Workspace-relative executable Entry, and its input fingerprint.");
        }

        if (spec.ListTests || spec.TestFilter is not null || spec.Configuration is not null ||
            spec.Platform is not null ||
            spec.Framework is not null || spec.RuntimeIdentifier is not null || spec.MaxCpuCount is not null ||
            spec.GlobalProperties is { Count: > 0 } || spec.NoBuild || spec.Binlog is not null)
        {
            throw new InvalidDataException(
                "External .NET tests accept their own argument list. SDK build options, discovery switches, filters and binary logs are unavailable.");
        }

        if (!spec.Artifacts.Any(artifact => artifact is
            {
                Required: true, ReportFormat: NodeTestReportFormat.Structured or
                NodeTestReportFormat.Trx or NodeTestReportFormat.JUnit or NodeTestReportFormat.Discovery
            }))
        {
            throw new InvalidDataException(
                "An external .NET test requires an explicit Structured, TRX, JUnit or Discovery report artifact.");
        }
    }

    // P13 v1 only admits deterministic Pack with locked restore evidence, declared input fingerprints,
    // and a package file inside its explicitly owned run-local output directory. This is still only
    // available when Host trust is enabled: imported files and build-time tools remain caller-declared.
    internal static bool CacheEligible(DotNetExecutionSpec spec) =>
        spec.Kind == DotNetOperationKind.Pack && spec.NoRestore && spec.NoBuild && spec.Binlog is null &&
        spec.Profile == DotNetDiagnosticProfile.None &&
        spec.OutputDirectory is { } outputDirectory && outputDirectory.StartsWith("@run/", StringComparison.Ordinal) &&
        spec.Artifacts is [{ Required: true, Path: var path, ReportFormat: null }] &&
        path.StartsWith(outputDirectory + "/", StringComparison.Ordinal) &&
        (path.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase) ||
         path.EndsWith(".snupkg", StringComparison.OrdinalIgnoreCase)) &&
        spec.GlobalProperties is { } properties &&
        properties.TryGetValue("Deterministic", out string? deterministic) &&
        deterministic.Equals("true", StringComparison.OrdinalIgnoreCase) &&
        properties.TryGetValue("ContinuousIntegrationBuild", out string? ci) &&
        ci.Equals("true", StringComparison.OrdinalIgnoreCase) &&
        spec.Inputs.Any(input => input.Path.EndsWith("packages.lock.json", StringComparison.OrdinalIgnoreCase)) &&
        spec.Inputs.Any(input => input.Path.EndsWith("project.assets.json", StringComparison.OrdinalIgnoreCase));

    private static void RequireRelative(string path)
    {
        if (!Relative(path))
        {
            throw new InvalidDataException("Expected a confined Workspace-relative .NET path.");
        }
    }

    private static bool Relative(string? path) => path is { Length: > 0 and <= 4096 } && !Path.IsPathRooted(path) &&
                                                  !path.Contains('\\', StringComparison.Ordinal) &&
                                                  !path.Contains(':', StringComparison.Ordinal) &&
                                                  !path.Any(char.IsControl) && !path.Split('/').Any(part =>
                                                      part is ".." or "." or "" || part.TrimEnd(' ', '.') != part);

    private static bool Digest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
}