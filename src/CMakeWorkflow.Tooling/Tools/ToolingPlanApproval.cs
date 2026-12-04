using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace CMakeWorkflow.Tooling.Tools;

public static class ToolingPlanApproval
{
    public static string Compute(ToolingPlan plan) => Compute(plan, ToolingJson.Default.ToolingPlan);

    internal static string Compute<T>(T plan, JsonTypeInfo<T> type) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(plan, type)));
}
