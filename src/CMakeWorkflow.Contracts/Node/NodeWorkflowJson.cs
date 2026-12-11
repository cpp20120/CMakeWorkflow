using System.Text.Json.Serialization;

namespace CMakeWorkflow.Contracts.Node;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true,
    WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(NodeWorkflowOutcome))]
[JsonSerializable(typeof(NodeWorkflowDefinition))]
[JsonSerializable(typeof(NodeWorkflowStep))]
[JsonSerializable(typeof(NodeExternalTestReport))]
[JsonSerializable(typeof(NodeTestEvidence))]
[JsonSerializable(typeof(NodeCoverageEvidence))]
[JsonSerializable(typeof(NodeTestDiscovery))]
[JsonSerializable(typeof(System.Collections.Immutable.ImmutableArray<NodeTestChange>))]
[JsonSerializable(typeof(System.Collections.Immutable.ImmutableArray<string>))]
public partial class NodeWorkflowJson : JsonSerializerContext;
