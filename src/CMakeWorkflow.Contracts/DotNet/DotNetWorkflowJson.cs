using System.Text.Json.Serialization;

namespace CMakeWorkflow.Contracts.DotNet;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true,
    WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(DotNetWorkflowDefinition))]
[JsonSerializable(typeof(DotNetWorkflowStep))]
[JsonSerializable(typeof(DotNetBinlogInspection))]
[JsonSerializable(typeof(DotNetEventPipeInspection))]
public partial class DotNetWorkflowJson : JsonSerializerContext;
