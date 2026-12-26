using System.Xml.Linq;
using CMakeWorkflow.Host.Workflows;

namespace CMakeWorkflow.Host.Tests.Transport;

internal static class HostServiceDeploymentTests
{
    private static readonly string[] InstallOperations = ["show --property=LoadState --value cmakeworkflow.service", "daemon-reload", "enable --now cmakeworkflow.service"];
    private static readonly string[] UpgradeOperations = ["show --property=FragmentPath --value cmakeworkflow.service", "stop cmakeworkflow.service", "daemon-reload", "enable --now cmakeworkflow.service"];
    private static readonly string[] UninstallOperations = ["show --property=FragmentPath --value cmakeworkflow.service", "stop cmakeworkflow.service", "disable cmakeworkflow.service", "daemon-reload"];

    internal static async Task RunAsync()
    {
        VerifyDefinitions();
        await VerifyRegistrationLifecycleAsync();
        await RejectAsync(() => HostCommand.ExecuteAsync(["service", "uninstall"], CancellationToken.None));
        await RejectAsync(() => HostCommand.ExecuteAsync(["service", "install", "--password", "secret"], CancellationToken.None));
        await RejectAsync(() => HostCommand.ExecuteAsync(["serve", "--stdio", "--cpu-budget", "4"], CancellationToken.None));
        Console.WriteLine("PASS P10 service deployment definitions, ownership, explicit administration and upgrade lifecycle");
    }

    private static void VerifyDefinitions()
    {
        HostServiceDefinition unix = new("/home/build user/100% $sdk/CMakeWorkflow", "/Users/build/.cmw/rpc.sock", new HostResourceOptions(4, 2, 8));
        string unit = unix.RenderSystemd();
        Check(unit.Contains("ExecStart=\"/home/build user/100%% $$sdk/CMakeWorkflow\"", StringComparison.Ordinal) &&
              unit.Contains("\"%t/cmw/rpc.sock\"", StringComparison.Ordinal) &&
              unit.Contains("\"--cpu-budget\" \"4\"", StringComparison.Ordinal) &&
              unit.Contains("RuntimeDirectoryMode=0700", StringComparison.Ordinal) &&
              unit.Contains("TimeoutStopSec=infinity", StringComparison.Ordinal) &&
              unit.Contains("Restart=no", StringComparison.Ordinal), "systemd escaping or drain policy changed");
        XDocument plist = XDocument.Parse(unix.RenderLaunchd());
        XElement dict = plist.Root!.Element("dict")!;
        XElement arguments = dict.Elements("key").Single(key => key.Value == "ProgramArguments").ElementsAfterSelf().First();
        Check(arguments.Elements("string").Select(e => e.Value).SequenceEqual(new[] { unix.Executable }.Concat(unix.Arguments(unix.Endpoint))) &&
              dict.Elements("key").Single(key => key.Value == "KeepAlive").ElementsAfterSelf().First().Name == "false" &&
              plist.Nodes().OfType<XComment>().Single().Value == HostServiceDefinition.Ownership,
            "LaunchAgent changed tokenization, ownership, or restart policy");
        HostServiceDefinition windows = new(@"C:\Tools with spaces\CMakeWorkflow.exe", HostServiceDefinition.WindowsEndpoint, new(4, 2, 8));
        string command = windows.RenderWindowsCommand();
        Check(command.StartsWith("\"C:\\Tools with spaces\\CMakeWorkflow.exe\" \"host\" \"serve\"", StringComparison.Ordinal) &&
              command.Contains("\"" + HostServiceDefinition.WindowsEndpoint + "\"", StringComparison.Ordinal) &&
              HostServiceDefinition.QuoteWindows("C:\\a\\") == "\"C:\\a\\\\\"", "SCM command line quoting changed");
        WindowsHostServiceManager.ValidateAccount(@"BUILD\cmwf-user");
        foreach (string account in new[] { "LocalSystem", "NT AUTHORITY\\SYSTEM", "NT SERVICE\\x", "NetworkService", "" })
        {
            try
            {
                WindowsHostServiceManager.ValidateAccount(account);
                throw new InvalidOperationException("Privileged or ambiguous account accepted.");
            }
            catch (ArgumentException)
            {
                // Required refusal when no dedicated build identity was supplied.
            }
        }
    }

    private static async Task VerifyRegistrationLifecycleAsync()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("service-deployment-");
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        CancellationToken ct = deadline.Token;
        string path = Path.Combine(temp.FullName, HostServiceDefinition.UnitName);
        HostServiceLayout layout = new(HostServicePlatform.Systemd, "/run/user/1000/cmw/rpc.sock", path);
        HostServiceDefinition first = new("/opt/cmw/v1/CMakeWorkflow", layout.Endpoint, new(4, 2, 8));
        HostServiceDefinition next = first with { Executable = "/opt/cmw/v2/CMakeWorkflow" };
        List<string> operations = [];
        bool wrongRegistration = false;
        UnixHostServiceManager manager = new(layout, (args, token) =>
        {
            token.ThrowIfCancellationRequested();
            operations.Add(string.Join(' ', args));
            return Task.FromResult(args switch
            {
                ["show", "--property=LoadState", ..] => new HostServiceProcessResult(0, "not-found\n", ""),
                ["show", "--property=FragmentPath", ..] => new(0, wrongRegistration ? "/other/service\n" : path + "\n", ""),
                _ => new(0, "", "")
            });
        });
        try
        {
            await File.WriteAllTextAsync(path, "unrelated service", ct);
            await RefuseMutationAsync(() => manager.ExecuteAsync("install", first, ct));
            await RefuseMutationAsync(() => manager.ExecuteAsync("uninstall", null, ct));
            Check(operations.Count == 0 && await File.ReadAllTextAsync(path, ct) == "unrelated service", "unowned service mutated");
            File.Delete(path);
            await manager.ExecuteAsync("install", first, ct);
            Check(operations.SequenceEqual(InstallOperations) &&
                  await File.ReadAllTextAsync(path, ct) == first.RenderSystemd(), "install registration order or content changed");
            operations.Clear();
            wrongRegistration = true;
            await RefuseMutationAsync(() => manager.ExecuteAsync("upgrade", next, ct));
            Check(operations.Count == 1 && await File.ReadAllTextAsync(path, ct) == first.RenderSystemd(), "unexpected loaded service was altered");
            wrongRegistration = false;
            operations.Clear();
            await manager.ExecuteAsync("upgrade", next, ct);
            Check(operations.SequenceEqual(UpgradeOperations) &&
                  await File.ReadAllTextAsync(path, ct) == next.RenderSystemd() &&
                  await File.ReadAllTextAsync(Directory.GetFiles(temp.FullName, "*.previous-*").Single(), ct) == first.RenderSystemd(),
                "upgrade did not stop, retain old definition and activate new executable");
            operations.Clear();
            await manager.ExecuteAsync("uninstall", null, ct);
            Check(operations.SequenceEqual(UninstallOperations) &&
                  !File.Exists(path) && Directory.GetFiles(temp.FullName, "*.previous-*").Length == 1,
                "uninstall deleted more than its managed registration or used incorrect order");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static async Task RejectAsync(Func<Task<int>> action)
    {
        try
        {
            _ = await action();
        }
        catch (ArgumentException)
        {
            return;
        }

        throw new InvalidOperationException("Invalid or unapproved service command succeeded.");
    }

    private static async Task RefuseMutationAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (InvalidOperationException)
        {
            return;
        }

        throw new InvalidOperationException("Unowned service mutation succeeded.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
