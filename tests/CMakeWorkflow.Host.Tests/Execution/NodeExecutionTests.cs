using System.Diagnostics;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using System.Xml.Linq;
using CMakeWorkflow.Contracts.Node;
using CMakeWorkflow.Contracts.DotNet;
using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Host.Execution;
using CMakeWorkflow.Node.Tooling;

namespace CMakeWorkflow.Host.Tests.Execution;

internal static class NodeExecutionTests
{
    private static readonly string Hash = new('a', 64);

    internal static async Task RunAsync()
    {
        NativeGraphPreservesOperationAndPolicies();
        DotNetGraphPreservesTypedOperation();
        await DotNetTestRunnerBindsArgumentsAsync();
        await NativeRestoreBindingRejectsNonWorkspaceAssetsAsync();
        PackGeneratedImportsBindOnlyWorkspaceStore();
        await NuGetCredentialSecurityTests.RunAsync();
        RestorePoliciesAreManagerSpecific();
        await ReportsPreserveAttemptsAndRejectContradictionsAsync();
        Console.WriteLine("PASS Node.js operation wire, manager restore policies, and report normalization");
    }

    private static void PackGeneratedImportsBindOnlyWorkspaceStore()
    {
        string store = Path.Combine(Path.GetTempPath(), "workspace", ".cmakeworkflow", "dotnet-packages");
        string root = store + Path.DirectorySeparatorChar;
        string other = Path.Combine(Path.GetTempPath(), "machine-packages") + Path.DirectorySeparatorChar;
        XNamespace msbuild = "http://schemas.microsoft.com/developer/msbuild/2003";
        const string condition = "'$(ExcludeRestorePackageImports)' != 'true'";
        byte[] targets = Bytes(new XElement(msbuild + "Project", new XAttribute("ToolsVersion", "14.0")));
        Check(Accept(root, root, [root]), "The isolated package store was not admitted.");
        Check(Accept(root, root + ";" + store, [root, root]),
            "Repeating the exact isolated package store must not disable Pack caching.");
        Check(!Accept(root, root + ";" + other, [root]), "An external package folder was admitted.");
        Check(!Accept(root, root + ";", [root]), "An empty package folder was admitted.");
        Check(!Accept(root, string.Empty, [root]), "A missing package folder was admitted.");
        Check(!Accept(root, root, [root, other]), "An external generated SourceRoot was admitted.");
        Check(!Accept(other, root, [root]), "An external NuGetPackageRoot was admitted.");
        string profile = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        string profileRoot = "$(UserProfile)" + Path.DirectorySeparatorChar +
                             Path.GetRelativePath(profile, store);
        Check(Accept(profileRoot, root + ";" + store, [root, root], profile),
            "NuGet's profile-relative spelling of the same store must be admitted.");
        Check(Accept(profileRoot + Path.DirectorySeparatorChar, root, [root], profile),
            "The exact profile-relative store may end in a directory separator.");
        Check(!Accept(profileRoot, root, [root]), "A profile-derived root without a bound profile was admitted.");
        Check(!Accept(profileRoot, root, [root], other), "A profile-derived root with another profile was admitted.");
        Check(!Accept(profileRoot + "-other", root, [root], profile), "A different profile-relative store was admitted.");
        Check(!Accept(profileRoot.Replace("$(UserProfile)", "$(HOME)", StringComparison.Ordinal), root, [root], profile),
            "An unrelated MSBuild property was admitted.");
        Check(!Accept(profileRoot + "$(Expression)", root, [root], profile), "A nested MSBuild expression was admitted.");
        Check(!Accept(profileRoot, root + ";" + other, [root], profile), "An external fallback was admitted.");
        Check(!Accept(profileRoot, root, [root, other], profile), "An external SourceRoot was admitted.");
        Console.WriteLine("PASS Pack generated imports accept only identical Workspace store references");

        bool Accept(string packageRoot, string packageFolders, string[] sourceRoots, string? userProfile = null)
        {
            XElement props = new(msbuild + "Project", new XAttribute("ToolsVersion", "14.0"),
                new XElement(msbuild + "PropertyGroup", new XAttribute("Condition", condition),
                    new XElement(msbuild + "NuGetPackageRoot", new XAttribute("Condition", "'$(NuGetPackageRoot)' == ''"),
                        packageRoot),
                    new XElement(msbuild + "NuGetPackageFolders", new XAttribute("Condition", "'$(NuGetPackageFolders)' == ''"),
                        packageFolders)),
                new XElement(msbuild + "ItemGroup", new XAttribute("Condition", condition),
                    sourceRoots.Select(path => new XElement(msbuild + "SourceRoot", new XAttribute("Include", path)))));
            return DotNetPackCacheClosure.GeneratedImportsAreClosed(Bytes(props), targets, store, userProfile);
        }

        static byte[] Bytes(XElement xml) => Encoding.UTF8.GetBytes(xml.ToString());
    }

