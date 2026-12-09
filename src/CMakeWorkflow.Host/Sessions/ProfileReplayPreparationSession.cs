using CMakeWorkflow.Core.Authority;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CMakeWorkflow.CMake.Serialization;
using CMakeWorkflow.CMake.Reporting;
using CMakeWorkflow.Binary.Capnp;
using CMakeWorkflow.Host.Workflows;
using CMakeWorkflow.Storage.Documents;
using CMakeWorkflow.Contracts.Workflows;
using CMakeWorkflow.Host.Profiling;
using CMakeWorkflow.Host.Protocol;
using CMakeWorkflow.Profiling.Replay;

namespace CMakeWorkflow.Host.Sessions;

public sealed partial class DoctorSession
{
    public Task<ProfilePreparation> ProfileReplayPrepareAsync(ProfileReplayPrepareRequest request,
        CancellationToken cancellationToken) =>
        ApplicationCallAsync(request, async (paths, ct) =>
        {
            if (request.RequestId is not { Length: 32 } || !request.RequestId.All(Uri.IsHexDigit))
            {
                throw new ApplicationRefusal("invalid_argument", "RequestId must be a 32-digit hex identifier.");
            }

            string directory = paths.Require(request.ResultsDirectory);
            string baseline = paths.Require(request.BaselineDirectory);
            string candidate = paths.Require(request.CandidateDirectory);
            ProfileReplayOptions options = new(baseline, candidate, request.NodeId, request.CaseName,
                request.HarnessIndex, request.Backend, directory, request.TimeoutSeconds);
            string id = CanonicalRequestId(request.RequestId);
            if (request.Native)
            {
                using DurableAcceptanceStore ledger = NativeWorkflowPreparation.OpenLedger(paths);
                (NativeExecutionReport before, DocumentId beforeId) = await ledger.ReadReplaySourceAsync(baseline, ct);
                (NativeExecutionReport after, DocumentId afterId) = await ledger.ReadReplaySourceAsync(candidate, ct);
                WorkflowDocument native = await ProfileReplayCommand.PrepareNativeWorkflowAsync(options, before, after,
                    path => { _ = paths.Require(path); }, ct);
                ReplayPreparation replay = new(beforeId.Value, afterId.Value, request.NodeId, request.CaseName,
                    request.HarnessIndex);
                (string nativeManifest, string nativeHash) = await NativeWorkflowPreparation.PublishAsync(paths, ledger,
                    id, directory, native, replay, ct);
                return new ProfilePreparation(1, nativeManifest, nativeHash, directory);
            }

            WorkflowDocument workflow = await ProfileReplayCommand.PrepareWorkflowAsync(options,
                path => { _ = paths.Require(path); }, ct);
            byte[] bytes = Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(workflow, WorkflowJson.Default.WorkflowDocument) + "\n");
            string hash = Convert.ToHexString(SHA256.HashData(bytes));
            string manifest = paths.Require(Path.Combine(directory, "profile-replay-workflow-" + id + ".json"));
            string bindingDirectory = paths.Require(Path.Combine(paths.WorkspaceDirectory,
                ".cmakeworkflow", "profile-replay-preparations"));
            _ = Directory.CreateDirectory(bindingDirectory);
            string binding = paths.Require(Path.Combine(bindingDirectory, id + ".json"));
            ProfilePreparation prepared = new(1, manifest, hash, directory);
            await CommitOnceAsync(binding,
                JsonSerializer.SerializeToUtf8Bytes(prepared, HostJson.Default.ProfilePreparation), ct);
            _ = Directory.CreateDirectory(directory);
            await CommitOnceAsync(manifest, bytes, ct);
            return prepared;
        }, cancellationToken);
}
