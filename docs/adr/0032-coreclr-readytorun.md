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