    private static async Task NativeRestoreBindingRejectsNonWorkspaceAssetsAsync()
    {
        string workspace = Directory.CreateTempSubdirectory("cmwf-native-restore-binding-").FullName;
        try
        {
            WorkspaceReadPaths paths = new(workspace);
            string project = Path.Combine(paths.WorkspaceDirectory, "App.csproj");
            string packages = Path.Combine(paths.WorkspaceDirectory, ".cmakeworkflow", "dotnet-packages");
            string other = Path.Combine(paths.WorkspaceDirectory, "unexpected-packages");
            string assetsPath = Path.Combine(Directory.CreateDirectory(Path.Combine(paths.WorkspaceDirectory, "obj"))
                .FullName, "project.assets.json");
            DotNetExecutionSpec spec = new("App.csproj", Hash, DotNetOperationKind.Publish);
            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
            CancellationToken ct = deadline.Token;
            await RejectAsync(Path.Combine(paths.WorkspaceDirectory, "Other.csproj"), packages, [packages], "projectPath");
            await RejectAsync(project, other, [packages], "packagesPath");
            await RejectAsync(project, packages, [packages, other], "packageFolders");
            await RejectAsync(project, packages, [other], "packageFolders");
            await RejectAsync(project, packages, [], "packageFolders");
            Console.WriteLine("PASS NativeAOT restore binding rejects wrong project, store, and extra/missing package folders");

            async Task RejectAsync(string actualProject, string actualPackages, string[] packageFolders,
                string expectedDiagnostic)
            {
                JsonObject folders = [];
                foreach (string folder in packageFolders)
                {
                    folders.Add(folder, new JsonObject());
                }

                JsonObject assets = new()
                {
                    ["project"] = new JsonObject
                    {
                        ["restore"] = new JsonObject
                        {
                            ["projectPath"] = actualProject,
                            ["packagesPath"] = actualPackages
                        }
                    },
                    ["packageFolders"] = folders
                };
                await File.WriteAllTextAsync(assetsPath, assets.ToJsonString(), ct);
                try
                {
                    _ = await DotNetNativePacks.VerifyAsync(spec, paths, "linux-x64", ct);
                    throw new UnreachableException("Invalid NativeAOT restore binding was accepted.");
                }
                catch (InvalidDataException error)
                {
                    Check(error.Message.Contains(expectedDiagnostic, StringComparison.Ordinal),
                        "NativeAOT restore refused the wrong binding: " + error.Message);
                }
            }
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    private static async Task DotNetTestRunnerBindsArgumentsAsync()
    {
        string workspace = Directory.CreateTempSubdirectory("cmwf-dotnet-test-selection-").FullName;
        try
        {
            string nested = Directory.CreateDirectory(Path.Combine(workspace, "tests")).FullName;
            string project = Path.Combine(nested, "Sample.csproj");
            WorkspaceReadPaths paths = new(workspace);
            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
            CancellationToken ct = deadline.Token;
            string parentSettings = Path.Combine(workspace, "global.json");
            string nearestSettings = Path.Combine(nested, "global.json");
            await File.WriteAllTextAsync(parentSettings, /*lang=json*/ """
                                                         { // The SDK allows comments in global.json.
                                                             "test": { "runner": "microsoft.testing.platform" }
                                                         }
                                                         """, ct);
            DotNetTestRunner mtp =
                await DotNetTestCommand.ResolveRunnerAsync(project, "10.0.405", DotNetTestRunner.Auto, paths, ct);
            Check(mtp == DotNetTestRunner.MicrosoftTestingPlatform, "Auto did not select the opted-in .NET 10 runner.");
            await File.WriteAllTextAsync(nearestSettings, "{}", ct);
            DotNetTestRunner vstest =
                await DotNetTestCommand.ResolveRunnerAsync(project, "10.0.405", DotNetTestRunner.VSTest, paths, ct);
            Check(vstest == DotNetTestRunner.VSTest, "A closer global.json must shadow its parents.");
            try
            {
                _ = await DotNetTestCommand.ResolveRunnerAsync(project, "10.0.405", mtp, paths, ct);
                throw new UnreachableException("A runner requirement incompatible with global.json was accepted.");
            }
            catch (InvalidDataException error)
            {
                Check(error.Message.Contains("test.runner", StringComparison.Ordinal),
                    "The runner mismatch lacked configuration guidance.");
            }

            string report = Path.Combine(workspace, "test.trx");
            DotNetExecutionSpec spec = new("tests/Sample.csproj", Hash, DotNetOperationKind.Test) { ListTests = true };
            List<string> args = [];
            DotNetTestCommand.AddEvidenceArguments(args, spec, mtp, report);
            Check(
                args.SequenceEqual([
                    "--list-tests", "--results-directory", workspace, "--report-trx", "--report-trx-filename",
                    "test.trx"
                ]),
                "MTP evidence must use its TRX extension and avoid VSTest logger switches.");
            args.Clear();
            DotNetExecutionSpec filtered = spec with { TestFilter = "FullyQualifiedName~Smoke" };
            DotNetTestCommand.AddEvidenceArguments(args, filtered, vstest, report);
            Check(
                args.SequenceEqual([
                    "--filter", filtered.TestFilter, "--list-tests", "--results-directory", workspace, "--logger",
                    "trx;LogFileName=test.trx"
                ]),
                "VSTest evidence must preserve filtering and use its TRX logger.");
            ExpectInvalid(() => DotNetTestCommand.AddEvidenceArguments([], filtered, mtp, report));

            string cobertura = Path.Combine(workspace, "coverage.xml");
            DotNetExecutionSpec coverageSpec = spec with { ListTests = false, Framework = "net10.0" };
            args.Clear();
            DotNetTestCommand.AddEvidenceArguments(args, coverageSpec, mtp, null, cobertura);
            Check(
                args.SequenceEqual([
                    "--coverage", "--coverage-output", cobertura, "--coverage-output-format", "cobertura"
                ]),
                "Microsoft.Testing.Platform must bind the declared coverage artifact to its extension flags.");
            ExpectInvalid(() => DotNetTestCommand.AddEvidenceArguments([], spec, mtp, null, cobertura));
            ExpectInvalid(() => DotNetTestCommand.AddEvidenceArguments([], coverageSpec, vstest, null, cobertura));
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    private static void DotNetGraphPreservesTypedOperation()
    {
        byte[] legacy = JsonSerializer.SerializeToUtf8Bytes(new ProcessWorkflowNode("literal", "tool"),
            ProcessWorkflowJson.Default.ProcessWorkflowNode);
        using (JsonDocument legacyDocument = JsonDocument.Parse(legacy))
        {
            Check(!legacyDocument.RootElement.TryGetProperty("dotNet", out _),
                "A null .NET provider changed legacy process JSON serialization.");
        }

        DotNetExecutionSpec spec = new("src/App/App.csproj", Hash, DotNetOperationKind.Publish)
        {
            Configuration = "Release",
            Platform = "AnyCPU",
            Framework = "net10.0",
            RuntimeIdentifier = "linux-x64",
            SelfContained = false,
            NativeAot = true,
            Trimmed = true,
            ReadyToRun = false,
            SingleFile = true,
            NoBuild = true,
            NoRestore = true,
            LockedRestore = true,
            ForceEvaluate = true,
            StaticGraphRestore = true,
            Offline = true,
            MaxCpuCount = 4,
            Entry = "src/App/Program.cs",
            OutputDirectory = "artifacts/publish",
            NuGetConfig = "NuGet.Config",
            PackageSources = ["https://api.nuget.org/v3/index.json"],
            GlobalProperties =
                ImmutableSortedDictionary<string, string>.Empty.Add("ContinuousIntegrationBuild", "true"),
            Targets = ["Publish"],
            Inputs = [new("src/App/App.csproj", Hash)],
            Artifacts = [new("app", "artifacts/publish/App", Required: true)],
            TestRunner = DotNetTestRunner.VSTest,
            TestFilter = "FullyQualifiedName~Smoke",
            ListTests = true,
            Binlog = "artifacts/build.binlog",
            Profile = DotNetDiagnosticProfile.EventPipe,
            Cache = false
        };
        ProcessWorkflowManifest input = new(1, "process", [new("publish", null, DotNet: spec)]);
        ProcessWorkflowManifest output = NativeProcessInput.Decode(NativeProcessInput.Encode(input, Hash), Hash);
        ProcessWorkflowNode roundtrip = output.Nodes.Single();
        DotNetExecutionSpec decoded = roundtrip.DotNet!;
        DotNetExecutionSpec scalarFields = decoded with
        {
            PackageSources = spec.PackageSources,
            GlobalProperties = spec.GlobalProperties,
            Targets = spec.Targets,
            Inputs = spec.Inputs,
            Artifacts = spec.Artifacts
        };
        Check(roundtrip.Executable is null && scalarFields == spec &&
              decoded.PackageSources.SequenceEqual(spec.PackageSources) &&
              decoded.GlobalProperties!.SequenceEqual(spec.GlobalProperties!) &&
              decoded.Targets.SequenceEqual(spec.Targets) &&
              decoded.Inputs.SequenceEqual(spec.Inputs) && decoded.Artifacts.SequenceEqual(spec.Artifacts) &&
              decoded.RestoreCredentials.IsDefault &&
              decoded.BinlogRetention == DotNetBinlogRetention.SanitizedEvidence,
            "Native process persistence failed to preserve the typed .NET operation.");

        // Wire evolution is independent of semantic validation. Raw binlogs and feed credentials cannot be used together at dispatch.
        DotNetExecutionSpec extended = spec with
        {
            RestoreCredentials = [new("Private", "fixture")],
            BinlogRetention = DotNetBinlogRetention.PublishRaw
        };
        ProcessWorkflowManifest extendedInput = input with { Nodes = [roundtrip with { DotNet = extended }] };
        DotNetExecutionSpec extendedDecoded = NativeProcessInput
            .Decode(NativeProcessInput.Encode(extendedInput, Hash), Hash).Nodes.Single().DotNet!;
        Check(extendedDecoded.RestoreCredentials.SequenceEqual(extended.RestoreCredentials) &&
              extendedDecoded.BinlogRetention == DotNetBinlogRetention.PublishRaw,
            "Native process persistence discarded a typed NuGet credential reference or binlog retention policy.");
        DotNetExecutionSpec valid = new("src/App/App.csproj", Hash, DotNetOperationKind.Build)
        {
            Inputs = [new("src/App/App.csproj", Hash)],
            Artifacts = [new("assembly", "artifacts/App.dll")]
        };
        _ = ProcessWorkflowDomain.ValidatePlan(new(1, "process", [new("build", null, DotNet: valid)]), null);
        ExpectInvalid(() => ProcessWorkflowDomain.ValidatePlan(new(1, "process", [
            new("build", null, DotNet: valid with { Project = "../App.csproj" })
        ]), null));
        ExpectInvalid(() => ProcessWorkflowDomain.ValidatePlan(new(1, "process", [
            new("build", null, DotNet: valid with { Inputs = [] })
        ]), null));
        DotNetExecutionSpec native = new(".", Hash, DotNetOperationKind.ExecuteNative)
        {
            Entry = "@dep/build/assembly",
            Inputs = [new("CMakeWorkflow.slnx", Hash)]
        };
        _ = ProcessWorkflowDomain.ValidatePlan(new(1, "process", [
            new("build", null, DotNet: valid), new("native", null, Dependencies: ["build"], DotNet: native)
        ]), null);
        ExpectInvalid(() => ProcessWorkflowDomain.ValidatePlan(new(1, "process", [
            new("build", null, DotNet: valid), new("native", null, Dependencies: [], DotNet: native)
        ]), null));

        DotNetExecutionSpec external = new(".", Hash, DotNetOperationKind.Test)
        {
            TestRunner = DotNetTestRunner.External,
            Entry = "bin/TestHost.exe",
            Inputs = [new("bin/TestHost.exe", Hash)],
            Artifacts = [new("tests", "@run/tests.trx", ReportFormat: NodeTestReportFormat.Trx)]
        };
        _ = ProcessWorkflowDomain.ValidatePlan(
            new(1, "process", [new("external", null, Arguments: ["--report-trx"], DotNet: external)]), null);
        ExpectInvalid(() => ProcessWorkflowDomain.ValidatePlan(new(1, "process", [
            new("external", null, DotNet: external with { Inputs = [new("config.json", Hash)] })
        ]), null));
        ExpectInvalid(() => ProcessWorkflowDomain.ValidatePlan(new(1, "process", [
            new("external", null, DotNet: external with { Artifacts = [] })
        ]), null));
        ExpectInvalid(() => ProcessWorkflowDomain.ValidatePlan(new(1, "process", [
            new("external", null, DotNet: external with { TestFilter = "FullyQualifiedName~Smoke" })
        ]), null));
        ExpectInvalid(() => ProcessWorkflowDomain.ValidatePlan(new(1, "process", [
            new("node", null, Node: new NodeExecutionSpec("apps/library", Hash, NodeOperationKind.Build)),
            new("dotnet", null, DotNet: spec)
        ]), null));
    }

    private static void NativeGraphPreservesOperationAndPolicies()
    {
        NodeExecutionSpec spec = new("apps/library", Hash, NodeOperationKind.EntryPoint)
        {
            Entry = "entry.mjs",
            Cache = true,
            Inputs = [new("apps/library/package.json", Hash), new("apps/library/entry.mjs", Hash)],
            Artifacts = [new("bundle", "@run/bundle")]
        };
        NodeWorkflowDefinition definition = new([
            new("restore", spec with { Kind = NodeOperationKind.Restore, Cache = false, Entry = null, Artifacts = [] }),
            new("bundle", spec)
            {
                Dependencies = ["restore"],
                Arguments = ["two words", "a; b"],
                Resources = ["dist"],
                TimeoutSeconds = 36
            }
        ]);
        ProcessWorkflowManifest input = ProcessWorkflowDomain.ValidatePlan(ProcessWorkflowDomain.ParsePlan(
            JsonSerializer.SerializeToUtf8Bytes(definition, NodeWorkflowJson.Default.NodeWorkflowDefinition)), null);
        ProcessWorkflowManifest output = NativeProcessInput.Decode(NativeProcessInput.Encode(input, Hash), Hash);
        ProcessWorkflowNode item = output.Nodes[1];
        Check(item.Node is { Cache: true, Project: "apps/library", Entry: "entry.mjs" } node &&
              node.ToolchainLock == Hash && node.Artifacts.SequenceEqual(spec.Artifacts) &&
              node.Inputs.SequenceEqual(spec.Inputs) && item.Dependencies!.SequenceEqual(["restore"]) &&
              item.Arguments!.SequenceEqual(["two words", "a; b"]) && item.Resources!.SequenceEqual(["dist"]) &&
              item.TimeoutSeconds == 36, "Native graph failed to preserve the admitted step.");
        ExpectInvalid(() => ProcessWorkflowDomain.ValidatePlan(new(1, "process", [
            input.Nodes[0] with { Dependencies = ["bundle"] }, input.Nodes[1]
        ]), null));
        ExpectInvalid(() => ProcessWorkflowDomain.ValidatePlan(new(1, "process", [
            input.Nodes[1] with
            {
                Dependencies = [], Node = spec with { Artifacts = [new("escape", "@run/../../escape")] }
            }
        ]), null));
        ExpectInvalid(() => ProcessWorkflowDomain.ValidatePlan(new(1, "process", [
            input.Nodes[1] with { Dependencies = [], Node = spec with { Kind = NodeOperationKind.Test, Cache = false } }
        ]), null));
        ExpectInvalid(() => ProcessWorkflowDomain.ValidatePlan(new(1, "process", [
            input.Nodes[1] with { Dependencies = [], Node = spec with { Cache = false, Inputs = [spec.Inputs[0]] } }
        ]), null));
        NodeExecutionSpec external = spec with
        {
            Kind = NodeOperationKind.ExternalTest,
            Cache = false,
            Artifacts = [new("report", "@run/report.json", ReportFormat: NodeTestReportFormat.Structured)]
        };
        _ = ProcessWorkflowDomain.ValidatePlan(new(1, "process", [
            input.Nodes[1] with { Dependencies = [], Node = external }
        ]), null);
        ExpectInvalid(() => ProcessWorkflowDomain.ValidatePlan(new(1, "process", [
            input.Nodes[1] with { Dependencies = [], Node = external with { Inputs = [spec.Inputs[0]] } }
        ]), null));
    }

    private static void RestorePoliciesAreManagerSpecific()
    {
        NodeExecutionSpec offline = new(".", Hash, NodeOperationKind.Restore);
        Check(NodePackageInvocations.Restore(NodeManagerFlavor.BundledNpm, offline)
            .SequenceEqual(["ci", "--ignore-scripts", "--offline"]), "npm restore arguments differ.");
        Check(NodePackageInvocations.Restore(NodeManagerFlavor.Pnpm, offline)
                .SequenceEqual(["install", "--frozen-lockfile", "--ignore-scripts", "--ignore-pnpmfile", "--offline"]),
            "pnpm restore arguments differ.");
        Check(NodePackageInvocations.Restore(NodeManagerFlavor.YarnClassic, offline)
                .SequenceEqual(["install", "--frozen-lockfile", "--non-interactive", "--ignore-scripts", "--offline"]),
            "Yarn Classic restore arguments differ.");
        Check(NodePackageInvocations.Restore(NodeManagerFlavor.YarnModern, offline)
            .SequenceEqual(["install", "--immutable", "--mode=skip-build"]), "Yarn Modern restore arguments differ.");
        ProcessStartInfo launch = new("node");
        NodePackageInvocations.Configure(launch, NodeManagerFlavor.YarnModern, offline, "cache", "session");
        Check(launch.Environment["YARN_ENABLE_NETWORK"] == "0" && launch.Environment["YARN_ENABLE_SCRIPTS"] == "0",
            "Yarn Modern requires network and lifecycle environment policy.");
    }

    private static async Task ReportsPreserveAttemptsAndRejectContradictionsAsync()
    {
        string file = Path.GetTempFileName();
        try
        {
            const string Playwright = /*lang=json,strict*/ """
                                      {"suites":[{"title":"root","suites":[{"title":"suite","specs":[{"title":"checks","file":"a.ts","line":2,
                                      "tests":[{"projectName":"desktop","results":[{"status":"failed","retry":0,"duration":250},
                                      {"status":"passed","retry":1,"duration":100}]}]}]}]}]}
                                      """;
            NodeTestEvidence result = JsonSerializer.Deserialize(
                await Normalize(Playwright, NodeTestReportFormat.PlaywrightJson),
                NodeWorkflowJson.Default.NodeTestEvidence)!;
            NodeTestCase[] tests = [.. result.Cases];
            Check(tests is
                  [
                  { Attempt: 1, Outcome: NodeTestOutcome.Failed, DurationSeconds: 0.25, Line: 2 },
                  { Attempt: 2, Outcome: NodeTestOutcome.Passed, DurationSeconds: 0.1 }
                  ] &&
                  tests[0].Id == tests[1].Id && result.SourceSha256 == Hash &&
                  NodeTestComparison.FailedCases(result).IsEmpty, "Retry evidence lost a prior failed attempt.");
            try
            {
                _ = await Normalize(
                    """<testsuite name="suite"><testcase name="bad"><failure/></testcase></testsuite>""",
                    NodeTestReportFormat.JUnit);
                throw new UnreachableException("Contradictory successful test evidence was accepted.");
            }
            catch (InvalidDataException)
            {
                // A failed final attempt cannot substantiate a successful test process.
            }

            NodeCoverageEvidence coverage = JsonSerializer.Deserialize(await Normalize(
                "SF:a.ts\nDA:5,0\nBRDA:5,0,1,-\nend_of_record\n",
                NodeTestReportFormat.Lcov), NodeWorkflowJson.Default.NodeCoverageEvidence)!;
            Check(coverage.Entries.Length == 2 && coverage.Entries[0] == new NodeCoverageEntry("a.ts", 5, 0) &&
                  coverage.Entries[1] == new NodeCoverageEntry("a.ts", 5, null, "0:1"),
                "LCOV zero and missing counts must differ.");

            NodeTestEvidence trx = JsonSerializer.Deserialize(await Normalize("""
                                                                              <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>
                                                                                <UnitTestResult testId="id-1" testName="works" outcome="Failed" duration="00:00:00.250">
                                                                                  <Output><ErrorInfo><Message>first attempt failed</Message><StackTrace>at Test.Run()</StackTrace></ErrorInfo></Output>
                                                                                  <ResultFiles><ResultFile path="logs/failure.txt" /><ResultFile path="../outside.txt" /><ResultFile path="C:\outside.txt" /></ResultFiles>
                                                                                </UnitTestResult>
                                                                                <UnitTestResult testId="id-1" testName="works" outcome="Passed" duration="00:00:00.100" />
                                                                              </Results><TestDefinitions><UnitTest id="id-1" name="works"><TestMethod className="Suite" name="works" /></UnitTest></TestDefinitions></TestRun>
                                                                              """, NodeTestReportFormat.Trx),
                NodeWorkflowJson.Default.NodeTestEvidence)!;
            Check(trx.Cases.Length == 2, "TRX did not preserve both test attempts.");
            NodeTestCase firstTrx = trx.Cases[0];
            NodeTestCase secondTrx = trx.Cases[1];
            Check(firstTrx is
            {
                Id: "id-1", Suite: "Suite", Outcome: NodeTestOutcome.Failed, Attempt: 1, DurationSeconds: 0.25
            } &&
                  firstTrx.Message == "first attempt failed\nat Test.Run()" &&
                  firstTrx.Attachments is { } attachments && attachments.SequenceEqual(["logs/failure.txt"]) &&
                  secondTrx is
                  { Id: "id-1", Suite: "Suite", Outcome: NodeTestOutcome.Passed, Attempt: 2, DurationSeconds: 0.1 },
                "TRX retry, error detail, duration, or safe attachment evidence was not preserved.");

            NodeCoverageEvidence cobertura = JsonSerializer.Deserialize(await Normalize("""
                <coverage><packages><package><classes>
                  <class filename="src/Outer.cs"><classes><class filename="src/Inner.cs">
                    <methods><method><lines><line number="8" hits="0" /></lines></method></methods>
                    <lines><line number="8" hits="0" /></lines>
                  </class></classes></class>
                  <class filename="src/MethodOnly.cs"><methods><method><lines><line number="13" hits="2" /></lines></method></methods></class>
                </classes></package></packages></coverage>
                """, NodeTestReportFormat.Cobertura), NodeWorkflowJson.Default.NodeCoverageEvidence)!;
            NodeCoverageEvidence openCover = JsonSerializer.Deserialize(await Normalize("""
                <CoverageSession><Modules>
                  <Module><Files><File uid="1" fullPath="src/B.cs" /></Files><Classes><Class><Methods><Method>
                    <SequencePoints><SequencePoint vc="3" sl="9" fileid="1" /></SequencePoints>
                    <BranchPoints><BranchPoint vc="1" sl="9" fileid="1" offset="12" path="0" /></BranchPoints>
                  </Method></Methods></Class></Classes></Module>
                  <Module><Files><File uid="1" fullPath="src/C.cs" /></Files><Classes><Class><Methods><Method>
                    <SequencePoints><SequencePoint vc="0" sl="2" fileid="1" /></SequencePoints>
                  </Method></Methods></Class></Classes></Module>
                </Modules></CoverageSession>
                """, NodeTestReportFormat.OpenCover), NodeWorkflowJson.Default.NodeCoverageEvidence)!;
            Check(cobertura.Entries is
                  [
                  { Source: "src/Inner.cs", Line: 8, Hits: 0 }, { Source: "src/MethodOnly.cs", Line: 13, Hits: 2 }
                  ] &&
                  openCover.Entries is
                  [
                  { Source: "src/B.cs", Line: 9, Hits: 3 },
                  { Source: "src/B.cs", Line: 9, Hits: 1, Branch: "12:0" },
                  { Source: "src/C.cs", Line: 2, Hits: 0 }
                  ],
                "Cobertura or OpenCover line and branch evidence was not normalized.");
        }
        finally
        {
            File.Delete(file);
        }

        async Task<byte[]> Normalize(string contents, NodeTestReportFormat format)
        {
            await File.WriteAllTextAsync(file, contents);
            return await NodeTestNormalization.NormalizeAsync(file, format, Hash, true, CancellationToken.None);
        }
    }

    private static void ExpectInvalid(Action action)
    {
        try
        {
            action();
            throw new UnreachableException("Invalid graph was accepted.");
        }
        catch (InvalidDataException)
        {
            // Expected from typed graph validation.
        }
    }

    private static void Check(bool valid, string message)
    {
        if (!valid)
        {
            throw new UnreachableException(message);
        }
    }
}