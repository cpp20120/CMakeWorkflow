using System.Runtime.Loader;
using CMakeWorkflow.DotNet.MSBuildWorker;

return WorkerMain.Run(args);

internal static class WorkerMain
{
    internal static int Run(string[] args)
    {
        if (args is ["--eventpipe", string trace])
        {
            return EventPipeWorker.Run(trace, Console.Out, Console.Error);
        }

        if (args is not ["--msbuild-bin", string sdkDirectory, string mode, string input] ||
            mode is not ("--request-file" or "--binlog" or "--binlog-metadata"))
        {
            Console.Error.WriteLine(
                "Expected --msbuild-bin <admitted SDK MSBuild directory> and --request-file, --binlog or --binlog-metadata. Alternatively use --eventpipe <trace>.");
            return 64;
        }

        string msbuildBin = Path.GetFullPath(sdkDirectory);
        if (!Directory.Exists(msbuildBin) || !File.Exists(Path.Combine(msbuildBin, "Microsoft.Build.dll")))
        {
            Console.Error.WriteLine("The admitted SDK MSBuild directory is unavailable.");
            return 65;
        }

        RegisterMsBuildResolver(msbuildBin);

        return mode == "--request-file"
            ? WorkerRuntime.Run(input, msbuildBin, Console.Out, Console.Error)
            : BinlogWorker.Run(input, mode == "--binlog", Console.Out, Console.Error);
    }

    private static void RegisterMsBuildResolver(string msbuildBin)
    {
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            if (name.Name is not { Length: > 0 } simpleName ||
                !string.Equals(simpleName, Path.GetFileName(simpleName), StringComparison.Ordinal) ||
                simpleName.AsSpan().ContainsAny('/', '\\', ':'))
            {
                return null;
            }

            string candidate = Path.Combine(msbuildBin, simpleName + ".dll");
            return File.Exists(candidate) && (File.GetAttributes(candidate) & FileAttributes.ReparsePoint) == 0
                ? AssemblyLoadContext.Default.LoadFromAssemblyPath(candidate)
                : null;
        };
    }
}