using CMakeWorkflow.Host.Transport;

namespace CMakeWorkflow.Performance;

/// <summary>Short, private Unix endpoint independent of the measurement filesystem.</summary>
internal sealed class BenchmarkHostEndpoint : IDisposable
{
    private readonly DirectoryInfo? directory;

    internal BenchmarkHostEndpoint()
    {
        string id = Guid.NewGuid().ToString("N");
        if (OperatingSystem.IsWindows())
        {
            Endpoint = @"\\.\pipe\cmakeworkflow-p5-" + id;
            return;
        }

        // The scratch root may be a deep path or have shared permissions. Do not chmod it.
        // Unix socket path lengths are bounded independently of ordinary filesystem paths.
        directory = Directory.CreateDirectory(Path.Combine("/tmp", "cmwf-" + id),
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Endpoint = Path.Combine(directory.FullName, "host.sock");
        try
        {
            LocalTransport.ValidateUnixEndpoint(Endpoint);
        }
        catch
        {
            directory.Delete(recursive: true);
            throw;
        }
    }

    internal string Endpoint { get; }

    public void Dispose() => directory?.Delete(recursive: true);
}
