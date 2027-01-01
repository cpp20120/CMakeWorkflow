# Trusted workflow authoring plugin

From the repository root, build the example and explicitly load it in the local CLI.

```sh
dotnet build examples/plugins/ComposePlan -c Release -warnaserror
dotnet run --project src/CMakeWorkflow -c Release -- plugin author examples/plugins/ComposePlan/bin/Release/net10.0/ComposePlan.dll plan.json
dotnet run --project src/CMakeWorkflow -c Release -- workflow docker plan . plan.json
```

Choose a new file in the intended workspace root. Authoring validates the graph and refuses to replace an existing file. Review the output before submitting it through the normal workflow commands. The sample only requests the Compose version and resolved dependency graph. Execution requires a trusted local Compose project.

Only load code you trust. Plugins run with the CLI user's full permissions. Each invocation uses a collectible AssemblyLoadContext with a private dependency resolver and shares the SDK and workflow model assemblies with the CLI. Match their assembly identities exactly. Keep the plugin deps.json and private dependencies together. Unloading is cooperative. Threads or global references may keep a context alive.

Implement one exported concrete class with a public parameterless constructor implementing IWorkflowPlugin<DockerWorkflowDefinition>. Return a typed workflow, observe cancellation and release resources on disposal. The CLI uses generated JSON serialization and the existing process planner. No plugin path is accepted from a manifest or RPC. This first extension point covers mixed workflow authoring only.
