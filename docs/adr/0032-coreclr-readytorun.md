# 0032. Self-contained CoreCLR and managed extensions

Status: proposed after P14. The baseline is the Docker draft at e8c37a3.

## Production publishing

The CLI and persistent Host use the same executable. Publish the entire directory for a specific RID.

```sh
dotnet publish src/CMakeWorkflow -c Release -r linux-x64 -warnaserror -o out/release
dotnet run --file tools/scripts/verify-production.cs -c Release -- out/release
```

Choose the target RID, for example win-x64 or osx-arm64. Install into a fresh versioned directory. Keep the executable, runtime libraries, managed assemblies, deps and runtimeconfig files together for local deployment and SSH activation. Roll back by selecting the previous complete directory. Check deployment disk quotas before rollout.

RID publishes include CoreCLR and ReadyToRun images with tiered compilation and Dynamic PGO. Hot methods may be recompiled. Trimming and single-file packaging are disabled. Ordinary builds without a RID remain framework-dependent. The CI path out/native is retained for existing consumers. Its name no longer indicates NativeAOT.

The runtime choice leaves the scheduler, binary IR, Cap’n Proto, generated serializers, persistence and transport protocols intact. Isolated workers and independent AOT consumers retain their own publish settings. NativeAOT qualification of libraries remains useful. Publishing the complete extensible application as NativeAOT is outside this decision.

## Consequences

The application can load managed assemblies at runtime. Runtime files expand the distribution and startup and idle memory must be measured against the old executable. Measure on the same machine and SDK with the same input and warmup. Keep startup measurements separate from sustained scheduler and storage throughput.

The optional Compose SDK worker continues to use the official Go implementation. The C# provider invokes the official Compose plugin and shares execution and ownership checks. Removing the SDK worker requires equivalent remote targeting, authentication, failure reporting and recovery evidence. A runtime change alone cannot establish that equivalence.

## Managed authoring boundary

The CLI references the internal Framework project, which references the separately packaged PluginSdk. A [trusted authoring plugin](../../examples/plugins/ComposePlan/README.md) returns the existing mixed workflow definition. The CLI serializes with the generated context, validates against the destination workspace and creates a new file. Execution remains an explicit operation through existing admission and scheduling. There is no new RPC code-loading endpoint.

The loader shares the SDK and model assembly identities and uses a collectible AssemblyLoadContext per invocation for private managed and native dependencies. The assembly resolver may fall back to normal runtime resolution. This is dependency isolation for trusted plugins only. Unload is cooperative and cannot stop a plugin that ignores cancellation.

## Linux x64 comparison

A local test used SDK 10.0.404, runtime 10.0.15, an AMD EPYC 9V74 VM with a four CPU quota, and the same detached checkout of e8c37a3. Publish Release for linux-x64 into two fresh directories. For the second publish apply only the CLI csproj change in 192d93c, retaining the same dependency builds. The plugin and additional Compose operations were excluded from this comparison.

Run `dotnet run --file benchmarks/measure-persistence-startup.cs -c Release -- /absolute/publish/CMakeWorkflow` for NativeAOT, R2R, R2R and NativeAOT in that order. Each invocation starts fresh processes and reports the median of seven samples after two warmups. The filesystem cache was not flushed. The Host measurement ends at the first successful Unix socket connection, before an RPC request.

| Metric | NativeAOT | CoreCLR ReadyToRun |
| --- | ---: | ---: |
| CLI tooling catalog, two medians in ms | 37.734 / 49.906 | 66.785 / 66.139 |
| Host endpoint, two medians in ms | 42.541 / 46.487 | 87.385 / 87.441 |
| Host RSS after about 300 ms, bytes | 61,493,248 / 61,493,248 | 76,259,328 / 75,968,512 |
| CPU in the first 50–300 ms, ms | 0 / 0 | 40 / 50 |
| Entire publish directory, bytes | 329,918,739 | 235,954,485 |
| Excluding .dbg and .pdb files, bytes | 121,615,407 | 228,373,521 |

The large NativeAOT debug file changes the size ranking when included. Compare complete deployments with equivalent symbol policies. This test shows higher startup latency and resident memory on CoreCLR. It does not measure long-running throughput, scheduler latency under contention, or PGO benefit.

Appending `--settled` waits two seconds after connection and samples CPU for the following second. One additional run per build measured median CPU time of 0 ms on both at the available timer resolution. Median RSS was 61,517,824 and 76,066,816 bytes respectively. The short initial CPU sample includes startup activity.
