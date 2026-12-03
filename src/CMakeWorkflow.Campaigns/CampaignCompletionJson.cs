using System.Text.Json.Serialization;
using CMakeWorkflow.Contracts.Workflows;

namespace CMakeWorkflow.Campaigns;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(CampaignCompletion))]
[JsonSerializable(typeof(CampaignRecoveryStatus))]
internal partial class CampaignCompletionJson : JsonSerializerContext;
