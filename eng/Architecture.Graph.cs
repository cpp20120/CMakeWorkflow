using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

// Runs on evaluated production project snapshots, not the permission list or compiled metadata.
// Return diagnostics as data so negative fixtures can exercise exactly the same implementation.
public sealed class ValidateArchitectureGraph : Task
{
    [Required] public ITaskItem[] Entries { get; set; }
    [Required] public ITaskItem[] ExpectedProjects { get; set; }
    [Output] public ITaskItem[] Violations { get; set; }

    public override bool Execute()
    {
        var pathComparer = Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var projects = new Dictionary<string, string>(pathComparer);
        var graph = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var violations = new List<ITaskItem>();
        var friends = new List<KeyValuePair<string, string>>();
        Action<string, string> report = (code, message) =>
        {
            var item = new TaskItem(message);
            item.SetMetadata("Code", code);
            violations.Add(item);
        };

        foreach (var entry in Entries.Where(e => e.GetMetadata("Kind") == "Project"))
        {
            string path = Path.GetFullPath(entry.ItemSpec);
            string name = Path.GetFileNameWithoutExtension(path);
            if (projects.ContainsKey(path) || graph.ContainsKey(name))
            {
                report("CMWFARCH004", "Duplicate architecture project: " + path);
                continue;
            }
            projects.Add(path, name);
            graph.Add(name, new HashSet<string>(StringComparer.Ordinal));
        }
        var expected = new HashSet<string>(ExpectedProjects.Select(e => Path.GetFullPath(e.ItemSpec)), pathComparer);
        foreach (string missing in expected.Where(p => !projects.ContainsKey(p)))
            report("CMWFARCH004", "Missing architecture project snapshot: " + missing);
        foreach (string extra in projects.Keys.Where(p => !expected.Contains(p)))
            report("CMWFARCH004", "Unexpected architecture project snapshot: " + extra);

        foreach (var entry in Entries.Where(e => e.GetMetadata("Kind") != "Project"))
        {
            string from;
            string source = entry.GetMetadata("SourceProject");
            if (string.IsNullOrEmpty(source) || !projects.TryGetValue(Path.GetFullPath(source), out from))
            {
                report("CMWFARCH004", "Missing architecture edge owner: " + source);
                continue;
            }
            if (entry.GetMetadata("Kind") == "Friend")
            {
                friends.Add(new KeyValuePair<string, string>(from, entry.ItemSpec));
                continue;
            }
            string to;
            if (entry.GetMetadata("Kind") != "Reference" || !projects.TryGetValue(Path.GetFullPath(entry.ItemSpec), out to))
            {
                report("CMWFARCH004", "Unregistered graph endpoint: " + from + " -> " + entry.ItemSpec);
                continue;
            }
            graph[from].Add(to);
        }

        // A dropped output record must not turn a forbidden path into a false pass.
        foreach (var entry in Entries.Where(e => e.GetMetadata("Kind") == "Project"))
        {
            string path = Path.GetFullPath(entry.ItemSpec);
            foreach (string kind in new[] { "Reference", "Friend" })
            {
                string count = entry.GetMetadata(kind + "Count");
                if (string.IsNullOrEmpty(count)) continue; // Synthetic fixture entries.
                int actual = Entries.Count(e => e.GetMetadata("Kind") == kind &&
                    !string.IsNullOrEmpty(e.GetMetadata("SourceProject")) &&
                    pathComparer.Equals(Path.GetFullPath(e.GetMetadata("SourceProject")), path));
                int declared;
                if (!int.TryParse(count, out declared) || declared != actual)
                    report("CMWFARCH004", "Incomplete " + kind + " snapshot: " + path);
            }
        }

        // BFS from every root yields both the transitive closure and a concrete shortest witness.
        var closures = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (string root in graph.Keys.OrderBy(n => n, StringComparer.Ordinal))
        {
            var paths = new Dictionary<string, string>(StringComparer.Ordinal);
            var pending = new Queue<string>();
            pending.Enqueue(root);
            while (pending.Count != 0)
            {
                string from = pending.Dequeue();
                string prefix = from == root ? root : paths[from];
                foreach (string to in graph[from].OrderBy(n => n, StringComparer.Ordinal))
                {
                    if (paths.ContainsKey(to)) continue;
                    paths.Add(to, prefix + " -> " + to);
                    if (to != root) pending.Enqueue(to);
                }
            }
            if (paths.ContainsKey(root))
                report("CMWFARCH005", "Architecture cycle: " + paths[root]);
            closures.Add(root, paths);
        }

        // Independent, semantic boundaries. The direct permission table alone would permit an
        // accidental transitively forbidden dependency after a separately approved edge change.
        Action<string, string[]> forbid = (root, forbidden) =>
        {
            Dictionary<string, string> paths;
            if (!closures.TryGetValue(root, out paths)) return;
            foreach (string target in forbidden.Distinct(StringComparer.Ordinal))
                if (paths.ContainsKey(target))
                    report("CMWFARCH006", "Forbidden architecture path: " + paths[target]);
        };
        string[] runtime = Names("CMake", "Host", "Hosting", "Developer", "Workspace.Administration",
            "Operations.Persistence", "Profiling", "Campaigns");
        string[] nonRuntime = Names("CMake.ProjectModel", "CMake.Authoring", "CMake.SourceTools");
        foreach (string module in nonRuntime)
            forbid(module, runtime);
        forbid("CMakeWorkflow.Developer", Names("CMake", "Host", "Hosting", "Workspace.Administration",
            "Operations.Persistence", "Storage.Documents", "Pipelines.Persistence", "History", "Campaigns",
            "Campaigns.Evidence", "Profiling", "Sources"));
        forbid("CMakeWorkflow.Hosting", Names("Developer", "Workspace.Administration"));
        forbid("CMakeWorkflow.Workspace.Administration", Names("Host", "Hosting", "Developer"));
        forbid("CMakeWorkflow.Operations.Persistence", Names("Host", "Hosting", "Developer",
            "Workspace.Administration", "Profiling", "Campaigns"));
        forbid("CMakeWorkflow.History", runtime);
        forbid("CMakeWorkflow.Storage.Documents", runtime.Concat(nonRuntime).Concat(Names("Pipelines", "Pipelines.Persistence")).ToArray());
        forbid("CMakeWorkflow.Execution.Persistence", runtime.Concat(nonRuntime).Concat(Names("Storage.Documents", "History", "Campaigns.Evidence")).ToArray());
        foreach (string root in new[] { "CMakeWorkflow.Contracts", "CMakeWorkflow.Execution.Evidence", "CMakeWorkflow.Core",
            "CMakeWorkflow.Client", "CMakeWorkflow.Scripting", "CMakeWorkflow.Pipelines.Definition", "CMakeWorkflow.Pipelines" })
        {
            string[] allowed = root == "CMakeWorkflow.Execution.Evidence" || root == "CMakeWorkflow.Client" ? Names("Contracts") :
                root == "CMakeWorkflow.Core" ? Names("Contracts", "Execution.Evidence") :
                root == "CMakeWorkflow.Scripting" ? Names("Client", "Contracts") :
                root == "CMakeWorkflow.Pipelines" ? Names("Pipelines.Definition") : new string[0];
            forbid(root, graph.Keys.Where(n => !allowed.Contains(n, StringComparer.Ordinal)).ToArray());
        }
        forbid("CMakeWorkflow.Framework", graph.Keys.Where(n => n != "CMakeWorkflow.PluginSdk").ToArray());
        forbid("CMakeWorkflow.PluginSdk", graph.Keys.ToArray());
        forbid("CMakeWorkflow.Framework.ServiceBroker", graph.Keys.ToArray());
        forbid("CMakeWorkflow.Framework.Mef", graph.Keys.ToArray());
        string[] nodeProviders = Names("Node.ProjectModel", "Node.Tooling");
        foreach (string module in graph.Keys.Where(n => n != "CMakeWorkflow" && n != "CMakeWorkflow.Hosting" && n != "CMakeWorkflow.Host" &&
            !nodeProviders.Contains(n, StringComparer.Ordinal)))
            forbid(module, nodeProviders);
        foreach (string module in nodeProviders)
            forbid(module, runtime.Concat(nonRuntime).Concat(Names("Execution.Persistence", "History",
                "Storage.Documents", "Pipelines.Persistence")).ToArray());
        forbid("CMakeWorkflow.Node.ProjectModel", Names("Tooling", "Node.Tooling"));
        Dictionary<string, string> nodeToolingPaths;
        if (closures.TryGetValue("CMakeWorkflow.Node.Tooling", out nodeToolingPaths) &&
            !nodeToolingPaths.ContainsKey("CMakeWorkflow.Tooling"))
            report("CMWFARCH006", "Node.js tooling must consume shared CMakeWorkflow.Tooling provisioning contracts.");

        string[] dotNetProviders = Names("DotNet.ProjectModel", "DotNet.Tooling", "DotNet.MSBuildWorker");
        foreach (string module in graph.Keys.Where(n => n != "CMakeWorkflow" && n != "CMakeWorkflow.Hosting" &&
            n != "CMakeWorkflow.Host" && !dotNetProviders.Contains(n, StringComparer.Ordinal)))
            forbid(module, dotNetProviders);
        foreach (string module in dotNetProviders)
            forbid(module, runtime.Concat(nonRuntime).Concat(Names("Execution.Persistence", "History",
                "Storage.Documents", "Pipelines.Persistence", "Node.ProjectModel", "Node.Tooling")).ToArray());
        forbid("CMakeWorkflow.DotNet.ProjectModel", Names("Tooling", "DotNet.Tooling"));
        forbid("CMakeWorkflow.DotNet.MSBuildWorker", Names("Ecosystems", "DotNet.ProjectModel", "DotNet.Tooling", "Tooling"));
        if (closures.TryGetValue("CMakeWorkflow.DotNet.Tooling", out var dotNetToolingPaths) &&
            !dotNetToolingPaths.ContainsKey("CMakeWorkflow.Tooling"))
            report("CMWFARCH006", ".NET tooling must consume shared CMakeWorkflow.Tooling provisioning contracts.");

        foreach (string module in graph.Keys.Where(n => n.StartsWith("Capnp.Managed", StringComparison.Ordinal)))
            forbid(module, graph.Keys.Where(n => n.StartsWith("CMakeWorkflow", StringComparison.Ordinal)).ToArray());
        foreach (string module in graph.Keys.Where(n => n != "CMakeWorkflow"))
            forbid(module, new[] { "CMakeWorkflow" });

        // A production friend must actually consume its owner. Tests/benchmarks are outside
        // this graph, so their existing grants are intentionally not classified by reachability.
        foreach (var friend in friends)
        {
            Dictionary<string, string> paths;
            if (closures.TryGetValue(friend.Value, out paths) && !paths.ContainsKey(friend.Key))
                report("CMWFARCH007", "Friend grant without dependency: " + friend.Key + " -> " + friend.Value);
            if (friend.Key == "CMakeWorkflow.CMake.SourceTools" &&
                friend.Value != "CMakeWorkflow.CMake" && friend.Value != "CMakeWorkflow.Developer")
                report("CMWFARCH007", "Unapproved SourceTools friend: " + friend.Value);
        }

        Violations = violations.ToArray();
        return true;
    }

    private static string[] Names(params string[] names)
    {
        return names.Select(n => "CMakeWorkflow." + n).ToArray();
    }
}
