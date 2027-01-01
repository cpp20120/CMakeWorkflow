using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

// Run from src/ComposeWorker. Only provision a fresh, trusted, inactive publish tree.
try
{
    Install(args);
    return 0;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
    or InvalidOperationException or System.ComponentModel.Win32Exception or FormatException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static void Install(string[] arguments)
{
    Dictionary<string, string> options = new(StringComparer.Ordinal);
    for (int i = 0; i < arguments.Length; i += 2)
    {
        if (arguments[i] is not ("--publish" or "--goos" or "--goarch" or "--binary" or "--sha256")
            || i + 1 >= arguments.Length || string.IsNullOrWhiteSpace(arguments[i + 1])
            || !options.TryAdd(arguments[i], arguments[i + 1]))
        {
            throw new ArgumentException("Expected unique named options with values.");
        }
    }

    string target = options.GetValueOrDefault("--goos") ??
        (OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "darwin" :
            OperatingSystem.IsLinux() ? "linux" : "");
    string arch = options.GetValueOrDefault("--goarch") ?? (RuntimeInformation.ProcessArchitecture == Architecture.X64
        ? "amd64" : RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "");
    if (!options.TryGetValue("--publish", out string? root) || target is not ("linux" or "windows" or "darwin")
        || arch is not ("amd64" or "arm64"))
    {
        throw new ArgumentException("Supply --publish and a supported target.");
    }
    string suffix = target == "windows" ? ".exe" : "";
    CheckFile(Path.Combine(root, "CMakeWorkflow" + suffix));
    string name = "cmwf-compose-v2" + suffix;
    string destination = Path.Combine(root, name);
    if (File.Exists(destination) || File.Exists(destination + ".sha256"))
    {
        throw new IOException("Worker or digest already exists.");
    }

    string staging = Path.Combine(root, ".compose-stage-" + Guid.NewGuid().ToString("N"));
    _ = Directory.CreateDirectory(staging);
    try
    {
        string file = Path.Combine(staging, name);
        if (options.TryGetValue("--binary", out string? source))
        {
            if (!options.TryGetValue("--sha256", out string? expected) || expected.Length != 64)
            {
                throw new ArgumentException("Supply a trusted --sha256 for the prebuilt worker.");
            }
            CheckFile(source);
            File.Copy(source, file);
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expected), Hash(file)))
            {
                throw new IOException("Worker digest mismatch.");
            }
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
        }
        else
        {
            if (options.ContainsKey("--sha256"))
            {
                throw new ArgumentException("--sha256 requires --binary.");
            }
            ProcessStartInfo start = new("go")
            {
                UseShellExecute = false,
                ArgumentList = { "build", "-mod=readonly", "-trimpath", "-o", file, "." },
                Environment = { ["GOOS"] = target, ["GOARCH"] = arch, ["CGO_ENABLED"] = "0",
                    ["GOWORK"] = "off", ["GOFLAGS"] = "" }
            };
            using Process process = Process.Start(start) ?? throw new IOException("Could not start go.");
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                throw new IOException($"Worker build failed ({process.ExitCode}).");
            }
        }

        string digest = Convert.ToHexStringLower(Hash(file)) + "\n";
        File.WriteAllText(file + ".sha256", digest);
        // No overwrite. Incomplete pairs fail Host validation.
        File.Move(file, destination);
        File.Move(file + ".sha256", destination + ".sha256");
        Console.Write(digest);
    }
    finally
    {
        Directory.Delete(staging, recursive: true);
    }
}

static byte[] Hash(string file)
{
    using FileStream stream = File.OpenRead(file);
    return SHA256.HashData(stream);
}

static void CheckFile(string path)
{
    FileInfo file = new(path);
    if (!file.Exists || file.LinkTarget != null || file.Length == 0)
    {
        throw new IOException($"Expected a regular file at {path}.");
    }
}
