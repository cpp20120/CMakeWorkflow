using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Host.Execution;

/// <summary>Resolves host credentials only for one authorized restore process and protects its output.</summary>
internal sealed class NuGetRestoreHostCredentials : IDisposable
{
    internal const string BindingFileVariable = "CMAKEWORKFLOW_NUGET_CREDENTIALS_FILE";
    private const string SourceVariablePrefix = "NuGetPackageSourceCredentials_";
    private const int MaximumConfigBytes = 256 * 1024;
    private const int MaximumBindingBytes = 64 * 1024;
    private const int MaximumValueLength = 2048;
    private readonly ProcessStartInfo launch;
    private readonly DirectoryInfo configurationDirectory;
    private readonly string[] variables;
    private readonly string[] sensitiveValues;
    private readonly byte[][] sensitiveBytes;

    private NuGetRestoreHostCredentials(ProcessStartInfo launch, DirectoryInfo configurationDirectory,
        string[] variables, string[] sensitiveValues, byte[][] sensitiveBytes)
    {
        this.launch = launch;
        this.configurationDirectory = configurationDirectory;
        this.variables = variables;
        this.sensitiveValues = sensitiveValues;
        this.sensitiveBytes = sensitiveBytes;
    }

    internal static void StripInheritedCredentials(ProcessStartInfo launch)
    {
        foreach (string key in launch.Environment.Keys.Where(key =>
                     key.StartsWith(SourceVariablePrefix, StringComparison.OrdinalIgnoreCase) ||
                     key.Equals(BindingFileVariable, StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            _ = launch.Environment.Remove(key);
        }
    }

    internal static async Task<NuGetRestoreHostCredentials> BindAsync(DotNetExecutionSpec spec,
        WorkspaceReadPaths paths, ProcessStartInfo launch, string? bindingFile, CancellationToken cancellationToken)
    {
        if (bindingFile is null || !Path.IsPathFullyQualified(bindingFile))
        {
            throw new InvalidDataException("The execution host has no authorized NuGet credential binding file.");
        }

        string hostFile = HostBindingPath(bindingFile, paths.WorkspaceDirectory);
        string configPath = Path.GetFullPath(spec.NuGetConfig!, paths.WorkspaceDirectory);
        _ = paths.Require(configPath);
        string digest = spec.Inputs.Single(input => input.Path == spec.NuGetConfig).Sha256;
        byte[] config;
        using (FileStream input = OperationArtifactFile.OpenRead(paths.WorkspaceDirectory, configPath))
        {
            config = await ReadFileAsync(input, MaximumConfigBytes, cancellationToken);
        }

        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(config), Convert.FromHexString(digest)))
        {
            throw new InvalidDataException("The NuGet configuration changed after workflow admission.");
        }

        Dictionary<string, Uri> authorizedSources;
        try
        {
            authorizedSources = ReadSources(config, paths);
        }
        catch (XmlException)
        {
            throw new InvalidDataException("The fingerprinted NuGet configuration is malformed.");
        }

        Dictionary<string, string> variables = new(StringComparer.Ordinal);
        HashSet<string> sensitive = new(StringComparer.Ordinal);
        byte[] json;
        using (FileStream bindings =
               OperationArtifactFile.OpenRead(Path.GetPathRoot(hostFile)!, hostFile, readSecurityDescriptor: true))
        {
            ValidatePrivacy(bindings);
            json = await ReadFileAsync(bindings, MaximumBindingBytes, cancellationToken);
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("The execution host's NuGet credential binding file is malformed.");
            }

            foreach (DotNetNuGetCredentialReference reference in spec.RestoreCredentials)
            {
                if (!authorizedSources.TryGetValue(reference.SourceName, out Uri? configSource) ||
                    !document.RootElement.TryGetProperty(reference.BindingKey, out JsonElement binding) ||
                    !IsMatchingEndpoint(configSource, binding))
                {
                    throw new InvalidDataException(
                        "The execution host did not authorize a NuGet credential for the named package source and HTTPS endpoint.");
                }

                string username = CredentialField(binding, "username");
                string password = CredentialField(binding, "password");
                string credential = "Username=" + username + ";Password=" + password;
                string? authTypes = BindingValue(binding, "validAuthenticationTypes");
                if (authTypes is not null)
                {
                    if (authTypes.Length is 0 or > 128 ||
                        authTypes.Any(value => !char.IsAsciiLetter(value) && value is not (',' or ' ')))
                    {
                        throw new InvalidDataException(
                            "The execution host configured an invalid NuGet authentication type.");
                    }

                    credential += ";ValidAuthenticationTypes=" + authTypes;
                }

                variables.Add(SourceVariablePrefix + reference.SourceName, credential);
                AddSensitiveValues(sensitive, username, password);
            }
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The execution host's NuGet credential binding file is malformed.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(json);
        }

