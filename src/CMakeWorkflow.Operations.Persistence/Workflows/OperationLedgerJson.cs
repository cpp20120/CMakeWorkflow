using System.Text.Json.Serialization;

namespace CMakeWorkflow.Host.Workflows;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(string[]))]
internal partial class OperationLedgerJson : JsonSerializerContext;
