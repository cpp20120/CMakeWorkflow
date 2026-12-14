using System.Text.Json.Nodes;
using System.Globalization;
using System.Runtime.InteropServices;
using CMakeWorkflow.IntegrationTests.Support;
using static CMakeWorkflow.IntegrationTests.Support.TestHarness;

namespace CMakeWorkflow.IntegrationTests.Execution;

internal static class NodeWorkspaceTests
{
    internal static void Run(bool live)
    {
        using TempTree temp = new();
        string root = temp.Path;
        if (OperatingSystem.IsMacOS() &&
            (root.StartsWith("/var/", StringComparison.Ordinal) || root.StartsWith("/tmp/", StringComparison.Ordinal)))
        {
            root = "/private" + root;
        }

        string catalog = Path.Combine(root, "authority");
        string tools = Path.Combine(root, "tools");
        string fixture = Path.Combine(Root, "tests", "fixtures", "node-ecosystems");
        string mixed = Path.Combine(fixture, "mixed");
        string standalone = Path.Combine(fixture, "standalone");
        string monorepo = Path.Combine(fixture, "monorepo");
        string owner = Guid.NewGuid().ToString("D");
        string tenant = Guid.NewGuid().ToString("D");
        Dictionary<string, string> environment = new(StringComparer.Ordinal)
        {
            ["CMAKEWORKFLOW_TOOL_STORE"] = tools,
            ["CMAKEWORKFLOW_WORKSPACE_CATALOG"] = catalog
        };

        JsonObject created = Invoke([
            "workspace", "create", "mixed-node-cmake", "--tenant", tenant, "--owner", owner,
            "--operation", Guid.NewGuid().ToString("D")
        ]);
        string id = S(created["workspace"]?["id"]);
        JsonArray projects = Invoke(["workspace", "projects", id, mixed, "--json"])["projects"]!.AsArray();
        Check(projects.Count == 2 && projects.All(item => S(item?["id"]?["workspace"]) == id) &&
              projects.Select(item => S(item?["id"]?["ecosystem"]?["value"])).SequenceEqual(["nodejs", "cmake"]),
            "Mixed source discovery must use one authoritative Workspace ID.");
        JsonObject inspection = Invoke(["workspace", "projects", id, standalone, "node", "--json"]);
        JsonNode package = inspection["packages"]!.AsArray().Single()!;
        Check(S(package["manifest"]?["name"]) == "cmwf-node-standalone" &&
              package["manifest"]?["scripts"]?.AsArray().Count == 2 &&
              inspection["typeScript"]?.AsArray().Count == 3 && package["lockfiles"]?.AsArray().Count == 1,
            "CLI must return standalone typed scripts, lock provenance and TypeScript metadata.");

        string build = Path.Combine(root, "native-build");
        Configure(Path.Combine(mixed, "native"), build);
        _ = Command("cmake", ["--build", build]);
        JsonObject context = Inspect(build);
        Check(context.ToJsonString().Contains("p12_mixed", StringComparison.Ordinal),
            "Mixed Workspace must keep the existing CMake inspection entry point.");
        JsonObject cmake = Invoke(["tooling", "plan", "--profile", "native", "--tool-policy", "ManagedOnly", "--json"]);
        Check(cmake["tools"]!.AsArray().Any(item => S(item?["id"]) == "cmake"),
            "Shared CMake provisioning remains available.");
        JsonObject node = Plan(standalone, ".");
        Check(S(node["runtime"]?["distribution"]?["version"]) == "24.13.0" &&
              S(node["packageManager"]?["flavor"]) == "BundledNpm" &&
              !node["offlineAvailable"]!.GetValue<bool>() && !Directory.Exists(tools),
            "CMake and Node.js independently plan in the same store without installation.");
        Pass("Mixed Workspace authority, CMake inspection, and standalone Node.js planning");
        if (!live)
        {
            return;
        }

        string bundled = Install(standalone, ".", node, "11.6.2");
        if (OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            VerifyManagedCMake(root, tools, environment);
        }

        string binding = Guid.NewGuid().ToString("D");
        string domain = Guid.NewGuid().ToString("D");
        string revision = created["workspace"]!["revision"]!.GetValue<long>().ToString(CultureInfo.InvariantCulture);
        _ = Invoke([
            "workspace", "storage", "register", id, revision, binding, domain, "ManagedTooling", tools,
            "managed-tool-lock-v1",
            "Provenance", tenant, owner, "Dedicated", Guid.NewGuid().ToString("D"), "--offline"
        ]);

        // Prove the registered binding takes precedence over the process's default tool store.
        environment["CMAKEWORKFLOW_TOOL_STORE"] = Path.Combine(root, "unbound-default");
        JsonObject mixedPlan = Plan(mixed, "extension", bundled);
        Check(mixedPlan["offlineAvailable"]!.GetValue<bool>() && S(mixedPlan["selectionSha256"]) == bundled,
            "Mixed VS Code extension must reuse the previously installed Workspace toolchain.");
        JsonObject repeated = Invoke([
            "tooling", "node", "setup", id, mixed, "extension", "--yes", "--selection-sha", bundled, "--json"
        ]);
        Check(S(repeated["lockSha256"]) == bundled &&
              Directory.GetDirectories(Path.Combine(tools, "toolchains", "node", "24.13.0"), "*",
                      SearchOption.AllDirectories)
                  .Count(path =>
                      Path.GetFileName(path).Length == 64 && Path.GetFileName(path).All(char.IsAsciiHexDigitLower)) ==
              1,
            "Repeated provisioning must reuse the runtime installation.");
        _ = Install(monorepo, "npm", Plan(monorepo, "npm"), "11.8.0");
        _ = Install(monorepo, "pnpm", Plan(monorepo, "pnpm"), "10.28.2");
        _ = Install(monorepo, "yarn", Plan(monorepo, "yarn"), "4.12.0");
        string classic = Path.Combine(root, "classic");
        _ = Write(Path.Combine(classic, "package.json"),
                                 /*lang=json,strict*/
                                 """{"name":"classic-fixture","packageManager":"yarn@1.22.22","engines":{"node":"24.x"}}""");
        _ = Write(Path.Combine(classic, "yarn.lock"), "# yarn lockfile v1\n");
        _ = Install(classic, ".", Plan(classic, "."), "1.22.22");

        JsonObject graph = Invoke([
            "workspace", "graph", "inspect", id, "--offline", "--max-read-bytes", "2147483648", "--json"
        ]);
        JsonArray resources = graph["graph"]!["resources"]!.AsArray();
        Check(resources.Any(item => S(item?["nativeId"]) == bundled) &&
              Directory.GetFiles(Path.Combine(tools, "manifests"), "*.ecosystem.capnp").Length == 5 &&
              !Directory.Exists(environment["CMAKEWORKFLOW_TOOL_STORE"]),
            "Workspace reference graph owns all tool locks in the bound store.");
        Pass(
            "Live Node.js, bundled npm, independent npm, pnpm, Yarn Classic, Yarn Modern, offline locks and Workspace storage");

        JsonObject Invoke(string[] args, int timeout = 90) =>
            J(Command(Cli, args, timeoutSeconds: timeout, environment: environment).StandardOutput);

        JsonObject Plan(string path, string project, string? approvedLock = null)
        {
            string[] lockOptions = approvedLock is null ? [] : ["--lock", approvedLock];
            return Invoke(["tooling", "node", "plan", id, path, project, .. lockOptions, "--json"]);
        }

        string Install(string path, string project, JsonObject plan, string expected)
        {
            string sha = S(plan["selectionSha256"]);
            Check(sha.Length == 64, "A reviewed catalog selection is required.");
            JsonObject installed =
                Invoke(["tooling", "node", "setup", id, path, project, "--yes", "--selection-sha", sha, "--json"], 700);
            JsonObject verified = Invoke(["tooling", "node", "verify", id, "--lock", sha, "--offline", "--json"]);
            Check(S(installed["lockSha256"]) == sha && S(verified["lockSha256"]) == sha &&
                  S(verified["packageManager"]?["version"]) == expected &&
                  Path.IsPathFullyQualified(S(verified["environment"]?["runtimeExecutable"])) &&
                  File.Exists(S(verified["environment"]?["packageManagerEntryPoint"])),
                $"The published lock must verify the exact runtime and package manager {expected}.");
            return sha;
        }
    }