        int configIndex = launch.ArgumentList.IndexOf("--configfile");
        if (configIndex < 0 || configIndex == launch.ArgumentList.Count - 1 ||
            launch.ArgumentList[configIndex + 1] != configPath)
        {
            throw new InvalidDataException("The restore command has no explicit verified NuGet configuration binding.");
        }

        DirectoryInfo temporary = Directory.CreateTempSubdirectory("cmwf-nuget-config-");
        try
        {
            string isolatedConfig = Path.Combine(temporary.FullName, "NuGet.Config");
            await File.WriteAllBytesAsync(isolatedConfig, config, cancellationToken);
            string[] sensitiveValues =
                [.. sensitive.OrderByDescending(item => item.Length).ThenBy(item => item, StringComparer.Ordinal)];
            byte[][] bytes =
            [
                .. sensitiveValues.SelectMany(item => new[]
                {
                    Encoding.UTF8.GetBytes(item),
                    Encoding.Unicode.GetBytes(item),
                    Encoding.BigEndianUnicode.GetBytes(item)
                })
            ];
            NuGetRestoreHostCredentials result = new(launch, temporary, [.. variables.Keys], sensitiveValues, bytes);
            launch.ArgumentList[configIndex + 1] = isolatedConfig;
            foreach ((string name, string secret) in variables)
            {
                launch.Environment[name] = secret;
            }

            return result;
        }
        catch
        {
            foreach (string name in variables.Keys)
            {
                _ = launch.Environment.Remove(name);
            }

            temporary.Delete(recursive: true);
            throw;
        }
    }

    internal NuGetCredentialRedactingStream Protect(Stream destination) => new(destination, sensitiveBytes);

    internal string? Redact(string? value)
    {
        if (value is not null)
        {
            foreach (string sensitive in sensitiveValues)
            {
                value = value.Replace(sensitive, "[redacted]", StringComparison.Ordinal);
            }
        }

        return value;
    }

    public void Dispose()
    {
        foreach (string variable in variables)
        {
            _ = launch.Environment.Remove(variable);
        }

        foreach (byte[] bytes in sensitiveBytes)
        {
            CryptographicOperations.ZeroMemory(bytes);
        }

        configurationDirectory.Delete(recursive: true);
    }

    private static string HostBindingPath(string bindingFile, string workspace)
    {
        string path = Path.GetFullPath(bindingFile);
        string relative = Path.GetRelativePath(workspace, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? throw new InvalidDataException("The host NuGet credential binding file must be outside the Workspace.")
            : path;
    }

    private static void ValidatePrivacy(FileStream input)
    {
        if (OperatingSystem.IsWindows())
        {
            ValidateWindowsPrivacy(input);
        }
        else if ((File.GetUnixFileMode(input.SafeFileHandle) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
                                                                UnixFileMode.GroupExecute | UnixFileMode.OtherRead |
                                                                UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) !=
                 0)
        {
            throw new InvalidDataException(
                "The execution host's NuGet credential binding file must be private to the host account.");
        }
    }

    [SupportedOSPlatform("windows")]
    private static void ValidateWindowsPrivacy(FileStream input)
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier? hostAccount = identity.User;
        FileSecurity security = input.GetAccessControl();
        RawSecurityDescriptor descriptor = new(security.GetSecurityDescriptorBinaryForm(), 0);
        if (descriptor.DiscretionaryAcl is null || descriptor.Owner is not { } owner || !IsTrusted(owner) ||
            security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .OfType<FileSystemAccessRule>().Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                                                            rule.IdentityReference is SecurityIdentifier sid &&
                                                            !IsTrusted(sid)))
        {
            throw new InvalidDataException(
                "The execution host's NuGet credential binding file must be private to the host account.");
        }

        bool IsTrusted(SecurityIdentifier sid) => (hostAccount is not null && sid.Equals(hostAccount)) ||
                                                  sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
                                                  sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);
    }

    private static Dictionary<string, Uri> ReadSources(byte[] configuration, WorkspaceReadPaths paths)
    {
        using MemoryStream buffer = new(configuration, writable: false);
        using XmlReader reader = XmlReader.Create(buffer, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaximumConfigBytes
        });
        XDocument parsed = XDocument.Load(reader);
        if (parsed.Root is not { } root || root.Name != "configuration" ||
            root.Elements().Any(element =>
                element.Name.LocalName.Equals("packageSourceCredentials", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException(
                "The fingerprinted NuGet configuration must declare sources without stored credentials.");
        }

        Dictionary<string, Uri> sources = new(StringComparer.Ordinal);
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        RequireSingleSection(root, "packageSources");
        RequireSingleSection(root, "disabledPackageSources");
        foreach (XElement entry in root.Elements("packageSources").Elements("add"))
        {
            string? name = (string?)entry.Attribute("key");
            string? endpoint = (string?)entry.Attribute("value");
            if (string.IsNullOrWhiteSpace(name) || !names.Add(name) || endpoint is null ||
                MayExpandEnvironmentVariable(endpoint) || !Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri) ||
                !SafeEndpoint(uri) ||
                Enabled(entry, "allowInsecureConnections") || Enabled(entry, "disableTLSCertificateValidation"))
            {
                throw new InvalidDataException(
                    "Authenticated restore requires unique named HTTPS or Workspace-local sources with verified TLS.");
            }

            if (uri.IsFile)
            {
                _ = paths.Require(uri.LocalPath);
            }

            sources.Add(name, uri);
        }

        foreach (XElement entry in root.Elements("disabledPackageSources").Elements("add"))
        {
            if (Enabled(entry, "value") && (string?)entry.Attribute("key") is { } name)
            {
                _ = sources.Remove(name);
            }
        }

        return sources;
    }

    private static void RequireSingleSection(XElement root, string name)
    {
        XElement[] matching =
        [
            .. root.Elements().Where(element => element.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))
        ];
        if (matching.Length > 1 || matching.Any(element => element.Name != name))
        {
            throw new InvalidDataException("Authenticated restore requires an unambiguous NuGet configuration.");
        }
    }

    private static bool MayExpandEnvironmentVariable(string endpoint)
    {
        int start = endpoint.IndexOf('%', StringComparison.Ordinal);
        return start >= 0 && endpoint.IndexOf('%', start + 1) >= 0;
    }

    private static bool SafeEndpoint(Uri uri) => uri.IsWellFormedOriginalString() &&
                                                 (uri.Scheme == Uri.UriSchemeHttps ||
                                                  (uri.IsFile && uri.Host.Length == 0)) &&
                                                 uri.UserInfo.Length == 0 && uri.Query.Length == 0 &&
                                                 uri.Fragment.Length == 0;

    private static bool Enabled(XElement element, string name) =>
        bool.TryParse((string?)element.Attribute(name), out bool value) && value;

    private static bool IsMatchingEndpoint(Uri configured, JsonElement binding) =>
        configured.Scheme == Uri.UriSchemeHttps && BindingValue(binding, "source") is { } endpoint &&
        Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? authorized) && SafeEndpoint(authorized) &&
        configured.AbsoluteUri.Equals(authorized.AbsoluteUri, StringComparison.Ordinal);

    private static string CredentialField(JsonElement binding, string name) =>
        BindingValue(binding, name) is { Length: > 0 and <= MaximumValueLength } value &&
        !value.Contains(';', StringComparison.Ordinal) && !value.Any(char.IsControl)
            ? value
            : throw new InvalidDataException("The execution host configured an invalid NuGet username or password.");

    private static string? BindingValue(JsonElement binding, string name) =>
        binding.ValueKind == JsonValueKind.Object && binding.TryGetProperty(name, out JsonElement field) &&
        field.ValueKind == JsonValueKind.String
            ? field.GetString()
            : null;

    private static void AddSensitiveValues(HashSet<string> sensitive, string username, string password)
    {
        foreach (string value in new[] { username, password })
        {
            _ = sensitive.Add(value);
            _ = sensitive.Add(Uri.EscapeDataString(value));
            _ = sensitive.Add(JsonEncodedText.Encode(value).ToString());
        }

        byte[] basic = Encoding.UTF8.GetBytes(username + ":" + password);
        try
        {
            _ = sensitive.Add(Convert.ToBase64String(basic));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(basic);
        }
    }

    private static async Task<byte[]> ReadFileAsync(FileStream stream, int maximumBytes,
        CancellationToken cancellationToken)
    {
        if (stream.Length is <= 0 || stream.Length > maximumBytes)
        {
            throw new InvalidDataException(
                "The NuGet configuration or host binding file exceeds its configured size bound.");
        }

        byte[] data = new byte[(int)stream.Length];
        try
        {
            await stream.ReadExactlyAsync(data, cancellationToken);
            return stream.ReadByte() != -1
                ? throw new InvalidDataException("A NuGet configuration or host binding file changed during reading.")
                : data;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(data);
            throw;
        }
    }
}