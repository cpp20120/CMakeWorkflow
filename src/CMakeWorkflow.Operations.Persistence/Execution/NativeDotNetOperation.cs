using System.Collections.Immutable;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Contracts.Node;
using Wire = Capnp.Generated.ProcessEvidence;

namespace CMakeWorkflow.Host.Execution;

/// <summary>Canonical typed Cap'n Proto encoding for durable .NET process operations.</summary>
internal static class NativeDotNetOperation
{
    internal static void Write(Wire.DotNetOperation.Builder wire, DotNetExecutionSpec spec)
    {
        wire.SetProject(spec.Project);
        wire.SetToolchainLock(spec.ToolchainLock);
        wire.SetKind((ushort)spec.Kind);
        wire.SetConfiguration(spec.Configuration);
        wire.SetPlatform(spec.Platform);
        wire.SetFramework(spec.Framework);
        wire.SetRuntimeIdentifier(spec.RuntimeIdentifier);
        wire.SetSelfContained(spec.SelfContained switch { null => 0, false => 1, true => 2 });
        wire.SetNativeAot(spec.NativeAot);
        wire.SetTrimmed(spec.Trimmed);
        wire.SetReadyToRun(spec.ReadyToRun);
        wire.SetSingleFile(spec.SingleFile);
        wire.SetNoRestore(spec.NoRestore);
        wire.SetLockedRestore(spec.LockedRestore);
        wire.SetForceEvaluate(spec.ForceEvaluate);
        wire.SetStaticGraphRestore(spec.StaticGraphRestore);
        wire.SetOffline(spec.Offline);
        wire.SetMaxCpuCount((uint)(spec.MaxCpuCount ?? 0));
        wire.SetEntry(spec.Entry);
        wire.SetOutputDirectory(spec.OutputDirectory);
        wire.SetNuGetConfig(spec.NuGetConfig);
        wire.SetTestRunner((ushort)spec.TestRunner);
        wire.SetTestFilter(spec.TestFilter);
        wire.SetListTests(spec.ListTests);
        wire.SetBinlog(spec.Binlog);
        wire.SetBinlogRetention((ushort)spec.BinlogRetention);
        wire.SetProfile((ushort)spec.Profile);
        wire.SetCache(spec.Cache);
        wire.SetNoBuild(spec.NoBuild);
        if (!spec.RestoreCredentials.IsDefaultOrEmpty)
        {
            Wire.DotNetOperation.RestoreCredentialsListBuilder credentials =
                wire.InitRestoreCredentials(spec.RestoreCredentials.Length);
            for (int i = 0; i < credentials.Count; i++)
            {
                credentials[i].SetSourceName(spec.RestoreCredentials[i].SourceName);
                credentials[i].SetBindingKey(spec.RestoreCredentials[i].BindingKey);
            }
        }

        Wire.DotNetOperation.PackageSourcesListBuilder sources = wire.InitPackageSources(spec.PackageSources.Length);
        for (int i = 0; i < sources.Count; i++)
        {
            sources.Set(i, spec.PackageSources[i]);
        }

        Wire.DotNetOperation.TargetsListBuilder targets = wire.InitTargets(spec.Targets.Length);
        for (int i = 0; i < targets.Count; i++)
        {
            targets.Set(i, spec.Targets[i]);
        }

        if (spec.GlobalProperties is { } globals)
        {
            Wire.DotNetOperation.GlobalPropertiesListBuilder properties = wire.InitGlobalProperties(globals.Count);
            int i = 0;
            foreach ((string key, string value) in globals)
            {
                properties[i].SetKey(key);
                properties[i++].SetValue(value);
            }
        }

        Wire.DotNetOperation.InputsListBuilder inputs = wire.InitInputs(spec.Inputs.Length);
        for (int i = 0; i < inputs.Count; i++)
        {
            inputs[i].SetPath(spec.Inputs[i].Path);
            inputs[i].SetSha256(spec.Inputs[i].Sha256);
        }

        Wire.DotNetOperation.ArtifactsListBuilder artifacts = wire.InitArtifacts(spec.Artifacts.Length);
        for (int i = 0; i < artifacts.Count; i++)
        {
            NodeExecutionArtifact artifact = spec.Artifacts[i];
            artifacts[i].SetName(artifact.Name);
            artifacts[i].SetPath(artifact.Path);
            artifacts[i].SetRequired(artifact.Required);
            artifacts[i].SetReportFormat(artifact.ReportFormat is { } format ? (ushort)((int)format + 1) : (ushort)0);
        }
    }

