using CMakeWorkflow.Profiling.Backends;

namespace CMakeWorkflow.Profiling.Capture;

/// <summary>Immutable host-specific capture backend selection by the existing capability ID.</summary>
public sealed class ProfileBackendCatalog
{
    private readonly Dictionary<string, IProfilerBackend> backends = new(StringComparer.Ordinal);
    private readonly string? defaultBackend;

    public ProfileBackendCatalog(IEnumerable<IProfilerBackend> backends, string? defaultBackend)
    {
        ArgumentNullException.ThrowIfNull(backends);
        foreach (IProfilerBackend backend in backends)
        {
            ArgumentNullException.ThrowIfNull(backend);
            string id = backend.Capabilities.Backend;
            if (string.IsNullOrWhiteSpace(id) || id == "auto" || !this.backends.TryAdd(id, backend))
            {
                throw new ArgumentException("Profile backend IDs must be unique, nonempty, and cannot be 'auto'.", nameof(backends));
            }
        }

        if (defaultBackend is not null && !this.backends.ContainsKey(defaultBackend))
        {
            throw new ArgumentException("The default profile backend must be registered.", nameof(defaultBackend));
        }

        this.defaultBackend = defaultBackend;
    }

    /// <summary>Preserves the native default for each supported host; explicitly registered extensions add named backends.</summary>
    public static ProfileBackendCatalog CreateDefault(IProfileProcess process, IEnumerable<IProfilerBackend>? extensions = null)
    {
        ArgumentNullException.ThrowIfNull(process);
        List<IProfilerBackend> builtIns = [];
        string? defaultId = null;
        if (OperatingSystem.IsLinux())
        {
            builtIns.AddRange([new LinuxPerfBackend(process), new LttngBackend(process), new PerfettoBackend(process)]);
            defaultId = "perf";
        }
        else if (OperatingSystem.IsWindows())
        {
            builtIns.Add(new WindowsEtwBackend(process));
            defaultId = "etw";
        }
        else if (OperatingSystem.IsMacOS())
        {
            builtIns.Add(new MacInstrumentsBackend(process));
            defaultId = "instruments";
        }

        if (extensions is not null)
        {
            builtIns.AddRange(extensions);
        }

        return new(builtIns, defaultId);
    }

    public IProfilerBackend Resolve(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        string? id = name == "auto" ? defaultBackend : name;
        return id is not null && backends.TryGetValue(id, out IProfilerBackend? backend)
            ? backend
            : throw new PlatformNotSupportedException($"Profiling backend '{name}' is not available on this host.");
    }
}
