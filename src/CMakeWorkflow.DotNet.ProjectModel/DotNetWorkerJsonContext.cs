using System.Text.Json.Serialization;
using CMakeWorkflow.Contracts.DotNet;

namespace CMakeWorkflow.DotNet.ProjectModel;

[JsonSerializable(typeof(DotNetMsBuildWorkerRequest))]
[JsonSerializable(typeof(DotNetMsBuildWorkerResponse))]
internal sealed partial class DotNetWorkerJsonContext : JsonSerializerContext;
