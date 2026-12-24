using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Host.Execution;

/// <summary>Checks the subset of SDK Pack for which the Host can account for every input.</summary>
internal static class DotNetPackCacheClosure
{
    private const int MaximumMetadataBytes = 1024 * 1024;

    private static readonly string[] UnverifiedAncestorInputs =
    [
        "Directory.Build.props", "Directory.Build.targets", "Directory.Build.rsp", "Directory.Packages.props",
        "MSBuild.rsp", ".git", ".hg", ".svn"
    ];

    private static readonly HashSet<string> ProjectProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "TargetFramework", "AssemblyName", "PackageId", "Version", "PackageVersion", "Description",
        "Authors", "RestorePackagesWithLockFile"
    };

    private static readonly HashSet<string> NuGetProperties = new(StringComparer.Ordinal)
    {
        "RestoreSuccess", "RestoreTool", "ProjectAssetsFile", "NuGetPackageRoot", "NuGetPackageFolders",
        "NuGetProjectStyle", "NuGetToolVersion"
    };

    private static readonly HashSet<string> EnvironmentVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "SystemDrive", "SystemRoot", "WINDIR", "ComSpec", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432",
        "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP", "TMPDIR", "LANG", "TZ", "CI",
        "DOTNET_ROOT", "DOTNET_ROOT(x86)", "DOTNET_CLI_HOME", "DOTNET_MULTILEVEL_LOOKUP", "DOTNET_NOLOGO",
        "DOTNET_CLI_TELEMETRY_OPTOUT", "DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE",
        "DOTNET_GENERATE_ASPNET_CERTIFICATE", "DOTNET_CLI_UI_LANGUAGE", "DOTNET_CLI_USE_MSBUILD_SERVER",
        "DOTNET_PROCESSOR_COUNT", "NUGET_PACKAGES", "MSBUILDDISABLENODEREUSE", "UseSharedCompilation",
        "UseRazorBuildServer", "CMWF_ARTIFACT_DIRECTORY"
    };

    internal static async Task<IReadOnlyList<NodeExecutionInput>?> InspectAsync(DotNetExecutionSpec spec,
        ProcessStartInfo launch, WorkspaceReadPaths paths, CancellationToken cancellationToken)
    {
        string source = Path.GetDirectoryName(spec.Project)?.Replace(Path.DirectorySeparatorChar, '/') ?? "";
        string configuration = spec.Configuration ?? "Release";
        if (source.Length == 0 ||
            !Path.GetExtension(spec.Project).Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
            spec.Platform is not null || spec.RuntimeIdentifier is not null || !PathComponent(configuration) ||
            spec.GlobalProperties?.Count != 2 ||
            !spec.Inputs.Any(input => input.Path == DotNetProcessContract.InputTreePrefix + source))
        {
            return null;
        }

        string workspace = paths.WorkspaceDirectory;
        Dictionary<string, string> declared =
            spec.Inputs.ToDictionary(input => input.Path, input => input.Sha256, StringComparer.Ordinal);
        string obj = source + "/obj/";
        string assetsPath = obj + "project.assets.json";
        string lockPath = source + "/packages.lock.json";
        if (!declared.ContainsKey(assetsPath) || !declared.ContainsKey(lockPath) ||
            !AncestorInputsAreClosed(workspace, source, declared))
        {
            return null;
        }

        try
        {
            byte[] project = await ReadAsync(workspace, spec.Project, cancellationToken);
            Dictionary<string, string>? properties = ReadProject(project);
            if (!DigestMatches(project, declared[spec.Project]) || properties is null ||
                !properties.TryGetValue("TargetFramework", out string? framework) ||
                !PathComponent(framework) || (spec.Framework is not null && spec.Framework != framework))
            {
                return null;
            }

            string assembly =
                properties.GetValueOrDefault("AssemblyName", Path.GetFileNameWithoutExtension(spec.Project));
            if (!PathComponent(assembly) ||
                !BuiltOutputsAreClosed(workspace, source, configuration, framework, assembly, declared))
            {
                return null;
            }

            byte[] assets = await ReadAsync(workspace, assetsPath, cancellationToken);
            byte[] locked = await ReadAsync(workspace, lockPath, cancellationToken);
            if (!DigestMatches(assets, declared[assetsPath]) || !DigestMatches(locked, declared[lockPath]) ||
                !NoDependencies(assets, "targets", framework, requireEmptyLibraries: true) ||
                !NoDependencies(locked, "dependencies", framework, requireEmptyLibraries: false))
            {
                return null;
            }

            string generated = obj + Path.GetFileName(spec.Project) + ".nuget.g.";
            byte[] props = await ReadAsync(workspace, generated + "props", cancellationToken);
            byte[] targets = await ReadAsync(workspace, generated + "targets", cancellationToken);
            return launch.Environment["NUGET_PACKAGES"] is not { } packageStore ||
                !GeneratedImportsAreClosed(props, targets, packageStore,
                    launch.Environment.TryGetValue("USERPROFILE", out string? userProfile) ? userProfile : null)
                ? null
                : [
                new(generated + "props", Convert.ToHexStringLower(SHA256.HashData(props))),
                new(generated + "targets", Convert.ToHexStringLower(SHA256.HashData(targets)))
            ];
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or XmlException
                                          or JsonException)
        {
            return null;
        }
    }

    internal static void BindEnvironment(ProcessStartInfo launch)
    {
        foreach (string key in launch.Environment.Keys.Where(key => !EnvironmentVariables.Contains(key)).ToArray())
        {
            _ = launch.Environment.Remove(key);
        }

        // Restrict cached Pack to the SDK's own extensions. Machine-wide/user imports and response files
        // can read untracked files even when every project-declared input was verified.
        launch.Environment["MSBuildUserExtensionsPath"] =
            Path.Combine(launch.Environment["CMWF_ARTIFACT_DIRECTORY"]!, "msbuild-user");
        launch.Environment["ImportUserLocationsByWildcardBeforeMicrosoftCommonProps"] = "false";
        launch.Environment["ImportUserLocationsByWildcardAfterMicrosoftCommonProps"] = "false";
        launch.Environment["ImportUserLocationsByWildcardBeforeMicrosoftCommonTargets"] = "false";
        launch.Environment["ImportUserLocationsByWildcardAfterMicrosoftCommonTargets"] = "false";
        if (!launch.ArgumentList.Contains("-noAutoResponse"))
        {
            launch.ArgumentList.Add("-noAutoResponse");
        }
    }

    private static bool AncestorInputsAreClosed(string workspace, string source, Dictionary<string, string> declared)
    {
        for (DirectoryInfo? directory = new(Path.Combine(workspace, source));
             directory is not null;
             directory = directory.Parent)
        {
            if (UnverifiedAncestorInputs.Any(name => Path.Exists(Path.Combine(directory.FullName, name))))
            {
                return false;
            }

            string global = Path.Combine(directory.FullName, "global.json");
            if (Path.Exists(global) && !declared.ContainsKey(PortableRelative(workspace, global)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool BuiltOutputsAreClosed(string workspace, string source, string configuration, string framework,
        string assembly, Dictionary<string, string> declared)
    {
        string output = Path.Combine(workspace, source, "bin", configuration, framework);
        if (!File.Exists(Path.Combine(output, assembly + ".dll")))
        {
            return false;
        }

        HashSet<string> known = new(StringComparer.Ordinal)
            { assembly + ".dll", assembly + ".deps.json", assembly + ".pdb" };
        return new DirectoryInfo(output).EnumerateFileSystemInfos().All(entry =>
            entry is FileInfo && known.Contains(entry.Name) &&
            declared.ContainsKey(PortableRelative(workspace, entry.FullName)));
    }

    private static Dictionary<string, string>? ReadProject(byte[] bytes)
    {
        XElement root = ParseXml(bytes);
        if (root.Name != "Project" ||
            root.Attributes().Select(attribute => (attribute.Name, attribute.Value)).ToArray() is not
                [var sdk] || sdk.Name != "Sdk" || sdk.Value != "Microsoft.NET.Sdk")
        {
            return null;
        }

        Dictionary<string, string> properties = new(StringComparer.OrdinalIgnoreCase);
        foreach (XElement group in root.Elements())
        {
            if (group.Name != "PropertyGroup" || group.HasAttributes)
            {
                return null;
            }

            foreach (XElement value in group.Elements())
            {
                if (value.HasAttributes || value.HasElements || value.Name.Namespace != XNamespace.None ||
                    !ProjectProperties.Contains(value.Name.LocalName) ||
                    value.Value.AsSpan().ContainsAny('$', '@', '%') ||
                    !properties.TryAdd(value.Name.LocalName, value.Value.Trim()))
                {
                    return null;
                }
            }
        }

        return properties;
    }

    internal static bool GeneratedImportsAreClosed(byte[] props, byte[] targets, string packageStore,
        string? userProfile = null)
    {
        XNamespace msbuild = "http://schemas.microsoft.com/developer/msbuild/2003";
        XElement importProps = ParseXml(props);
        XElement importTargets = ParseXml(targets);
        return IsGeneratedProject(importTargets, msbuild) && !importTargets.HasElements &&
               IsGeneratedProject(importProps, msbuild) &&
               importProps.Elements().All(group =>
                   HasOnlyAttribute(group, "Condition", "'$(ExcludeRestorePackageImports)' != 'true'")) &&
               importProps.Elements().All(group => group.Name == msbuild + "PropertyGroup"
                   ? group.Elements().All(property => IsGeneratedProperty(property, msbuild, packageStore, userProfile))
                   : group.Name == msbuild + "ItemGroup" &&
                     group.Elements().All(item => item.Name == msbuild + "SourceRoot" && !item.HasElements &&
                                                  HasOnlyAttribute(item, "Include",
                                                      Path.TrimEndingDirectorySeparator(packageStore) +
                                                      Path.DirectorySeparatorChar)));
    }

    private static bool IsGeneratedProject(XElement project, XNamespace msbuild) =>
        project.Name == msbuild + "Project" &&
        project.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration).ToArray() is [var version] &&
        version.Name == "ToolsVersion" && version.Value == "14.0";

    private static bool IsGeneratedProperty(XElement property, XNamespace msbuild, string packageStore,
        string? userProfile)
    {
        string name = property.Name.LocalName;
        if (property.Name.Namespace != msbuild || property.HasElements || !NuGetProperties.Contains(name) ||
            !HasOnlyAttribute(property, "Condition", "'$(" + name + ")' == ''"))
        {
            return false;
        }

        string value = property.Value;
        return name switch
        {
            "RestoreSuccess" => value == "True",
            "RestoreTool" => value == "NuGet",
            "ProjectAssetsFile" => value == "$(MSBuildThisFileDirectory)project.assets.json",
            "NuGetPackageRoot" => PackageRootIsClosed(value, packageStore, userProfile),
            // NuGet can repeat the global store in generated imports when it is also the only fallback.
            // Every entry must still be the exact admitted store; never admit a different path or an empty entry.
            "NuGetPackageFolders" => value.Split(';').All(folder => folder.Length != 0 &&
                Path.TrimEndingDirectorySeparator(folder) == Path.TrimEndingDirectorySeparator(packageStore)),
            "NuGetProjectStyle" => value == "PackageReference",
            "NuGetToolVersion" => Version.TryParse(value, out _),
            _ => false
        };
    }

    private static bool PackageRootIsClosed(string value, string packageStore, string? userProfile)
    {
        string root = Path.TrimEndingDirectorySeparator(value);
        string store = Path.TrimEndingDirectorySeparator(packageStore);
        if (root == store)
        {
            return true;
        }

        // NuGet rewrites the global package root under the user's profile as $(UserProfile).
        // Admit only that exact spelling and suffix, bound to the same launch environment hashed by the cache.
        // Do not evaluate arbitrary MSBuild expressions or normalize a different directory into the store.
        if (string.IsNullOrEmpty(userProfile) || !Path.IsPathFullyQualified(userProfile) ||
            userProfile.AsSpan().ContainsAny('$', '@', '%') || userProfile.Contains(';', StringComparison.Ordinal))
        {
            return false;
        }

        string prefix = Path.TrimEndingDirectorySeparator(userProfile) + Path.DirectorySeparatorChar;
        if (!store.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        string relative = store[prefix.Length..];
        return relative.Length != 0 && !relative.AsSpan().ContainsAny('$', '@', '%') &&
               !relative.Contains(';', StringComparison.Ordinal) &&
               root == "$(UserProfile)" + Path.DirectorySeparatorChar + relative;
    }

    private static bool HasOnlyAttribute(XElement element, string name, string value) =>
        element.Attributes().ToArray() is [var attribute] && attribute.Name == name && attribute.Value.Trim() == value;

    private static bool NoDependencies(byte[] bytes, string field, string framework, bool requireEmptyLibraries)
    {
        using JsonDocument document =
            JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
        JsonElement root = document.RootElement;
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty(field, out JsonElement byFramework) &&
            byFramework.ValueKind == JsonValueKind.Object &&
            byFramework.EnumerateObject().ToArray() is [var target] &&
            target.Name == framework && target.Value.ValueKind == JsonValueKind.Object &&
!target.Value.EnumerateObject().Any() && (!requireEmptyLibraries || (root.TryGetProperty("libraries", out JsonElement libraries) &&
                                          libraries.ValueKind == JsonValueKind.Object &&
                                          !libraries.EnumerateObject().Any()));
    }

    private static XElement ParseXml(byte[] bytes)
    {
        using MemoryStream stream = new(bytes, writable: false);
        using XmlReader reader = XmlReader.Create(stream, new()
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaximumMetadataBytes
        });
        return XElement.Load(reader);
    }

    private static async Task<byte[]> ReadAsync(string workspace, string relative, CancellationToken cancellationToken)
    {
        await using FileStream stream = OperationArtifactFile.OpenRead(workspace, Path.Combine(workspace, relative));
        if (stream.Length is <= 0 or > MaximumMetadataBytes)
        {
            throw new InvalidDataException("A Pack cache metadata input exceeds the allowed size.");
        }

        byte[] bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, cancellationToken);
        return stream.ReadByte() != -1 ? throw new InvalidDataException("A Pack cache metadata input changed while it was read.") : bytes;
    }

    private static bool DigestMatches(byte[] bytes, string expected) =>
        Convert.ToHexString(SHA256.HashData(bytes)).Equals(expected, StringComparison.OrdinalIgnoreCase);

    private static bool PathComponent(string value) =>
        value is { Length: > 0 and <= 128 } && char.IsAsciiLetterOrDigit(value[0]) && value[^1] != '.' &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');

    private static string PortableRelative(string workspace, string full) =>
        Path.GetRelativePath(workspace, full).Replace(Path.DirectorySeparatorChar, '/');
}