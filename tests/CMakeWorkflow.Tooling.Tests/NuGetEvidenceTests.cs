using System.Text.Json;
using CMakeWorkflow.DotNet.Tooling;

namespace CMakeWorkflow.Tooling.Tests;

internal static class NuGetEvidenceTests
{
    internal static async Task RunAsync(string root, CancellationToken cancellationToken)
    {
        string assets = Path.Combine(root, "project.assets.json");
        string lockFile = Path.Combine(root, "packages.lock.json");
        string config = Path.Combine(root, "NuGet.Config");
        string packageRoot = Path.Combine(root, "packages");
        string metadata = Path.Combine(packageRoot, "contoso.core", "2.1.0", ".nupkg.metadata");
        _ = Directory.CreateDirectory(Path.GetDirectoryName(metadata)!);
        await File.WriteAllTextAsync(assets, $$$$"""
                                                {
                                                  "targets": {
                                                    "net9.0": {"Contoso.Core/2.1.0":{}},
                                                    "net10.0": {"Contoso.Core/2.1.0":{"dependencies":{"Contoso.Runtime":"[3.0.0, )"}},"Contoso.Runtime/3.2.0":{}},
                                                    "net10.0/linux-x64": {"Contoso.Core/2.1.0":{},"Contoso.Runtime/3.2.0":{}}
                                                  },
                                                  "libraries": {
                                                    "Contoso.Core/2.1.0":{"type":"package","path":"contoso.core/2.1.0","sha512":"sha512-core"},
                                                    "Contoso.Runtime/3.2.0":{"type":"package","path":"contoso.runtime/3.2.0","sha512":"sha512-runtime"},
                                                    "Local.Project/1.0.0":{"type":"project"}
                                                  },
                                                  "packageFolders": { {{{{JsonSerializer.Serialize(packageRoot)}}}}: {} },
                                                  "project":{"frameworks": {
                                                    "net9.0":{"dependencies":{"Contoso.Core":{"version":"[2.0.0, )","versionCentrallyManaged":true}}},
                                                    "net10.0":{"dependencies":{"contoso.core":{"version":"[2.1.0, )","versionCentrallyManaged":false}}}
                                                  }}
                                                }
                                                """, cancellationToken);
        await File.WriteAllTextAsync(lockFile, /*lang=json,strict*/ """
                                               {"dependencies": {
                                                 "net9.0":{"Contoso.Core":{"type":"Direct","requested":"[2.0.0, )","resolved":"2.1.0"}},
                                                 "net10.0":{"Contoso.Core":{"type":"Direct","requested":"[2.1.0, )","resolved":"2.1.0"},
                                                            "Contoso.Runtime":{"type":"Transitive","resolved":"3.2.0"}},
                                                 "net10.0/linux-x64":{"Contoso.Core":{"type":"Direct","requested":"[2.1.0]","resolved":"2.1.0"},
                                                                      "Contoso.Runtime":{"type":"Transitive","requested":"bad","resolved":"3.1.0"}}
                                               }}
                                               """, cancellationToken);
        await File.WriteAllTextAsync(config, "<configuration />", cancellationToken);
        await File.WriteAllTextAsync(metadata, /*lang=json,strict*/ """
                                               {"version":2,"contentHash":"sha512-core","source":"https://packages.example.invalid/index.json"}
                                               """, cancellationToken);

        NuGetRestoreEvidence evidence = await NuGetEvidenceReader.ReadAsync(assets, lockFile,
            [config, assets], root, cancellationToken);
        Check(evidence.Packages.Length == 2, "NuGet package-only evidence");
        NuGetPackageEvidence core = evidence.Packages.Single(item => item.Id == "Contoso.Core");
        Check(core.RequestedVersion is null && core.ResolvedVersion == "2.1.0" && core.ContentHash == "sha512-core" &&
              core.TargetFrameworks.SequenceEqual(["net10.0", "net9.0"]) &&
              core.RuntimeIdentifiers.SequenceEqual(["linux-x64"]),
            "The aggregate package must retain its resolution and avoid fabricating a single request across contexts.");
        Check(core.Targets.Single(item => item.Framework == "net9.0") is
        { RequestedVersion: "[2.0.0, )", DependencyKind: "Direct", CentrallyManaged: true } &&
              core.Targets.Single(item => item.Framework == "net10.0" && item.RuntimeIdentifier is null) is
              {
                  RequestedVersion: "[2.1.0, )", CentrallyManaged: false,
                  Dependencies: [{ Id: "Contoso.Runtime", RequestedVersion: "[3.0.0, )" }]
              } &&
              core.Targets.Single(item => item.RuntimeIdentifier == "linux-x64").RequestedVersion == "[2.1.0]",
            "Per-framework and per-RID requests, central management, and observed dependency edges must remain distinct.");
        Check(core.Source == "https://packages.example.invalid/index.json" &&
              core.SourceEvidencePath == "packages/contoso.core/2.1.0/.nupkg.metadata",
            "Observed cache source and provenance path");
        NuGetPackageEvidence runtime = evidence.Packages.Single(item => item.Id == "Contoso.Runtime");
        Check(runtime.RequestedVersion is null && runtime.Source is null &&
              runtime.Targets.All(item => item.RequestedVersion is null) &&
              runtime.Targets.Single(item => item.RuntimeIdentifier is null).DependencyKind == "Transitive",
            "Absent requests and sources must stay absent, including when a lock entry names a different resolution.");
        Check(evidence.FingerprintSha256.Length == 64 && evidence.Inputs.Length == 4,
            "NuGet evidence fingerprint includes JSON, explicit configuration and source metadata once.");
        NuGetRestoreEvidence withDifferentOrder = await NuGetEvidenceReader.ReadAsync(assets, lockFile,
            [assets, config], root, cancellationToken);
        Check(evidence.FingerprintSha256 == withDifferentOrder.FingerprintSha256,
            "NuGet input order must be canonical.");
        await File.WriteAllTextAsync(config, "<configuration><clear /></configuration>", cancellationToken);
        NuGetRestoreEvidence changed =
            await NuGetEvidenceReader.ReadAsync(assets, lockFile, [config], root, cancellationToken);
        Check(changed.FingerprintSha256 != evidence.FingerprintSha256,
            "NuGet config drift must change the fingerprint.");

        await File.WriteAllTextAsync(metadata, /*lang=json,strict*/ """
                                               {"version":2,"contentHash":"sha512-core","source":"https://synthetic:credential@packages.example.invalid/index.json"}
                                               """, cancellationToken);
        NuGetRestoreEvidence withoutLock = await NuGetEvidenceReader.ReadAsync(assets,
            workspaceRoot: root, cancellationToken: cancellationToken);
        NuGetPackageEvidence unlockedCore = withoutLock.Packages.Single(item => item.Id == "Contoso.Core");
        Check(unlockedCore.Source is null &&
              unlockedCore.Targets.Single(item => item.Framework == "net9.0").RequestedVersion == "[2.0.0, )" &&
              withoutLock.Packages.Single(item => item.Id == "Contoso.Runtime").RequestedVersion is null,
            "Missing lockfiles can expose evaluated direct requests and must never leak unsafe source URI credentials.");

        string outside =
            Path.Combine(Path.GetDirectoryName(root)!, Guid.NewGuid().ToString("N") + "-outside-lock.json");
        await File.WriteAllTextAsync(outside, "{}", cancellationToken);
        try
        {
            _ = await NuGetEvidenceReader.ReadAsync(assets, outside, workspaceRoot: root,
                cancellationToken: cancellationToken);
            throw new InvalidOperationException("NuGet evidence accepted an input outside its workspace.");
        }
        catch (InvalidDataException)
        {
        }
        finally
        {
            File.Delete(outside);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}