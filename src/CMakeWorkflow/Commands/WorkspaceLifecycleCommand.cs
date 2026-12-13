using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using CMakeWorkflow.Storage.Documents.Workspaces;

namespace CMakeWorkflow.Commands;

internal static class WorkspaceLifecycleCommand
{
    internal static Task<int> ExecuteAsync(WorkspaceCatalog catalog, string[] args, CancellationToken ct) => args switch
    {
        ["lifecycle", "migrate", "--offline"] => Task.FromResult(Migrate(catalog, ct)),
        ["lifecycle", "inspect", string id] => Task.FromResult(Write(catalog.InspectLifecycle(Id(id)),
            WorkspaceLifecycleJson.Default.WorkspaceLifecycleStatus)),
        ["lifecycle", "receipt", string operation] => Task.FromResult(Write(
            catalog.InspectLifecycleReceipt(WorkspaceIdentity.Parse(operation)),
            WorkspaceLifecycleJson.Default.WorkspaceLifecycleReceipt)),
        ["archive", "capabilities", string id] => Task.FromResult(Capabilities(catalog, Id(id))),
        ["archive", "plan", string id, string archive, string plan, "--operation", string operation, "--offline"] =>
            PlanArchiveAsync(catalog, Id(id), archive, plan, WorkspaceIdentity.Parse(operation), ct),
        ["archive", "verify", string archive, "--archive-sha", string sha] => VerifyAsync(archive, sha, ct),
        [
                "restore", "plan", string archive, string plan, "--archive-sha", string sha, "--operation",
                string operation, "--offline"
            ] =>
            PlanTransitionAsync(catalog, WorkspaceLifecycleKind.Restore, archive, sha, plan,
                WorkspaceIdentity.Parse(operation), ct),
        [
                "retirement", "plan", string archive, string plan, "--archive-sha", string sha, "--operation",
                string operation, "--offline"
            ] =>
            PlanTransitionAsync(catalog, WorkspaceLifecycleKind.Retirement, archive, sha, plan,
                WorkspaceIdentity.Parse(operation), ct),
        [string family, "apply", string plan, "--plan-sha", string sha, "--operation", string operation, "--offline"]
            when family is "archive" or "restore" or "retirement" => ApplyFileAsync(catalog, ParseKind(family), plan,
                sha, WorkspaceIdentity.Parse(operation), ct),
        ["restore", "resume", string operation, "--offline"] => ResumeAsync(catalog, WorkspaceIdentity.Parse(operation),
            ct),
        _ => Task.FromResult(CliUsage.Write())
    };

    private static int Migrate(WorkspaceCatalog catalog, CancellationToken ct)
    {
        catalog.UpgradeLifecycle(ct);
        return Write(new MigrateProjection(5), WorkspaceRetentionJson.Default.MigrateProjection);
    }

    private static int Capabilities(WorkspaceCatalog catalog, WorkspaceId id) =>
        Write(WorkspaceLifecycleService.Capabilities(catalog, id),
            WorkspaceLifecycleJson.Default.LifecycleCapabilities);

    private static async Task<int> PlanArchiveAsync(WorkspaceCatalog catalog, WorkspaceId id, string archive,
        string plan, Guid operation, CancellationToken ct) =>
        Write(await WorkspaceLifecycleService.PlanArchiveAsync(catalog, id, archive, plan, operation, ct),
            WorkspaceLifecycleJson.Default.LifecyclePlanProjection);

    private static async Task<int> PlanTransitionAsync(WorkspaceCatalog catalog, WorkspaceLifecycleKind kind,
        string archive, string sha, string plan, Guid operation, CancellationToken ct) =>
        Write(await WorkspaceLifecycleService.PlanTransitionAsync(catalog, kind, archive, sha, plan, operation, ct),
            WorkspaceLifecycleJson.Default.LifecyclePlanProjection);

    private static async Task<int> ApplyFileAsync(WorkspaceCatalog catalog, WorkspaceLifecycleKind kind, string plan,
        string sha, Guid operation, CancellationToken ct) =>
        Write(await WorkspaceLifecycleService.ApplyFileAsync(catalog, kind, plan, sha, operation, ct),
            WorkspaceLifecycleJson.Default.WorkspaceLifecycleReceipt);

    private static async Task<int> ResumeAsync(WorkspaceCatalog catalog, Guid operation, CancellationToken ct) =>
        Write(await WorkspaceLifecycleService.ResumeAsync(catalog, operation, ct),
            WorkspaceLifecycleJson.Default.WorkspaceLifecycleReceipt);

    private static async Task<int> VerifyAsync(string path, string sha, CancellationToken ct) =>
        Write(await WorkspaceLifecycleService.VerifyAsync(path, sha, ct),
            WorkspaceLifecycleJson.Default.LifecycleArchiveVerification);

    private static WorkspaceId Id(string id) => new(WorkspaceIdentity.Parse(id));

    private static WorkspaceLifecycleKind ParseKind(string value) =>
        Enum.Parse<WorkspaceLifecycleKind>(value, ignoreCase: true);

    private static int Write<T>(T value, JsonTypeInfo<T> type)
    {
        Console.WriteLine(JsonSerializer.Serialize(value, type));
        return 0;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(WorkspaceLifecycleStatus))]
[JsonSerializable(typeof(WorkspaceLifecycleReceipt))]
[JsonSerializable(typeof(LifecycleCapabilities))]
[JsonSerializable(typeof(LifecyclePlanProjection))]
[JsonSerializable(typeof(LifecycleArchiveVerification))]
internal sealed partial class WorkspaceLifecycleJson : JsonSerializerContext;