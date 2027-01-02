# P17 initial production dependency inventory

Baseline: 11094f8 (P16 merge); direct declared project and package refs, not an evaluated runtime closure. Architecture.proj remains authoritative for transitive boundaries.

Production projects: 47.

| Project | Direct project references | Explicit package references (declared versions) |
| --- | --- | --- |
| CMakeWorkflow | CMakeWorkflow.Framework, CMakeWorkflow.Ecosystems, CMakeWorkflow.Node.ProjectModel, CMakeWorkflow.Node.Tooling, CMakeWorkflow.DotNet.ProjectModel, CMakeWorkflow.DotNet.Tooling, CMakeWorkflow.Hosting, CMakeWorkflow.Workspace.Administration, CMakeWorkflow.Execution.Evidence, CMakeWorkflow.Execution.Persistence, CMakeWorkflow.Developer, CMakeWorkflow.Core, CMakeWorkflow.Storage.Documents, CMakeWorkflow.CMake, CMakeWorkflow.Campaigns, CMakeWorkflow.Profiling, CMakeWorkflow.History, CMakeWorkflow.Tooling, CMakeWorkflow.Host, CMakeWorkflow.Client, CMakeWorkflow.Pipelines.Coordinator, CMakeWorkflow.Sources | — |
| CMakeWorkflow.Binary.Capnp | Capnp.Managed, CMakeWorkflow.Contracts | — |
| CMakeWorkflow.CMake | CMakeWorkflow.CMake.Authoring, CMakeWorkflow.CMake.SourceTools, CMakeWorkflow.CMake.ProjectModel, CMakeWorkflow.Execution.Evidence, CMakeWorkflow.Execution.Persistence, CMakeWorkflow.Core, CMakeWorkflow.Contracts, CMakeWorkflow.Tooling | Microsoft.Extensions.Logging.Abstractions 10.0.0 |
| CMakeWorkflow.CMake.Authoring | CMakeWorkflow.Contracts, CMakeWorkflow.Core, CMakeWorkflow.Execution.Evidence, CMakeWorkflow.Execution.Persistence, CMakeWorkflow.CMake.ProjectModel | — |
| CMakeWorkflow.CMake.ProjectModel | CMakeWorkflow.Ecosystems, CMakeWorkflow.Contracts, CMakeWorkflow.Core, CMakeWorkflow.Execution.Evidence, CMakeWorkflow.Execution.Persistence, CMakeWorkflow.Tooling | — |
| CMakeWorkflow.CMake.SourceTools | CMakeWorkflow.Contracts, CMakeWorkflow.Core, CMakeWorkflow.Tooling, CMakeWorkflow.CMake.ProjectModel | — |
| CMakeWorkflow.Campaigns | CMakeWorkflow.Campaigns.Evidence, CMakeWorkflow.Execution.Evidence, CMakeWorkflow.Execution.Persistence, CMakeWorkflow.Storage.Documents, CMakeWorkflow.Core, CMakeWorkflow.CMake | — |
| CMakeWorkflow.Campaigns.Evidence | CMakeWorkflow.Core, CMakeWorkflow.Execution.Persistence, CMakeWorkflow.Binary.Capnp, CMakeWorkflow.Storage.Documents, Capnp.Managed | — |
| CMakeWorkflow.Client | CMakeWorkflow.Contracts | StreamJsonRpc 2.26.150, SSH.NET 2026.0.0 |
| CMakeWorkflow.Contracts | — | — |
| CMakeWorkflow.Core | CMakeWorkflow.Execution.Evidence, CMakeWorkflow.Contracts | Microsoft.Data.Sqlite.Core 10.0.0, SQLitePCLRaw.bundle_e_sqlite3 3.0.5 |
| CMakeWorkflow.Developer | CMakeWorkflow.CMake.Authoring, CMakeWorkflow.CMake.SourceTools, CMakeWorkflow.Tooling, CMakeWorkflow.Contracts, CMakeWorkflow.Core, CMakeWorkflow.Execution.Evidence, CMakeWorkflow.Execution.Persistence, CMakeWorkflow.Scripting, CMakeWorkflow.CMake.ProjectModel, CMakeWorkflow.Client | — |
| CMakeWorkflow.DotNet.MSBuildWorker | CMakeWorkflow.Contracts | Microsoft.Diagnostics.Tracing.TraceEvent [4.0.0] |
| CMakeWorkflow.DotNet.ProjectModel | CMakeWorkflow.Ecosystems, CMakeWorkflow.Contracts, CMakeWorkflow.Core, CMakeWorkflow.DotNet.MSBuildWorker | — |
| CMakeWorkflow.DotNet.Tooling | CMakeWorkflow.Tooling | — |
| CMakeWorkflow.Ecosystems | CMakeWorkflow.Core | — |
| CMakeWorkflow.EtwStackReader | — | Microsoft.Diagnostics.Tracing.TraceEvent [4.0.0], Microsoft.Windows.EventTracing.Processing.All [1.12.10] |
| CMakeWorkflow.Execution.Evidence | CMakeWorkflow.Contracts | — |
| CMakeWorkflow.Execution.Persistence | Capnp.Managed, CMakeWorkflow.Binary.Capnp, CMakeWorkflow.Contracts, CMakeWorkflow.Core, CMakeWorkflow.Execution.Evidence | Microsoft.Data.Sqlite.Core 10.0.0, SQLitePCLRaw.bundle_e_sqlite3 3.0.5 |
| CMakeWorkflow.Framework | CMakeWorkflow.PluginSdk | Microsoft.Extensions.Hosting 10.0.0 |
| CMakeWorkflow.Framework.Mef | — | Microsoft.VisualStudio.Composition 18.9.99 |
| CMakeWorkflow.Framework.ServiceBroker | — | Microsoft.ServiceHub.Framework 4.11.220, Microsoft.VisualStudio.Composition 18.9.99 |
| CMakeWorkflow.History | CMakeWorkflow.Execution.Evidence, CMakeWorkflow.Execution.Persistence, CMakeWorkflow.Campaigns.Evidence, CMakeWorkflow.Storage.Documents, CMakeWorkflow.Binary.Capnp, CMakeWorkflow.Core, CMakeWorkflow.Contracts | Microsoft.Data.Sqlite.Core 10.0.0, SQLitePCLRaw.bundle_e_sqlite3 3.0.5 |
| CMakeWorkflow.Host | CMakeWorkflow.Operations.Persistence, CMakeWorkflow.Execution.Evidence, CMakeWorkflow.Execution.Persistence, CMakeWorkflow.Tooling, CMakeWorkflow.Node.Tooling, CMakeWorkflow.DotNet.ProjectModel, CMakeWorkflow.DotNet.Tooling, CMakeWorkflow.Ecosystems, CMakeWorkflow.CMake, CMakeWorkflow.Core, CMakeWorkflow.Storage.Documents, CMakeWorkflow.Profiling, CMakeWorkflow.Campaigns, CMakeWorkflow.History, CMakeWorkflow.Sources | StreamJsonRpc 2.26.150, Microsoft.Extensions.Logging.Abstractions 10.0.0, System.Threading.RateLimiting 10.0.0 |
| CMakeWorkflow.Hosting | CMakeWorkflow.Framework, CMakeWorkflow.PluginSdk, CMakeWorkflow.Core, CMakeWorkflow.Client, CMakeWorkflow.Contracts, CMakeWorkflow.Host | Microsoft.Extensions.Hosting 10.0.0, Microsoft.Extensions.Hosting.WindowsServices 10.0.0 |
| CMakeWorkflow.Node.ProjectModel | CMakeWorkflow.Ecosystems | Semver 3.0.0, YamlDotNet 18.1.2, Microsoft.Extensions.FileSystemGlobbing 10.0.0 |
| CMakeWorkflow.Node.Tooling | CMakeWorkflow.Node.ProjectModel, CMakeWorkflow.Tooling | — |
| CMakeWorkflow.Operations.Persistence | Capnp.Managed, CMakeWorkflow.Binary.Capnp, CMakeWorkflow.CMake, CMakeWorkflow.Contracts, CMakeWorkflow.Core, CMakeWorkflow.Execution.Evidence, CMakeWorkflow.Execution.Persistence, CMakeWorkflow.History, CMakeWorkflow.Sources, CMakeWorkflow.Storage.Documents, CMakeWorkflow.Tooling | Microsoft.Data.Sqlite.Core 10.0.0, SQLitePCLRaw.bundle_e_sqlite3 3.0.5 |
| CMakeWorkflow.PerfToolkitReader | — | Microsoft.Performance.Toolkit.Engine [1.3.14], Microsoft.Performance.Toolkit.Plugins.PerfDataExtension [0.2.0], Microsoft.LinuxTracepoints.Decode [0.2.0.24], Microsoft.LinuxTracepoints.Types [0.2.0.24], Microsoft.Performance.Toolkit.Plugins.LTTngPlugin [1.3.1], Microsoft.Performance.Toolkit.Plugins.LTTngCtfPlayback [1.2.3] |
| CMakeWorkflow.Pipelines | CMakeWorkflow.Pipelines.Definition | — |
| CMakeWorkflow.Pipelines.Coordinator | CMakeWorkflow.Pipelines.Persistence, CMakeWorkflow.Client | — |
| CMakeWorkflow.Pipelines.Definition | — | — |
| CMakeWorkflow.Pipelines.Federation | CMakeWorkflow.Client, CMakeWorkflow.Pipelines.GitHub | — |
| CMakeWorkflow.Pipelines.GitHub | CMakeWorkflow.Pipelines.Persistence | — |
| CMakeWorkflow.Pipelines.Persistence | CMakeWorkflow.Storage.Documents, CMakeWorkflow.Core, CMakeWorkflow.Pipelines, CMakeWorkflow.Pipelines.Definition, CMakeWorkflow.Pipelines.Serialization, CMakeWorkflow.Binary.Capnp | Microsoft.Data.Sqlite.Core 10.0.0, SQLitePCLRaw.bundle_e_sqlite3 3.0.5 |
| CMakeWorkflow.Pipelines.Serialization | Capnp.Managed, CMakeWorkflow.Pipelines.Definition, CMakeWorkflow.Binary.Capnp | — |
| CMakeWorkflow.PluginSdk | — | Microsoft.Extensions.Hosting.Abstractions 10.0.0 |
| CMakeWorkflow.Profiling | CMakeWorkflow.Execution.Evidence, CMakeWorkflow.Execution.Persistence, CMakeWorkflow.Core, CMakeWorkflow.CMake, CMakeWorkflow.History, CMakeWorkflow.Storage.Documents | NRandom [2.0.2], Redzen [16.0.0] |
| CMakeWorkflow.Scripting | CMakeWorkflow.Contracts, CMakeWorkflow.Client | — |
| CMakeWorkflow.Sources | Capnp.Managed, CMakeWorkflow.Core | LoreVcs 0.10.0 |
| CMakeWorkflow.Storage.Documents | CMakeWorkflow.Execution.Evidence, CMakeWorkflow.Execution.Persistence, CMakeWorkflow.Pipelines.Serialization, CMakeWorkflow.Core, CMakeWorkflow.Binary.Capnp | Microsoft.Data.Sqlite.Core 10.0.0, SQLitePCLRaw.bundle_e_sqlite3 3.0.5 |
| CMakeWorkflow.Tooling | CMakeWorkflow.Core, CMakeWorkflow.Binary.Capnp | SharpCompress 0.50.12 |
| CMakeWorkflow.Workspace.Administration | CMakeWorkflow.Binary.Capnp, CMakeWorkflow.CMake, CMakeWorkflow.Client, CMakeWorkflow.Contracts, CMakeWorkflow.Core, CMakeWorkflow.Execution.Evidence, CMakeWorkflow.Execution.Persistence, CMakeWorkflow.History, CMakeWorkflow.Operations.Persistence, CMakeWorkflow.Pipelines.Persistence, CMakeWorkflow.Sources, CMakeWorkflow.Storage.Documents, CMakeWorkflow.Tooling | — |
| Capnp.Managed | — | — |
| Capnp.Managed.CodeGen | Capnp.Managed.Schema | — |
| Capnp.Managed.Compiler | Capnp.Managed.CodeGen | — |
| Capnp.Managed.Schema | Capnp.Managed | — |

Non-.NET ComposeWorker is a separately built Go worker; preserve its binary Cap’n Proto protocol and functional coverage. Worker/driver binaries are excluded from generic application composition unless a real service ownership seam requires it.
