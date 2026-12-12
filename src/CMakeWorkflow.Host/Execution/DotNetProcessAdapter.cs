using System.Diagnostics;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.DotNet.Tooling;

namespace CMakeWorkflow.Host.Execution;

/// <summary>Converts a validated SDK-bound .NET request to a supervised dotnet process.</summary>
internal static class DotNetProcessAdapter
{
    internal static async Task VerifyInputsAsync(DotNetExecutionSpec spec, WorkspaceReadPaths paths, CancellationToken ct)
    {
        foreach (NodeExecutionInput input in spec.Inputs)
        {
            ct.ThrowIfCancellationRequested();
            string path = paths.Require(Path.Combine(paths.WorkspaceDirectory, input.Path));
            if (!File.Exists(path))
            {
                throw new FileNotFoundException("A declared .NET input is missing.", input.Path);
            }

            await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            string digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(digest), Convert.FromHexString(input.Sha256)))
            {
                throw new InvalidDataException("A declared .NET input changed: " + input.Path);
            }
        }
    }

    internal static async Task<ProcessStartInfo> PrepareAsync(ProcessWorkflowNode step, ProcessWorkflowManifest manifest,
        IReadOnlyDictionary<string, ProcessNodeReport> reports, WorkspaceReadPaths paths,
        string output, string log, CancellationToken ct)
    {
        DotNetExecutionSpec spec = step.DotNet!;
        await VerifyInputsAsync(spec, paths, ct);
        DotNetToolchainInstallation tools = await new DotNetToolchainService().VerifyAsync(spec.ToolchainLock, ct);
        if (spec.Kind == DotNetOperationKind.RunFile &&
            (!Version.TryParse(tools.SdkVersion, out Version? sdkVersion) || sdkVersion.Major < 10))
        {
            throw new InvalidDataException("File-based C# execution requires an admitted .NET 10 SDK or newer.");
        }

        string project = spec.Project == "." ? paths.WorkspaceDirectory :
            paths.Require(Path.Combine(paths.WorkspaceDirectory, spec.Project));
        bool fileExecution = spec.Kind is DotNetOperationKind.RunFile or DotNetOperationKind.Tool or DotNetOperationKind.ExecuteAssembly or DotNetOperationKind.ExecuteNative;
        if (fileExecution ? !Directory.Exists(project) : !File.Exists(project) || !IsProject(project))
        {
            throw new InvalidDataException(".NET operation must select a supported project, solution, or Workspace directory.");
        }

        bool nativeMtp = spec.Kind == DotNetOperationKind.Test && await DotNetTestCommand.ResolveRunnerAsync(
            project, tools.SdkVersion, spec.TestRunner, paths, ct) == DotNetTestRunner.MicrosoftTestingPlatform;
        string cliHome = paths.Require(Path.Combine(output, "dotnet-cli-home"));
        string packageStore = paths.Require(Path.Combine(paths.WorkspaceDirectory, ".cmakeworkflow", "dotnet-packages"));
        string runInput = paths.Require(Path.Combine(output, Path.GetFileNameWithoutExtension(log) + ".inputs"));
        _ = Directory.CreateDirectory(cliHome);
        _ = Directory.CreateDirectory(packageStore);
        _ = Directory.CreateDirectory(runInput);
        foreach (NodeExecutionArtifact artifact in spec.Artifacts)
        {
            string declared = paths.Require(NodeArtifactPublisher.Source(artifact, paths, runInput));
            if (Path.Exists(declared))
            {
                throw new InvalidDataException("A declared .NET output already exists: " + artifact.Path);
            }
        }
        List<string> args = [];
        foreach (string source in spec.PackageSources)
        {
            if (Uri.TryCreate(source, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeFile)
            {
                _ = paths.Require(uri.LocalPath);
            }
        }
        string command = spec.Kind switch
        {
            DotNetOperationKind.Restore => "restore",
            DotNetOperationKind.Build => "build",
            DotNetOperationKind.Rebuild => "build",
            DotNetOperationKind.Clean => "clean",
            DotNetOperationKind.Test => "test",
            DotNetOperationKind.Run => "run",
            DotNetOperationKind.ExecuteAssembly => "exec",
            DotNetOperationKind.Publish => "publish",
            DotNetOperationKind.Pack => "pack",
            DotNetOperationKind.FormatVerify => "format",
            DotNetOperationKind.MsBuild => "msbuild",
            DotNetOperationKind.RunFile => "run",
            DotNetOperationKind.Tool => "tool",
            DotNetOperationKind.ExecuteNative => "",
            DotNetOperationKind.Unspecified => throw new NotImplementedException(),
            _ => throw new InvalidDataException("Unsupported .NET operation.")
        };
        string? nativeExecutable = null;
        if (spec.Kind == DotNetOperationKind.ExecuteNative)
        {
            nativeExecutable = await ResolveNativeEntryAsync(step, manifest, reports, paths, output, ct);
        }
        else
        {
            args.Add(command);
        }

        if (spec.Kind == DotNetOperationKind.RunFile)
        {
            args.Add("--disable-build-servers");
            args.Add(paths.Require(Path.Combine(paths.WorkspaceDirectory, spec.Entry!)));
            Add(args, "--configuration", spec.Configuration);
            args.Add("--");
            args.AddRange(step.Arguments ?? []);
        }
        else if (spec.Kind is DotNetOperationKind.ExecuteAssembly or DotNetOperationKind.Tool)
        {
            args.Add(spec.Kind == DotNetOperationKind.ExecuteAssembly
                ? paths.Require(Path.Combine(paths.WorkspaceDirectory, spec.Entry!)) : "run");
            if (spec.Kind == DotNetOperationKind.Tool)
            {
                args.Add(spec.Entry!);
            }

            if (spec.Kind == DotNetOperationKind.Tool && step.Arguments is { Count: > 0 })
            {
                args.Add("--");
            }

            args.AddRange(step.Arguments ?? []);
        }
        else if (spec.Kind == DotNetOperationKind.ExecuteNative)
        {
            args.AddRange(step.Arguments ?? []);
        }
        else
        {
            if (spec.Kind == DotNetOperationKind.FormatVerify)
            {
                args.Add(project);
                args.Add("--verify-no-changes");
                args.Add("--no-restore");
            }
            else if (spec.Kind == DotNetOperationKind.MsBuild)
            {
                args.Add(project);
                args.Add("-t:" + string.Join(';', spec.Targets));
                Property(args, "Configuration", spec.Configuration);
                Property(args, "TargetFramework", spec.Framework);
                Property(args, "RuntimeIdentifier", spec.RuntimeIdentifier);
            }
            else
            {
                if (spec.Kind == DotNetOperationKind.Run)
                {
                    args.Add("--project");
                    args.Add(project);
                }
                else if (nativeMtp)
                {
                    Add(args, Path.GetExtension(project).ToUpperInvariant() is ".SLN" or ".SLNX" or ".SLNF"
                        ? "--solution" : "--project", project);
                }
                else
                {
                    args.Add(project);
                }

                if (spec.Kind == DotNetOperationKind.Restore)
                {
                    Property(args, "Configuration", spec.Configuration);
                }
                else
                {
                    Add(args, "--configuration", spec.Configuration);
                }

                if (spec.Kind is DotNetOperationKind.Restore or DotNetOperationKind.Pack)
                {
                    Property(args, "TargetFramework", spec.Framework);
                }
                else
                {
                    Add(args, "--framework", spec.Framework);
                }

                Add(args, "--runtime", spec.RuntimeIdentifier);
                if (spec.Kind == DotNetOperationKind.Rebuild)
                {
                    args.Add("-t:Rebuild");
                }

                if (spec.Kind is not DotNetOperationKind.Restore and not DotNetOperationKind.Clean)
                {
                    args.Add("--no-restore");
                }

                if (spec.NoBuild)
                {
                    args.Add("--no-build");
                }
            }
            if (!nativeMtp && spec.Kind is DotNetOperationKind.Restore or DotNetOperationKind.Build or DotNetOperationKind.Rebuild or
                DotNetOperationKind.Clean or DotNetOperationKind.Test or DotNetOperationKind.Publish or DotNetOperationKind.Pack or
                DotNetOperationKind.Run or DotNetOperationKind.RunFile)
            {
                args.Add("--disable-build-servers");
            }

            if (spec.Kind == DotNetOperationKind.MsBuild)
            {
                args.Add("-nodeReuse:false");
                Property(args, "UseSharedCompilation", "false");
            }
            if (spec.Kind == DotNetOperationKind.Restore)
            {
                if (spec.LockedRestore)
                {
                    args.Add("--locked-mode");
                }

                if (spec.ForceEvaluate)
                {
                    args.Add("--force-evaluate");
                }

                if (spec.StaticGraphRestore)
                {
                    Property(args, "RestoreUseStaticGraphEvaluation", "true");
                }

                if (spec.Offline)
                {
                    Property(args, "NuGetAudit", "false");
                }

                if (spec.NuGetConfig is { } config)
                {
                    Add(args, "--configfile", paths.Require(Path.Combine(paths.WorkspaceDirectory, config)));
                }

                foreach (string source in spec.PackageSources)
                {
                    Add(args, "--source", source);
                }
            }
            if (spec.Kind == DotNetOperationKind.Test)
            {
                NodeExecutionArtifact? trx = spec.Artifacts.SingleOrDefault(artifact => artifact.ReportFormat == NodeTestReportFormat.Trx);
                DotNetTestCommand.AddEvidenceArguments(args, spec, nativeMtp ? DotNetTestRunner.MicrosoftTestingPlatform : DotNetTestRunner.VSTest,
                    trx is null ? null : ResolveDeclaredPath(trx.Path, paths, runInput));
            }
            if ((spec.Kind is DotNetOperationKind.Publish or DotNetOperationKind.Pack) && spec.OutputDirectory is { } dir)
            {
                Add(args, "--output", ResolveDeclaredPath(dir, paths, runInput));
            }

            if (spec.Kind == DotNetOperationKind.Publish)
            {
                if (spec.NativeAot)
                {
                    Property(args, "PublishAot", "true");
                }

                if (spec.Trimmed)
                {
                    Property(args, "PublishTrimmed", "true");
                }

                if (spec.ReadyToRun)
                {
                    Property(args, "PublishReadyToRun", "true");
                }

                if (spec.SingleFile)
                {
                    Property(args, "PublishSingleFile", "true");
                }

                if (spec.SelfContained is { } self)
                {
                    Property(args, "SelfContained", self ? "true" : "false");
                }
            }
            if (spec.MaxCpuCount is { } count)
            {
                if (nativeMtp)
                {
                    throw new InvalidDataException("The Microsoft.Testing.Platform SDK test command does not forward MSBuild MaxCpuCount. Build separately with MaxCpuCount and use NoBuild for this test step.");
                }

                args.Add("-m:" + count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            if (spec.Binlog is { } binlog)
            {
                args.Add("-bl:" + ResolveDeclaredPath(binlog, paths, runInput) + ";ProjectImports=None");
            }

            if (spec.Platform is { } platform)
            {
                Property(args, "Platform", platform);
            }

            if (spec.GlobalProperties is { } properties)
            {
                foreach ((string name, string value) in properties)
                {
                    Property(args, name, value);
                }
            }

            if (nativeMtp)
            {
                Property(args, "UseSharedCompilation", "false");
            }

            if (spec.Kind == DotNetOperationKind.Run && step.Arguments is { Count: > 0 })
            {
                args.Add("--");
            }

            if (step.Arguments is { Count: > 0 } && spec.Kind != DotNetOperationKind.Run)
            {
                throw new InvalidDataException("Arguments are supported only for explicit run, assembly, file, and tool operations.");
            }
        }
        string workingDirectory = spec.Kind == DotNetOperationKind.ExecuteNative && nativeExecutable is not null
            ? Path.GetDirectoryName(nativeExecutable)!
            : fileExecution && spec.Entry is not null && !spec.Entry.StartsWith("@dep/", StringComparison.Ordinal)
            ? Path.GetDirectoryName(paths.Require(Path.Combine(paths.WorkspaceDirectory, spec.Entry)))!
            : Directory.Exists(project) ? project : Path.GetDirectoryName(project)!;
        bool explicitRuntime = spec.Kind == DotNetOperationKind.ExecuteAssembly && tools.RuntimeDotNetExecutable is not null;
        string muxer = explicitRuntime ? tools.RuntimeDotNetExecutable! : tools.DotNetExecutable;
        ProcessStartInfo start = new(nativeExecutable ?? muxer) { UseShellExecute = false, WorkingDirectory = workingDirectory };
        foreach (string arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        foreach (string key in start.Environment.Keys.Where(key => key.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("NUGET_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("MSBUILD", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            _ = start.Environment.Remove(key);
        }

        foreach ((string key, string value) in tools.CreateEnvironment(cliHome, packageStore))
        {
            start.Environment[key] = value;
        }

        if (explicitRuntime && tools.RuntimeRoot is { } runtimeRoot)
        {
            start.Environment["DOTNET_ROOT"] = runtimeRoot;
            string architectureKey = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "DOTNET_ROOT_X64",
                Architecture.X86 => "DOTNET_ROOT_X86",
                Architecture.Arm64 => "DOTNET_ROOT_ARM64",
                Architecture.Arm => "DOTNET_ROOT_ARM",
                Architecture.Wasm => throw new NotImplementedException(),
                Architecture.S390x => throw new NotImplementedException(),
                Architecture.LoongArch64 => throw new NotImplementedException(),
                Architecture.Armv6 => throw new NotImplementedException(),
                Architecture.Ppc64le => throw new NotImplementedException(),
                Architecture.RiscV64 => throw new NotImplementedException(),
                _ => "DOTNET_ROOT"
            };
            start.Environment[architectureKey] = runtimeRoot;
            if (RuntimeInformation.ProcessArchitecture == Architecture.X86)
            {
                start.Environment["DOTNET_ROOT(x86)"] = runtimeRoot;
            }

            start.Environment["PATH"] = Path.GetDirectoryName(muxer)! + Path.PathSeparator + start.Environment["PATH"];
        }
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en-US";
        start.Environment["CMWF_ARTIFACT_DIRECTORY"] = runInput;
        if (nativeMtp)
        {
            start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
            start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        }
        if (spec.Profile == DotNetDiagnosticProfile.EventPipe)
        {
            string trace = spec.Artifacts.Single(artifact => artifact.Path.StartsWith("@run/", StringComparison.Ordinal) &&
                artifact.Path.EndsWith(".nettrace", StringComparison.OrdinalIgnoreCase)).Path[5..];
            start.Environment["DOTNET_EnableEventPipe"] = "1";
            start.Environment["DOTNET_EventPipeOutputPath"] = paths.Require(Path.Combine(runInput, trace));
            start.Environment["DOTNET_EventPipeConfig"] = "Microsoft-DotNETCore-SampleProfiler,Microsoft-Windows-DotNETRuntime:0x4c14fccbd:5";
            _ = Directory.CreateDirectory(Path.GetDirectoryName(start.Environment["DOTNET_EventPipeOutputPath"]!)!);
        }
        foreach ((string key, string value) in step.Environment ?? [])
        {
            start.Environment[key] = value;
        }

        if (spec.Kind == DotNetOperationKind.ExecuteNative && spec.Entry!.StartsWith("@dep/", StringComparison.Ordinal))
        {
            start.Environment["CMWF_NATIVE_STAGING"] = nativeExecutable!;
        }

        return start;
    }

    internal static async Task VerifySdkResolutionAsync(ProcessWorkflowNode step, ProcessStartInfo launch, CancellationToken ct)
    {
        if (step.DotNet!.Kind == DotNetOperationKind.ExecuteNative ||
            (step.DotNet.Kind == DotNetOperationKind.ExecuteAssembly &&
            (await new DotNetToolchainService().VerifyAsync(step.DotNet.ToolchainLock, ct)).RuntimeDotNetExecutable is not null))
        {
            return;
        }

        DotNetToolchainInstallation tools = await new DotNetToolchainService().VerifyAsync(step.DotNet.ToolchainLock, ct);
        DotNetSdkSelection selected = await DotNetSdkResolver.ResolveAsync(tools.DotNetExecutable, launch.WorkingDirectory, ct);
        if (!selected.Ready || !string.Equals(selected.Version, tools.SdkVersion, StringComparison.Ordinal))
        {
            throw new InvalidDataException(selected.DiagnosticMessage ?? "The selected global.json SDK does not match the admitted toolchain lock.");
        }
    }

    private static bool IsProject(string path) => Path.GetExtension(path).ToUpperInvariant() is ".PROJ" or ".CSPROJ" or ".FSPROJ" or ".VBPROJ" or ".SLN" or ".SLNX" or ".SLNF";
    private static void Add(List<string> args, string name, string? value) { if (value is not null) { args.Add(name); args.Add(value); } }
    private static void Property(List<string> args, string name, string? value)
    {
        if (value is not null)
        {
            args.Add("-p:" + name + "=" + value);
        }
    }
    private static string ResolveDeclaredPath(string value, WorkspaceReadPaths paths, string runInput) =>
        value.StartsWith("@run/", StringComparison.Ordinal)
            ? paths.Require(Path.Combine(runInput, value[5..]))
            : paths.Require(Path.Combine(paths.WorkspaceDirectory, value));

    private static async Task<string> ResolveNativeEntryAsync(ProcessWorkflowNode step, ProcessWorkflowManifest manifest,
        IReadOnlyDictionary<string, ProcessNodeReport> reports, WorkspaceReadPaths paths, string output, CancellationToken ct)
    {
        string entry = step.DotNet!.Entry!;
        if (!entry.StartsWith("@dep/", StringComparison.Ordinal))
        {
            return paths.Require(Path.Combine(paths.WorkspaceDirectory, entry));
        }

        string[] reference = entry.Split('/');
        if (reference.Length != 3 || !step.Dependencies!.Contains(reference[1], StringComparer.Ordinal))
        {
            throw new InvalidDataException("Native executable dependency reference is malformed or undeclared.");
        }

        ProcessWorkflowNode producer = manifest.Nodes.Single(node => node.Id == reference[1]);
        DotNetExecutionSpec producerSpec = producer.DotNet ?? throw new InvalidDataException("Native executable dependency must come from a typed .NET node.");
        NodeExecutionArtifact artifact = producerSpec.Artifacts.SingleOrDefault(item => item.Name == reference[2] && item.Required)
            ?? throw new InvalidDataException("Native executable dependency artifact is not declared as required.");
        ProcessNodeReport report = reports[producer.Id];
        if (report.Status != "succeeded")
        {
            throw new InvalidDataException("Native executable dependency did not succeed.");
        }

        ProcessArtifactEvidence evidence = report.Artifacts.SingleOrDefault(item => item.Name == artifact.Name)
            ?? throw new InvalidDataException("Native executable dependency has no verified artifact evidence.");
        if (report.Stdout is null)
        {
            throw new InvalidDataException("Native executable dependency has no execution record.");
        }

        string source = NodeArtifactPublisher.Source(artifact, paths,
            Path.Combine(output, Path.GetFileNameWithoutExtension(report.Stdout!) + ".inputs"));
        string full = paths.Require(source);
        await using FileStream stream = OperationArtifactFile.OpenRead(paths.WorkspaceDirectory, full);
        if (stream.Length != evidence.Length)
        {
            throw new InvalidDataException("Native executable dependency size changed after publication.");
        }

        UnixFileMode? mode = OperatingSystem.IsWindows() ? null : File.GetUnixFileMode(full);
        string destination = paths.Require(Path.Combine(output, "native-dependency-" + Guid.NewGuid().ToString("N") + Path.GetExtension(full)));
        await using (FileStream copy = new(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536,
            FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
            await stream.CopyToAsync(copy, ct);
            await copy.FlushAsync(ct);
        }
        if (!OperatingSystem.IsWindows() && mode is { } unixMode)
        {
            File.SetUnixFileMode(destination, unixMode);
        }

        await using FileStream copied = new(destination, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        string hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(copied, ct));
        return !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(hash), Convert.FromHexString(evidence.Sha256))
            ? throw new InvalidDataException("Native executable dependency changed after verified artifact publication.")
            : destination;
    }
}
