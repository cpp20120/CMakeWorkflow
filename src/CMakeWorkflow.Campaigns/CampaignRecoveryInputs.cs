using System.Security.Cryptography;
using System.Text;
using CMakeWorkflow.CMake.Execution;
using CMakeWorkflow.Core;
using CMakeWorkflow.Core.Persistence;

namespace CMakeWorkflow.Campaigns;

internal static class CampaignRecoveryInputs
{
    internal static async Task<string> FingerprintAsync(string workingDirectory, IEnumerable<string> tools,
        IEnumerable<string> trees, IReadOnlyDictionary<string, string?>? domain, Action<string>? guard,
        CancellationToken ct,
        IReadOnlySet<string>? exclude = null)
    {
        Dictionary<string, string?> identities = new(StringComparer.Ordinal)
        {
            ["os"] = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            ["architecture"] = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
            ["culture"] = System.Globalization.CultureInfo.CurrentCulture.Name
        };
        foreach (System.Collections.DictionaryEntry value in Environment.GetEnvironmentVariables())
        {
            string key = (string)value.Key;
            if (key is not ("_" or "SHLVL" or "PWD" or "OLDPWD") &&
                !key.StartsWith("CMAKEWORKFLOW_TEST_", StringComparison.Ordinal))
            {
                identities.Add("env:" + key, (string?)value.Value);
            }
        }

        foreach (string tool in tools.Distinct(StringComparer.Ordinal))
        {
            string path = CampaignTrialEvidence.ResolveExecutable(tool, workingDirectory);
            identities.Add("tool:" + tool, path + ":" + await CommandExecution.Sha256Async(path, ct));
        }

        foreach (string tree in trees.Distinct(StringComparer.Ordinal))
        {
            await AddTreeAsync(Path.GetFullPath(tree), identities, guard, exclude, ct);
        }

        if (domain is not null)
        {
            foreach ((string key, string? value) in domain)
            {
                identities.Add("domain:" + key, value);
            }
        }

        return OrderedCommandJournal.HashFields(identities);
    }

    private static async Task AddTreeAsync(string tree, Dictionary<string, string?> identities, Action<string>? guard,
        IReadOnlySet<string>? exclude, CancellationToken ct)
    {
        if (exclude?.Contains(tree) == true || identities.ContainsKey("tree:" + tree))
        {
            return;
        }

        guard?.Invoke(tree);
        ArtifactStoreFiles.RequireUnredirected(tree);
        if (!Directory.Exists(tree))
        {
            identities.Add("tree:" + tree, null);
            return;
        }

        identities.Add("tree:" + tree, "");
        foreach (string path in Directory.EnumerateFileSystemEntries(tree))
        {
            ct.ThrowIfCancellationRequested();
            if (Path.GetFileName(path) == ".git" || exclude?.Contains(path) == true)
            {
                continue;
            }

            guard?.Invoke(path);
            ArtifactStoreFiles.RequireUnredirected(path);
            if (Directory.Exists(path))
            {
                await AddTreeAsync(path, identities, guard, exclude, ct);
            }
            else
            {
                identities.Add("file:" + path, await CommandExecution.Sha256Async(path, ct));
            }
        }
    }

    internal static async Task PrepareSourceAsync(string path, string text, CancellationToken ct)
    {
        ArtifactStoreFiles.RequireUnredirected(path);
        ArtifactStoreFiles.RequireUnredirected(path + ".tmp");
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        if (File.Exists(path))
        {
            if (await CommandExecution.Sha256Async(path, ct) != Convert.ToHexStringLower(SHA256.HashData(bytes)))
            {
                throw new InvalidDataException($"Retained campaign source changed: {path}");
            }
        }
        else
        {
            await DurableByteWriter.WriteAsync(path, bytes, ct);
        }
    }

    internal static string Workspace(CampaignTrialEvidence trials)
    {
        string path = Path.Combine(trials.DirectoryPath, "work");
        ArtifactStoreFiles.RequireUnredirected(path);
        return Directory.CreateDirectory(path).FullName;
    }
}