    private static void VerifyManagedCMake(string root, string store, Dictionary<string, string> environment)
    {
        string planPath = Path.Combine(root, "cmake-ninja.capnp");
        string[] options =
            ["--profile", "cmake-ninja", "--tool-policy", "ManagedOnly", "--binary-plan", planPath, "--json"];
        CommandResult reviewed = Command(Cli, ["tooling", "plan", .. options], environment: environment);
        const string Prefix = "Binary plan approval: ";
        string approval =
            reviewed.StandardError.Split('\n').Single(line => line.StartsWith(Prefix, StringComparison.Ordinal))[
                Prefix.Length..].Trim();
        _ = Command(Cli, ["tooling", "setup", .. options, "--yes", "--plan-sha", approval], timeoutSeconds: 700,
            environment: environment);
        JsonObject installed = J(Command(Cli,
            ["tooling", "plan", "--profile", "cmake-ninja", "--tool-policy", "ManagedOnly", "--json"],
            environment: environment).StandardOutput);
        Check(
            installed["ready"]!.GetValue<bool>() && installed["tools"]!.AsArray().All(tool =>
                S(tool?["command"]).StartsWith(Path.Combine(store, "toolchains"), StringComparison.Ordinal)),
            "CMake and Ninja must independently provision through the same shared managed store.");
        Pass("Live managed CMake and Ninja in the Node.js Workspace tool store");
    }
}