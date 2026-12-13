using System.Runtime.Loader;
using CMakeWorkflow.DotNet.MSBuildWorker;

return WorkerMain.Run(args);

internal static class WorkerMain
{
    internal static int Run(string[] args)
    {
        if (args.Length == 4 && args[0] == "--msbuild-bin" && args[2] == "--binlog")
        {
            string binlogMsbuild = Path.GetFullPath(args[1]);
            RegisterMsBuildResolver(binlogMsbuild);
            return BinlogWorker.Run(args[3], Console.Out, Console.Error);
        }

        if (args.Length != 4 || args[0] != "--msbuild-bin" || args[2] != "--request-file")
        {
            Console.Error.WriteLine("Expected --msbuild-bin <admitted SDK MSBuild directory> --request-file <request>.");
            return 64;
        }

        string msbuildBin = Path.GetFullPath(args[1]);
        if (!Directory.Exists(msbuildBin) || !File.Exists(Path.Combine(msbuildBin, "Microsoft.Build.dll")))
        {
            Console.Error.WriteLine("The admitted SDK MSBuild directory is unavailable.");
            return 65;
        }

        RegisterMsBuildResolver(msbuildBin);

        return WorkerRuntime.Run(args[3], msbuildBin, Console.Out, Console.Error);
    }

    private static void RegisterMsBuildResolver(string msbuildBin)
    {
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            if (name.Name is not { Length: > 0 } simpleName || !string.Equals(simpleName, Path.GetFileName(simpleName), StringComparison.Ordinal) ||
                simpleName.Contains('/') || simpleName.Contains('\\') || simpleName.Contains(':'))
            {
                return null;
            }

            string candidate = Path.Combine(msbuildBin, simpleName + ".dll");
            return File.Exists(candidate) && (File.GetAttributes(candidate) & FileAttributes.ReparsePoint) == 0
                ? AssemblyLoadContext.Default.LoadFromAssemblyPath(candidate) : null;
        };
    }
}
