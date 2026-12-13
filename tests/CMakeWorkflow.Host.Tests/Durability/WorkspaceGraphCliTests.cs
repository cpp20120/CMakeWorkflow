using System.Diagnostics;
using System.Text.Json;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.CMake.Build;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.History.Storage;
using CMakeWorkflow.Pipelines;
using CMakeWorkflow.Pipelines.Persistence;
using CMakeWorkflow.Sources;
using CMakeWorkflow.Storage.Documents;
using CMakeWorkflow.Storage.Documents.Workspaces;

namespace CMakeWorkflow.Host.Tests.Durability;

internal static partial class BinaryWorkflowWireTests
{
    internal static async Task VerifyWorkspaceGraphAsync(string cli)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(3));
        CancellationToken ct = timeout.Token;
        DirectoryInfo temp = Directory.CreateTempSubdirectory("cmwf-graph-cli-");
        try
        {
            string root = BuildTreeOwnership.CanonicalPath(temp.FullName);
            WorkspaceCatalog catalog = new(Path.Combine(root, "catalog"));
            TenantId tenant = new(Guid.NewGuid());
            PrincipalId owner = new(Guid.NewGuid());
            WorkspaceId first = (await catalog.CreateAsync(Guid.NewGuid(), tenant, owner, "producer", ct)).Descriptor
                .Id;
            WorkspaceId second = (await catalog.CreateAsync(Guid.NewGuid(), tenant, owner, "consumer", ct)).Descriptor
                .Id;
            string shared = Path.Combine(root, "documents");
            DocumentStore store = await DocumentStore.OpenProductionStoreAsync(shared, ct);
            WorkflowDocument workflow = new()
            {
                SchemaVersion = 2,
                Contexts = { ["tree"] = new() { BuildDirectory = root, Mode = "adopt" } },
                Nodes = [new() { Id = "effect", Kind = "invoke", Context = "tree", Target = "effect" }]
            };
            DocumentDescriptor document = await store.PublishAsync(workflow, ct);
            await store.SetReferenceAsync("shared-workflow", document.Id, ct);
            await store.PinAsync("independent-shared-pin", document.Id, ct);
            WorkspaceStorageDomain domain = new(new(Guid.NewGuid()), WorkspaceStorageKind.DocumentStore, shared,
                "document-catalog-2",
                WorkspaceStorageCapabilities.Documents, tenant, owner, WorkspaceStorageMode.Shared,
                "explicit-test-sharing");
            _ = await catalog.RegisterAsync(Guid.NewGuid(), first, new(1), new(Guid.NewGuid()), domain, ct);
            _ = await catalog.RegisterAsync(Guid.NewGuid(), second, new(1), new(Guid.NewGuid()), domain, ct);

            string pipelinePath = Path.Combine(root, "pipeline.sqlite");
            string pipeline;
            using (PipelineLedger ledger = new(pipelinePath))
            {
                PipelineDocument manifest = new()
                {
                    SchemaVersion = 1,
                    Name = "graph-fixture",
                    Stages =
                    [
                        new() { Id = "build", Kind = "workflow", Workflow = new() { Manifest = "workflow.json" } }
                    ]
                };
                pipeline = ledger.Accept("graph-fixture", manifest).OperationId;
            }

            WorkspaceStorageDomain pipelineDomain = new(new(Guid.NewGuid()), WorkspaceStorageKind.Pipeline,
                pipelinePath, "pipeline-5",
                WorkspaceStorageCapabilities.Controller, tenant, owner, WorkspaceStorageMode.Dedicated, null);
            _ = await catalog.RegisterAsync(Guid.NewGuid(), first, new(2), new(Guid.NewGuid()), pipelineDomain, ct);
            _ = await catalog.RegisterAsync(Guid.NewGuid(), first, new(3), new(Guid.NewGuid()), pipelineDomain with
            {
                Id = new(Guid.NewGuid()),
                Kind = WorkspaceStorageKind.DocumentStore,
                Location = pipelinePath + ".documents",
                Schema = "document-catalog-5",
                Capabilities = WorkspaceStorageCapabilities.Documents
            }, ct);

            string history = Path.Combine(root, "history.sqlite");
            using (HistoryStore historyStore = new(history))
            {
                _ = historyStore;
            }

            WorkspaceStorageDomain historyDomain = new(new(Guid.NewGuid()), WorkspaceStorageKind.History, history,
                "history-8",
                WorkspaceStorageCapabilities.Provenance, tenant, owner, WorkspaceStorageMode.Dedicated, null);
            _ = await catalog.RegisterAsync(Guid.NewGuid(), first, new(4), new(Guid.NewGuid()), historyDomain, ct);

            byte[] content = "workspace-graph-payload"u8.ToArray();
            string digest = Sha256(content);
            string output = Path.Combine(root, "action-output");
            await File.WriteAllBytesAsync(output, content, ct);
            ArtifactStoreFiles actions = new(Path.Combine(root, "actions"));
            using (ArtifactStoreFiles.StoreLease initialized =
                   await actions.OpenLeaseAsync(create: true, ct, requireIndexedActions: true))
            {
                _ = initialized;
            }

            await new CasActions(actions).PublishAsync(Sha256("workspace-graph-action"u8.ToArray()), output, digest,
                ct);
            WorkspaceStorageDomain cacheDomain = new(new(Guid.NewGuid()), WorkspaceStorageKind.DocumentStore,
                actions.Root, "document-catalog-3",
                WorkspaceStorageCapabilities.Documents | WorkspaceStorageCapabilities.IndexedContent |
                WorkspaceStorageCapabilities.ActionCache, tenant, owner, WorkspaceStorageMode.Dedicated, null);
            _ = await catalog.RegisterAsync(Guid.NewGuid(), first, new(5), new(Guid.NewGuid()), cacheDomain, ct);

            ArtifactStoreFiles corpus = new(Path.Combine(root, "corpus"));
            using (ArtifactStoreFiles.StoreLease initialized =
                   await corpus.OpenLeaseAsync(create: true, ct, requireIndexedActions: true))
            using (CasReferenceIndex index = new(corpus))
            {
                _ = initialized;
                index.EnableCorpusRoots();
                await File.WriteAllBytesAsync(corpus.Blob(digest), content, ct);
                index.PublishCorpusRoot(Sha256("workspace-graph-inventory"u8.ToArray()), new(StringComparer.Ordinal)
                {
                    [digest] = content.Length
                }, ct);
            }

            _ = await catalog.RegisterAsync(Guid.NewGuid(), first, new(6), new(Guid.NewGuid()), cacheDomain with
            {
                Id = new(Guid.NewGuid()),
                Location = corpus.Root,
                Capabilities = WorkspaceStorageCapabilities.Documents | WorkspaceStorageCapabilities.IndexedContent |
                               WorkspaceStorageCapabilities.Corpus
            }, ct);

            string path = Path.Combine(shared, "blobs", document.Blob.Value);
            byte[] before = await File.ReadAllBytesAsync(path, ct);
            byte[] catalogBefore = await File.ReadAllBytesAsync(Path.Combine(shared, "documents.sqlite"), ct);
            using JsonDocument firstGraph =
                JsonDocument.Parse(await RunAsync(first, true, "graph", "verify", "--offline"));
            using JsonDocument secondGraph =
                JsonDocument.Parse(await RunAsync(second, true, "graph", "verify", "--offline"));
            JsonElement firstResult = firstGraph.RootElement.GetProperty("graph");
            JsonElement secondResult = secondGraph.RootElement.GetProperty("graph");

            Require(
                firstResult.GetProperty("complete").GetBoolean() && secondResult.GetProperty("complete").GetBoolean(),
                "An offline graph with available providers was incomplete: " + firstResult);
            Require(HasReference(firstResult, "pipeline-manifest", "Resolved") &&
                    firstResult.GetProperty("resources").EnumerateArray()
                        .Any(item => item.GetProperty("nativeId").GetString() == pipeline),
                "Pipeline manifest reference did not traverse into its registered Document Store.");
            Require(
                HasReference(firstResult, "action-output", "Resolved") &&
                HasReference(firstResult, "indexed-corpus-payload", "Resolved"),
                "Native CAS and corpus retention roots were not traversed.");
            Require(HasReference(firstResult, "document-stored-bytes", "Resolved") &&
                    HasReference(secondResult, "document-stored-bytes", "Resolved") &&
                    secondResult.GetProperty("ownership").EnumerateArray().All(claim =>
                        claim.GetProperty("resource").GetProperty("kind").GetString() != "Document"),
                "Shared resource acquired implicit Workspace ownership.");

            using JsonDocument selected = JsonDocument.Parse(await RunAsync(second, true, "graph", "references",
                domain.Id.Value.ToString("D"), "Document", document.Id.Value, "--offline", "--max-resources", "200"));
            Require(HasReference(selected.RootElement.GetProperty("graph"), "document-stored-bytes", "Resolved"),
                "Direct typed resource inspection lost its outgoing blob reference.");

            using JsonDocument sharedInventory = JsonDocument.Parse(await RunAsync(second, true, "retention", "inspect",
                "--offline", "--workspace", first.Value.ToString("D")));
            JsonElement sharedResult = sharedInventory.RootElement;
            Require(sharedResult.GetProperty("generation").GetProperty("schemaVersion").GetInt32() == 1 &&
                    sharedResult.GetProperty("scope").GetProperty("workspaces").GetArrayLength() == 2 &&
                    sharedResult.GetProperty("scope").GetProperty("hasOpenSharedAuthority").GetBoolean() &&
                    !sharedResult.GetProperty("analysis").GetProperty("complete").GetBoolean(),
                "Selecting every local shared binding let the inspection claim a closed authority: " + sharedResult);
            _ = await RunAsync(first, true, "retention", "inspect", "--offline", "--workspace",
                second.Value.ToString("D"),
                "--expected-generation", sharedResult.GetProperty("generation").GetProperty("sha256").GetString()!);
            using JsonDocument coverage =
                JsonDocument.Parse(await RunAsync(second, true, "graph", "coverage", "--offline"));
            Require(coverage.RootElement.GetProperty("coverage").EnumerateArray().Any(item =>
                    item.GetProperty("referencesComplete").GetBoolean() &&
                    item.GetProperty("rootsComplete").GetBoolean()),
                "Coverage command omitted explicit provider certificates.");
            using JsonDocument explanation = JsonDocument.Parse(await RunAsync(second, true, "retention", "explain",
                domain.Id.Value.ToString("D"), "Blob", document.Blob.Value, "--offline", "--workspace",
                first.Value.ToString("D")));
            JsonElement explained = explanation.RootElement.GetProperty("analysis").GetProperty("explanation");
            Require(explained.GetProperty("classification").GetString() == "Retained" &&
                    explained.GetProperty("explanations").GetArrayLength() == 2,
                "Shared blob lost its independent reference and pin witnesses: " + explained);
            using JsonDocument missingPeer =
                JsonDocument.Parse(await RunAsync(second, true, "retention", "inspect", "--offline"));
            Require(missingPeer.RootElement.GetProperty("scope").GetProperty("boundaryGaps").GetArrayLength() > 0,
                "An omitted registered shared binding was not reported.");

            using (FileStream held = DeploymentStorageLease.Open(shared))
            using (JsonDocument blocked =
                   JsonDocument.Parse(await RunAsync(second, false, "graph", "verify", "--offline")))
            {
                JsonElement graph = blocked.RootElement.GetProperty("graph");
                Require(!graph.GetProperty("complete").GetBoolean() &&
                        graph.GetProperty("consistency").GetString() == "BestEffort" &&
                        graph.GetProperty("providers").EnumerateArray().Any(provider =>
                            provider.GetProperty("coverage").GetString() == "Unavailable"),
                    "A writer lease failed to fence cross-store offline inspection.");
                using JsonDocument retentionBlocked =
                    JsonDocument.Parse(await RunAsync(second, false, "retention", "verify", "--offline"));
                Require(retentionBlocked.RootElement.GetProperty("generation").ValueKind == JsonValueKind.Null &&
                        retentionBlocked.RootElement.GetProperty("consistency").GetString() == "BestEffort",
                    "The writer lease permitted a retention generation.");
            }

            byte[] after = await File.ReadAllBytesAsync(path, ct);
            byte[] catalogAfter = await File.ReadAllBytesAsync(Path.Combine(shared, "documents.sqlite"), ct);
            Require(before.AsSpan().SequenceEqual(after) && catalogBefore.AsSpan().SequenceEqual(catalogAfter),
                "Read-only graph inspection changed document evidence.");
            await File.WriteAllBytesAsync(path, new byte[before.Length], ct);
            using JsonDocument corrupt =
                JsonDocument.Parse(await RunAsync(second, false, "retention", "verify", "--offline"));
            Require(
                corrupt.RootElement.GetProperty("coverage").EnumerateArray()
                    .Any(item => item.GetProperty("coverage").GetString() == "Corrupt"),
                "Inventory accepted corrupted document bytes.");
            File.Delete(path);
            using JsonDocument dangling =
                JsonDocument.Parse(await RunAsync(second, false, "graph", "verify", "--offline"));
            Require(HasReference(dangling.RootElement.GetProperty("graph"), "document-stored-bytes", "MissingRequired"),
                "Graph verify did not diagnose a missing required blob.");

            WorkspaceId isolated = (await catalog.CreateAsync(Guid.NewGuid(), tenant, owner, "isolated", ct)).Descriptor
                .Id;
            string dedicated = Path.Combine(root, "dedicated");
            DocumentStore isolatedStore = await DocumentStore.OpenProductionStoreAsync(dedicated, ct);
            DocumentDescriptor unused = await isolatedStore.PublishAsync(workflow, ct);
            WorkspaceStorageDomain isolatedDomain = domain with
            {
                Id = new(Guid.NewGuid()),
                Location = dedicated,
                Mode = WorkspaceStorageMode.Dedicated,
                ShareContract = null
            };
            _ = await catalog.RegisterAsync(Guid.NewGuid(), isolated, new(1), new(Guid.NewGuid()), isolatedDomain, ct);
            using JsonDocument verified =
                JsonDocument.Parse(await RunAsync(isolated, true, "retention", "verify", "--offline"));
            string generation = verified.RootElement.GetProperty("generation").GetProperty("sha256").GetString()!;
            Require(verified.RootElement.GetProperty("analysis").GetProperty("resources").EnumerateArray().Any(item =>
                    item.GetProperty("resource").GetProperty("nativeId").GetString() == unused.Id.Value &&
                    item.GetProperty("classification").GetString() == "UnreachableInVerifiedScope"),
                "A complete dedicated scope did not classify its unreferenced document.");
            _ = await RunAsync(isolated, true, "retention", "verify", "--offline", "--expected-generation", generation);
            string hostIdentity = Path.Combine(root, "isolated-host-id");
            await File.WriteAllTextAsync(hostIdentity, Guid.NewGuid().ToString("N"), ct);
            _ = await catalog.RegisterAsync(Guid.NewGuid(), isolated, new(2), new(Guid.NewGuid()), isolatedDomain with
            {
                Id = new(Guid.NewGuid()),
                Kind = WorkspaceStorageKind.EnvironmentState,
                Location = hostIdentity,
                Schema = "host-id-v1",
                Capabilities = WorkspaceStorageCapabilities.Provenance
            }, ct);
            using JsonDocument stale = JsonDocument.Parse(await RunAsync(isolated, false, "retention", "verify",
                "--offline",
                "--expected-generation", generation));
            Require(!stale.RootElement.GetProperty("analysis").GetProperty("complete").GetBoolean() &&
                    stale.RootElement.GetProperty("generation").GetProperty("sha256").GetString() != generation,
                "A new catalog revision accepted the old observation generation.");

            string sourceDirectory = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            await File.WriteAllTextAsync(Path.Combine(sourceDirectory, "main.cpp"), "int main() { return 0; }", ct);
            string lorePath = Path.Combine(root, "lore-store");
            string snapshot = await new LoreSnapshotStore(lorePath).CaptureAsync(sourceDirectory, ["main.cpp"], ct);
            _ = await catalog.RegisterAsync(Guid.NewGuid(), isolated, new(3), new(Guid.NewGuid()), isolatedDomain with
            {
                Id = new(Guid.NewGuid()),
                Kind = WorkspaceStorageKind.Lore,
                Location = lorePath,
                Schema = "lore-snapshot-v1",
                Capabilities = WorkspaceStorageCapabilities.Provenance
            }, ct);

            string campaignPath = CampaignEvidenceDocuments.TrialStorePath(Path.Combine(root, "active-campaign"),
                Guid.NewGuid().ToString("N"));
            byte[] corpusFrame = FuzzCorpusInventory.Encode(new Dictionary<string, string>(StringComparer.Ordinal)
            { ["seed"] = digest });
            DocumentDescriptor admittedCorpus = await CampaignEvidenceDocuments.PublishAsync(campaignPath, corpusFrame,
                DocumentCodec.FuzzCorpusCapnp, "active-trial-corpus", null, ct);
            _ = await catalog.RegisterAsync(Guid.NewGuid(), isolated, new(4), new(Guid.NewGuid()), isolatedDomain with
            {
                Id = new(Guid.NewGuid()),
                Kind = WorkspaceStorageKind.Campaign,
                Location = campaignPath,
                Schema = "document-catalog-6",
                Capabilities = WorkspaceStorageCapabilities.Documents
            }, ct);

            string tooling = Path.Combine(root, "tooling");
            if (OperatingSystem.IsLinux())
            {
                ProcessStartInfo start = StartInfo(cli, ["tooling", "lock", "--write"]);
                start.Environment["CMAKEWORKFLOW_TOOL_STORE"] = tooling;
                _ = await CaptureAsync(start, success: true);
                _ = await catalog.RegisterAsync(Guid.NewGuid(), isolated, new(5), new(Guid.NewGuid()),
                    isolatedDomain with
                    {
                        Id = new(Guid.NewGuid()),
                        Kind = WorkspaceStorageKind.ManagedTooling,
                        Location = tooling,
                        Schema = "managed-tool-lock-v1",
                        Capabilities = WorkspaceStorageCapabilities.Provenance
                    }, ct);
            }

            using JsonDocument nativePartial =
                JsonDocument.Parse(await RunAsync(isolated, true, "retention", "inspect", "--offline"));
            JsonElement nativeRoots = nativePartial.RootElement.GetProperty("roots");
            Require(nativeRoots.EnumerateArray().Any(item => IsRoot(item, "SourceSnapshot") &&
                                                             item.GetProperty("root").GetProperty("evidence")
                                                                 .GetProperty("nativeId").GetString() == snapshot) &&
                    nativeRoots.EnumerateArray().Any(item => IsRoot(item, "UnresolvedObligation")) &&
                    (!OperatingSystem.IsLinux() ||
                     nativeRoots.EnumerateArray().Any(item => IsRoot(item, "ToolingEvidence"))) &&
                    nativePartial.RootElement.GetProperty("analysis").GetProperty("resources").EnumerateArray()
                        .Any(item =>
                            item.GetProperty("resource").GetProperty("nativeId").GetString() ==
                            admittedCorpus.Id.Value &&
                            item.GetProperty("classification").GetString() == "Retained") &&
                    !nativePartial.RootElement.GetProperty("analysis").GetProperty("complete").GetBoolean(),
                "Lore, Tooling or incomplete campaign authority was incorrectly classified: " +
                nativePartial.RootElement.GetProperty("analysis").GetProperty("diagnostics"));

            async Task<string> RunAsync(WorkspaceId workspace, bool success, string group, string action,
                params string[] tail)
            {
                ProcessStartInfo start = StartInfo(cli, [
                    "workspace", "--catalog", catalog.DirectoryPath, group, action,
                    workspace.Value.ToString("D"), .. tail
                ]);
                return await CaptureAsync(start, success);
            }

            async Task<string> CaptureAsync(ProcessStartInfo start, bool success)
            {
                using Process process = Process.Start(start) ??
                                        throw new InvalidOperationException("Could not start graph CLI.");
                Task<string> stdout = process.StandardOutput.ReadToEndAsync(ct);
                Task<string> stderr = process.StandardError.ReadToEndAsync(ct);
                await process.WaitForExitAsync(ct);
                string output = await stdout;
                Require(process.ExitCode == 0 == success,
                    "Graph exit code disagrees with expectation. " + await stderr + output);
                return output;
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }

        Console.WriteLine(
            "Production reference and retention inspection, independent shared roots, generation matching and corruption refusal passed.");
    }

    private static bool HasReference(JsonElement graph, string family, string resolution) =>
        graph.GetProperty("references").EnumerateArray().Any(item =>
            item.GetProperty("reference").GetProperty("family").GetString() == family &&
            item.GetProperty("resolution").GetString() == resolution);

    private static bool IsRoot(JsonElement item, string kind) =>
        item.GetProperty("root").GetProperty("kind").GetString() == kind;
}