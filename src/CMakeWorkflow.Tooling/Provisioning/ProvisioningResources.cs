using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.Tooling.Provisioning;

// Stable files are never removed while they could have another owner. A claim
// only records that execution may have started. It cannot authorize continuation.
internal sealed class ProvisioningResources : IDisposable
{
    internal const string SystemPackages = "system-package-manager";
    internal const string VisualStudioInstaller = "visual-studio-installer";

    internal static string DefaultDirectory
    {
        get
        {
            string? configured = System.Environment.GetEnvironmentVariable("CMAKEWORKFLOW_PROVISIONING_RESOURCES");
            if (string.IsNullOrEmpty(configured))
            {
                return Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                    "CMakeWorkflow", "provisioning");
            }

            return Path.IsPathFullyQualified(configured)
                ? configured
                : throw new InvalidDataException("CMAKEWORKFLOW_PROVISIONING_RESOURCES must be an absolute path.");
        }
    }

    private readonly List<FileStream> leases = [];

    internal static string NormalizeDirectory(string directory)
    {
        string fullPath = Path.GetFullPath(directory);
        return OperatingSystem.IsMacOS() &&
            (fullPath.StartsWith("/var/", StringComparison.Ordinal) || fullPath.StartsWith("/tmp/", StringComparison.Ordinal))
            ? "/private" + fullPath
            : fullPath;
    }

    internal static async Task<ProvisioningResources> AcquireAsync(string root, IEnumerable<string> resources,
        CancellationToken cancellationToken)
    {
        root = NormalizeDirectory(root);
        ProvisioningResources result = new();
        try
        {
            foreach (string resource in resources.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                string directory = Path.Combine(root, "resources");
                ManagedToolStore.EnsureDirectory(directory);
                string key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(resource)));
                string path = Path.Combine(directory, key + ".lock");
                ManagedToolStore.CheckDirectoryPath(path);
                result.leases.Add(await ManagedToolStore.LockAsync(path, cancellationToken));
            }

            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    internal static bool TryClaim(string root, Guid operationId, string approvalSha256)
    {
        string directory = Path.Combine(root, "attempts");
        ManagedToolStore.EnsureDirectory(directory);
        string path = ClaimPath(root, operationId);
        try
        {
            using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            stream.Write(Encoding.ASCII.GetBytes(approvalSha256.ToUpperInvariant()));
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch (IOException) when (File.Exists(path))
        {
            return false;
        }
    }

    internal static void CheckClaim(string root, Guid operationId, string approvalSha256)
    {
        string path = ClaimPath(root, operationId);
        ManagedToolStore.CheckDirectoryPath(path);
        if (File.Exists(path) &&
            !string.Equals(File.ReadAllText(path, Encoding.ASCII), approvalSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("This operation ID belongs to a different or incomplete approval record.");
        }
    }

    private static string ClaimPath(string root, Guid operationId) =>
        Path.Combine(root, "attempts", operationId.ToString("N") + ".sha256");

    public void Dispose()
    {
        foreach (FileStream lease in leases)
        {
            lease.Dispose();
        }
    }
}