    internal static DotNetExecutionSpec Read(Wire.DotNetOperation.Reader wire)
    {
        if (wire.PackageSources.Count > 64 || wire.GlobalProperties.Count > 256 || wire.Targets.Count > 128 ||
            wire.Inputs.Count > 256 || wire.Artifacts.Count > 32 || wire.RestoreCredentials.Count > 16 ||
            wire.BinlogRetention > (ushort)DotNetBinlogRetention.PublishRaw || wire.SelfContained > 2 ||
            wire.MaxCpuCount > int.MaxValue)
        {
            throw new InvalidDataException("Native .NET payload exceeds its field limits.");
        }

        ImmutableSortedDictionary<string, string>.Builder globals =
            ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (Wire.EnvironmentEntry.Reader item in wire.GlobalProperties)
        {
            if (!globals.TryAdd(Text(item.DecodeKey()), Text(item.DecodeValue())))
            {
                throw new InvalidDataException("Duplicate native .NET global property.");
            }
        }

        ImmutableArray<string>.Builder sources = ImmutableArray.CreateBuilder<string>(wire.PackageSources.Count);
        for (int i = 0; i < wire.PackageSources.Count; i++)
        {
            sources.Add(Text(wire.PackageSources.Decode(i)));
        }

        ImmutableArray<string>.Builder targets = ImmutableArray.CreateBuilder<string>(wire.Targets.Count);
        for (int i = 0; i < wire.Targets.Count; i++)
        {
            targets.Add(Text(wire.Targets.Decode(i)));
        }

        return new(Text(wire.DecodeProject()), Text(wire.DecodeToolchainLock()), (DotNetOperationKind)wire.Kind)
        {
            Configuration = wire.DecodeConfiguration(),
            Platform = wire.DecodePlatform(),
            Framework = wire.DecodeFramework(),
            RuntimeIdentifier = wire.DecodeRuntimeIdentifier(),
            SelfContained = wire.SelfContained switch
            {
                0 => null,
                1 => false,
                2 => true,
                _ => throw new InvalidDataException("Invalid native .NET self-contained value.")
            },
            NativeAot = wire.NativeAot,
            Trimmed = wire.Trimmed,
            ReadyToRun = wire.ReadyToRun,
            SingleFile = wire.SingleFile,
            NoRestore = wire.NoRestore,
            LockedRestore = wire.LockedRestore,
            ForceEvaluate = wire.ForceEvaluate,
            StaticGraphRestore = wire.StaticGraphRestore,
            Offline = wire.Offline,
            MaxCpuCount = wire.MaxCpuCount == 0 ? null : checked((int)wire.MaxCpuCount),
            Entry = wire.DecodeEntry(),
            OutputDirectory = wire.DecodeOutputDirectory(),
            NuGetConfig = wire.DecodeNuGetConfig(),
            RestoreCredentials = ReadCredentials(wire.RestoreCredentials),
            PackageSources = sources.ToImmutable(),
            GlobalProperties = wire.HasGlobalProperties ? globals.ToImmutable() : null,
            Targets = targets.ToImmutable(),
            Inputs = ReadInputs(wire.Inputs),
            Artifacts = ReadArtifacts(wire.Artifacts),
            TestRunner = (DotNetTestRunner)wire.TestRunner,
            TestFilter = wire.DecodeTestFilter(),
            ListTests = wire.ListTests,
            Binlog = wire.DecodeBinlog(),
            BinlogRetention = (DotNetBinlogRetention)wire.BinlogRetention,
            Profile = (DotNetDiagnosticProfile)wire.Profile,
            Cache = wire.Cache,
            NoBuild = wire.NoBuild
        };
    }

    private static ImmutableArray<DotNetNuGetCredentialReference> ReadCredentials(
        Wire.DotNetOperation.RestoreCredentialsListReader list)
    {
        if (list.Count == 0)
        {
            return default;
        }

        ImmutableArray<DotNetNuGetCredentialReference>.Builder values =
            ImmutableArray.CreateBuilder<DotNetNuGetCredentialReference>(list.Count);
        foreach (Wire.DotNetNuGetCredentialReference.Reader item in list)
        {
            values.Add(new(Text(item.DecodeSourceName()), Text(item.DecodeBindingKey())));
        }

        return values.MoveToImmutable();
    }

    private static ImmutableArray<NodeExecutionInput> ReadInputs(Wire.DotNetOperation.InputsListReader list)
    {
        ImmutableArray<NodeExecutionInput>.Builder
            values = ImmutableArray.CreateBuilder<NodeExecutionInput>(list.Count);
        foreach (Wire.NodeInput.Reader item in list)
        {
            values.Add(new(Text(item.DecodePath()), Text(item.DecodeSha256())));
        }

        return values.ToImmutable();
    }

    private static ImmutableArray<NodeExecutionArtifact> ReadArtifacts(Wire.DotNetOperation.ArtifactsListReader list)
    {
        ImmutableArray<NodeExecutionArtifact>.Builder values =
            ImmutableArray.CreateBuilder<NodeExecutionArtifact>(list.Count);
        foreach (Wire.NodeArtifact.Reader item in list)
        {
            values.Add(new(Text(item.DecodeName()), Text(item.DecodePath()), item.Required,
                item.ReportFormat == 0 ? null : (NodeTestReportFormat)(item.ReportFormat - 1)));
        }

        return values.ToImmutable();
    }

    private static string Text(string? value) => value ?? throw new InvalidDataException("Missing native .NET field.");
}