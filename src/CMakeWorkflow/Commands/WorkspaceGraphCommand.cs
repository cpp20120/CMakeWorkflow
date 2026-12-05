using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using CMakeWorkflow.Storage.Documents.Workspaces;
using CMakeWorkflow.Storage.Documents.Workspaces.Graph;

namespace CMakeWorkflow.Commands;

internal static class WorkspaceGraphCommand
{
    internal static Task<int> ExecuteAsync(WorkspaceCatalog catalog, string[] arguments, CancellationToken ct) => arguments switch
    {
        ["graph", "inspect" or "verify", string workspace, "--resource", string domain, string kind, string native, .. string[] options] =>
            InspectAsync(catalog, workspace, new(new(WorkspaceIdentity.Parse(domain)), ParseKind(kind), native), arguments[1] == "verify", false, options, ct),
        ["graph", "inspect" or "verify", string workspace, .. string[] options] =>
            InspectAsync(catalog, workspace, null, arguments[1] == "verify", false, options, ct),
        ["graph", "references", string workspace, string domain, string kind, string native, .. string[] options] =>
            InspectAsync(catalog, workspace, new(new(WorkspaceIdentity.Parse(domain)), ParseKind(kind), native), false, true, options, ct),
        ["ownership", "inspect", string workspace, .. string[] options] =>
            InspectAsync(catalog, workspace, null, false, false, options, ct),
        _ => Task.FromResult(CliUsage.Write())
    };

    private static ResourceKind ParseKind(string value) =>
        Enum.TryParse(value, ignoreCase: true, out ResourceKind kind) && Enum.IsDefined(kind) && kind != ResourceKind.None
            ? kind : throw new ArgumentException("Unknown resource kind.", nameof(value));

    private static async Task<int> InspectAsync(WorkspaceCatalog catalog, string workspace, ResourceIdentity? root, bool verify,
        bool direct, string[] args, CancellationToken ct)
    {
        (bool offline, int resources, int references, long bytes) = ParseOptions(args);
        if (verify && !offline)
        {
            throw new ArgumentException("Graph verification requires --offline.");
        }
        WorkspaceGraphInspectionResult inspected = await WorkspaceGraphInspection.InspectAsync(catalog, new(WorkspaceIdentity.Parse(workspace)),
            root, offline, new(resources, references, direct, bytes), ct);
        WorkspaceGraphScope scope = inspected.Scope;
        WorkspaceGraphProjection projection = new(1, scope.Workspace, scope.Root, root ?? scope.Root, scope.Bindings, inspected.Graph);
        Console.WriteLine(JsonSerializer.Serialize(projection, WorkspaceGraphJson.Default.WorkspaceGraphProjection));
        return verify && !inspected.Graph.Complete ? 1 : 0;
    }

    private static (bool Offline, int Resources, int References, long Bytes) ParseOptions(string[] args)
    {
        bool offline = false;
        int resources = 10_000;
        int references = 40_000;
        long bytes = 256L * 1024 * 1024;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--offline":
                    offline = true;
                    break;
                case "--max-resources" when i + 1 < args.Length:
                    resources = int.Parse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture);
                    break;
                case "--max-references" when i + 1 < args.Length:
                    references = int.Parse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture);
                    break;
                case "--max-read-bytes" when i + 1 < args.Length:
                    bytes = long.Parse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture);
                    break;
                default:
                    throw new ArgumentException("Unknown graph option: " + args[i], nameof(args));
            }
        }
        return (offline, resources, references, bytes);
    }
}

internal sealed record WorkspaceGraphProjection(int SchemaVersion, WorkspaceDescriptor Workspace, ResourceIdentity WorkspaceRoot,
    ResourceIdentity InspectionRoot, ImmutableArray<WorkspaceStorageBinding> StorageUsage, ResourceGraphResult Graph);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(WorkspaceGraphProjection))]
internal sealed partial class WorkspaceGraphJson : JsonSerializerContext;
