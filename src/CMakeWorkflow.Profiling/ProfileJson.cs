using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CMakeWorkflow.Contracts.Workflows;

namespace CMakeWorkflow.Profiling;

[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(CampaignRecoveryStatus))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
internal partial class ProfileJson : JsonSerializerContext;
