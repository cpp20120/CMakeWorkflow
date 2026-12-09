using System.Security.Cryptography;

namespace CMakeWorkflow.Campaigns;

internal static class CampaignEvidenceHash
{
    internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
