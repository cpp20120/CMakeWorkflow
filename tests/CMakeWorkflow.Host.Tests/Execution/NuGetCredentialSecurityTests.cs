using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Core.Authority;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Host.Execution;

namespace CMakeWorkflow.Host.Tests.Execution;

internal static class NuGetCredentialSecurityTests
{
    private const string Source = "FixturePrivate";
    private const string CredentialVariable = "NuGetPackageSourceCredentials_" + Source;
    private const string Username = "p131-fixture-user";
    private const string Password = "p131-fixture-päss+word";
    private const string Endpoint = "https://example.invalid/v3/index.json";

    internal static async Task RunAsync()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-nuget-credentials-");
        string root = DirectoryIdentity.CanonicalExistingDirectory(temp.FullName, allowMissing: false);
        try
        {
            string workspace = Directory.CreateDirectory(Path.Combine(root, "workspace")).FullName;
            WorkspaceReadPaths paths = new(workspace);
            string config = Path.Combine(workspace, "NuGet.Config");
            string hostBinding = Path.Combine(root, "bindings.json");
            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
            CancellationToken ct = deadline.Token;
            DotNetExecutionSpec spec = await WriteConfigAsync(config, Endpoint, ct);
            await WriteBindingAsync(hostBinding, Endpoint, ct);

            ProcessStartInfo launch = Launch(config);
            launch.Environment[CredentialVariable] = "inherited";
            launch.Environment[NuGetRestoreHostCredentials.BindingFileVariable] = hostBinding;
            NuGetRestoreHostCredentials.StripInheritedCredentials(launch);
            Check(!launch.Environment.ContainsKey(CredentialVariable) &&
                  !launch.Environment.ContainsKey(NuGetRestoreHostCredentials.BindingFileVariable),
                "A .NET child would inherit Host-owned NuGet bindings.");

            string temporary;
            using (NuGetRestoreHostCredentials binding =
                   await NuGetRestoreHostCredentials.BindAsync(spec, paths, launch, hostBinding, ct))
            {
                temporary = launch.ArgumentList[1];
                Check(
                    temporary != config && await File.ReadAllTextAsync(temporary, ct) ==
                    await File.ReadAllTextAsync(config, ct),
                    "Restore did not use an isolated copy of the exact fingerprinted config.");
                Check(launch.Environment[CredentialVariable] ==
                      $"Username={Username};Password={Password};ValidAuthenticationTypes=basic" &&
                      launch.ArgumentList.All(argument => !argument.Contains(Password, StringComparison.Ordinal)) &&
                      launch.ArgumentList.All(argument => !argument.Contains(Username, StringComparison.Ordinal)),
                    "The private-feed binding did not stay confined to the child environment.");
                await VerifyRedactionAsync(binding, ct);
            }

            Check(
                !File.Exists(temporary) && !launch.Environment.ContainsKey(CredentialVariable) &&
                File.Exists(hostBinding),
                "Restore credential cleanup left child credentials or removed the Host source.");

            await ExpectRefusedAsync(spec, paths, config, null, ct);
            await ExpectRefusedAsync(spec, paths, config, Path.Combine(root, "missing.json"), ct);
            await WriteBindingAsync(hostBinding, "https://different.invalid/v3/index.json", ct);
            await ExpectRefusedAsync(spec, paths, config, hostBinding, ct);
            await WriteBindingAsync(hostBinding, Endpoint, ct);
            await File.AppendAllTextAsync(config, "\n", ct);
            await ExpectRefusedAsync(spec, paths, config, hostBinding, ct);
            spec = await WriteConfigAsync(config, Endpoint, ct);

            string workspaceBinding = Path.Combine(workspace, "bindings.json");
            await WriteBindingAsync(workspaceBinding, Endpoint, ct);
            await ExpectRefusedAsync(spec, paths, config, workspaceBinding, ct);
            if (!OperatingSystem.IsWindows())
            {
                string redirected = Path.Combine(root, "redirected");
                _ = Directory.CreateSymbolicLink(redirected, workspace);
                await ExpectRefusedAsync(spec, paths, config, Path.Combine(redirected, "bindings.json"), ct);
            }

            SetPrivacy(hostBinding, allowOtherReaders: true);
            await ExpectRefusedAsync(spec, paths, config, hostBinding, ct);
            SetPrivacy(hostBinding, allowOtherReaders: false);
            spec = await WriteConfigAsync(config, "https://example.invalid/%AB%CD", ct);
            await WriteBindingAsync(hostBinding, "https://example.invalid/%AB%CD", ct);
            await ExpectRefusedAsync(spec, paths, config, hostBinding, ct);
            Console.WriteLine(
                "PASS NuGet credential source authorization, secure file opening, split-stream redaction and cleanup");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static async Task VerifyRedactionAsync(NuGetRestoreHostCredentials binding, CancellationToken ct)
    {
        string basic = Convert.ToBase64String(Encoding.UTF8.GetBytes(Username + ":" + Password));
        string escaped = Uri.EscapeDataString(Password);
        string input = $"before {Username}; {Password}; {escaped}; {basic} after";
        const string expected = "before [redacted]; [redacted]; [redacted]; [redacted] after";
        Check(binding.Redact(input) == expected, "Structured restore diagnostics leaked a known synthetic value.");
        foreach (Encoding encoding in new[] { Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode })
        {
            using MemoryStream output = new();
            using NuGetCredentialRedactingStream redactor = binding.Protect(output);
            byte[] encoded = encoding.GetBytes(input);
            for (int position = 0; position < encoded.Length; position++)
            {
                await redactor.WriteAsync(encoded.AsMemory(position, 1), ct);
            }

            await redactor.CompleteAsync(ct);
            byte[] bytes = output.ToArray();
            Check(bytes.AsSpan().IndexOf(encoding.GetBytes(Username)) < 0 &&
                  bytes.AsSpan().IndexOf(encoding.GetBytes(Password)) < 0 &&
                  bytes.AsSpan().IndexOf(encoding.GetBytes(basic)) < 0 &&
                  bytes.AsSpan().IndexOf(encoding.GetBytes(escaped)) < 0 &&
                  bytes.AsSpan().IndexOf("[redacted]"u8) >= 0,
                "The restore byte stream leaked a credential split across writes.");
        }

        using MemoryStream interrupted = new();
        using (NuGetCredentialRedactingStream redactor = binding.Protect(interrupted))
        {
            await redactor.WriteAsync(Encoding.UTF8.GetBytes(Password[..^1]), ct);
        }

        Check(interrupted.Length == 0, "Retiring a canceled restore stream published an incomplete credential.");
    }

    private static async Task<DotNetExecutionSpec> WriteConfigAsync(string configPath, string endpoint,
        CancellationToken ct)
    {
        await File.WriteAllTextAsync(configPath, $"""
                                                  <configuration><packageSources><clear /><add key="{Source}" value="{endpoint}" /></packageSources></configuration>
                                                  """, ct);
        string config = Path.GetFileName(configPath);
        return new("Source.csproj", new string('a', 64), DotNetOperationKind.Restore)
        {
            NuGetConfig = config,
            Inputs =
            [
                new(config, Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(configPath, ct))))
            ],
            RestoreCredentials = [new(Source, "fixture")]
        };
    }

    private static async Task WriteBindingAsync(string path, string endpoint, CancellationToken ct)
    {
        await File.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(new
        {
            fixture = new
            { source = endpoint, username = Username, password = Password, validAuthenticationTypes = "basic" }
        }), ct);
        SetPrivacy(path, allowOtherReaders: false);
    }

    private static void SetPrivacy(string path, bool allowOtherReaders)
    {
        if (OperatingSystem.IsWindows())
        {
            SetWindowsPrivacy(path, allowOtherReaders);
        }
        else
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                                       (allowOtherReaders ? UnixFileMode.GroupRead : 0));
        }
    }

    [SupportedOSPlatform("windows")]
    private static void SetWindowsPrivacy(string path, bool allowOtherReaders)
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        FileSecurity security = new();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(identity.User!);
        security.AddAccessRule(new(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        if (allowOtherReaders)
        {
            security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.Read, AccessControlType.Allow));
        }

        new FileInfo(path).SetAccessControl(security);
    }

    private static ProcessStartInfo Launch(string config) =>
        new("dotnet") { ArgumentList = { "--configfile", config } };

    private static async Task ExpectRefusedAsync(DotNetExecutionSpec spec, WorkspaceReadPaths paths, string config,
        string? bindings, CancellationToken ct)
    {
        ProcessStartInfo launch = Launch(config);
        try
        {
            using NuGetRestoreHostCredentials unexpected =
                await NuGetRestoreHostCredentials.BindAsync(spec, paths, launch, bindings, ct);
            throw new UnreachableException("A rejected NuGet binding was admitted.");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ApplicationRefusal)
        {
            Check(!launch.Environment.ContainsKey(CredentialVariable) && launch.ArgumentList[1] == config &&
                  !error.Message.Contains(Username, StringComparison.Ordinal) &&
                  !error.Message.Contains(Password, StringComparison.Ordinal),
                "Failed restore admission left credentials or included their values in an error.");
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new UnreachableException(message);
        }
    }
}