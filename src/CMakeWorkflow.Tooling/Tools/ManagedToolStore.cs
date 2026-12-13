using CMakeWorkflow.Core.Persistence;
using CMakeWorkflow.Tooling.Provisioning;
using SharpCompress.Common;
using SharpCompress.Compressors.Xz;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace CMakeWorkflow.Tooling.Tools;

internal sealed class ManagedToolStore(VerifiedCMakeInstaller installer)
{
    internal const string Platform = "linux-x64";
    private const long MaxExpandedBytes = 768L * 1024 * 1024;
    private const int MaxEntries = 32_768;

    private const UnixFileMode PrivateDirectory =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    internal static bool Supports(ToolPlatform platform, Architecture architecture) =>
        architecture == Architecture.X64 || (platform == ToolPlatform.MacOS && architecture == Architecture.Arm64);

    internal static string GetRoot()
    {
        string home = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
        string? configured = System.Environment.GetEnvironmentVariable("CMAKEWORKFLOW_TOOL_STORE");
        if (!string.IsNullOrEmpty(configured) && !Path.IsPathFullyQualified(configured))
        {
            throw new ArgumentException("CMAKEWORKFLOW_TOOL_STORE must be an absolute path.");
        }

        string root = Path.GetFullPath(string.IsNullOrEmpty(configured)
            ? DefaultRoot(home)
            : configured);
        string temporary = Path.GetFullPath(Path.GetTempPath());
        string systemTemporary = OperatingSystem.IsMacOS() ? "/private/tmp" : "/tmp";
        if (OperatingSystem.IsMacOS())
        {
            root = NormalizeApplePath(root);
            temporary = NormalizeApplePath(temporary);
        }

        return !root.Any(char.IsControl) && !root.Contains(Path.PathSeparator, StringComparison.Ordinal) &&
               !IsDescendant("/usr", root) && !IsDescendant("/opt", root) && !IsDescendant("/etc", root) &&
               ((!string.IsNullOrEmpty(home) && IsDescendant(home, root)) || IsDescendant(temporary, root) ||
                (!OperatingSystem.IsWindows() && IsDescendant(systemTemporary, root)))
            ? root
            : throw new InvalidOperationException(
                "Managed tool store must be below the user home or a temporary directory.");
    }

    private static string NormalizeApplePath(string path) =>
        path.StartsWith("/tmp/", StringComparison.Ordinal) || path.StartsWith("/var/", StringComparison.Ordinal)
            ? "/private" + path
            : path;

    private static string DefaultRoot(string home) =>
        OperatingSystem.IsWindows()
            ?
            Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                "CMakeWorkflow")
            :
            OperatingSystem.IsMacOS()
                ? Path.Combine(home, "Library", "Application Support", "CMakeWorkflow")
                :
                Path.Combine(home, ".local", "share", "CMakeWorkflow");

    private static bool IsDescendant(string parent, string path) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static string Executable(string root, string tool) => Path.Combine(root, "bin", tool);

    internal static string Location(string store, ManagedToolRelease release)
    {
        string group = release.Id switch
        {
            "sysroot" or ManagedAppleSdkProvider.Component => "sdks",
            "vcpkg-registry" => "vcpkg",
            _ => "toolchains"
        };
        return Path.Combine(store, group, release.Id, release.Version, release.Platform, release.Sha256);
    }

    internal static string ToolPath(string store, ManagedToolRelease release, string tool) =>
        tool is "sysroot" or "vcpkg-registry"
            ? Location(store, release)
            : ReleaseExecutable(Location(store, release), release, tool);

    internal static string ReleaseExecutable(string root, ManagedToolRelease release, string tool)
    {
        string bin = release.Id == ManagedCMakeFormatter.Id
            ? ""
            : ManagedComponentCatalog.Find(release)?.BinDirectory ?? "bin";
        return Path.Combine(root, bin,
            release.Platform.StartsWith("win-", StringComparison.Ordinal) ? tool + ".exe" : tool);
    }

    private static ComponentArchive Format(ManagedToolRelease release) =>
        ManagedComponentCatalog.Find(release)?.Format ?? release.Id switch
        {
            "llvm" or "sysroot" => ComponentArchive.TarXz,
            PortableMsvcProvider.Component => ComponentArchive.ZipTree,
            ManagedAppleSdkProvider.Component => ComponentArchive.TarGzip,
            "vcpkg" => ComponentArchive.RawExecutable,
            _ => release.TarRoot is null ? ComponentArchive.ZipExecutable : ComponentArchive.TarGzip
        };

    internal static bool AllowsLinks(ManagedToolRelease release) =>
        Format(release) == ComponentArchive.TarXz || release.Id == ManagedAppleSdkProvider.Component ||
        ManagedComponentCatalog.Find(release)?.AllowLinks == true;

    internal static async Task<bool> IsInstalledAsync(string store, ManagedToolRelease release, CancellationToken ct,
        Action<long>? consumeBytes = null, bool? allowLinks = null, long? maximumExpandedBytes = null)
    {
        string location = Location(store, release);
        CheckDirectoryPath(location);
        if (Directory.Exists(location))
        {
            await VerifyTreeAsync(location, release, ct, consumeBytes, allowLinks, maximumExpandedBytes,
                published: true);
            if (release.Id == "vcpkg-registry")
            {
                await ManagedVcpkgCheckout.VerifyAsync(location, release.Version, ct);
            }

            return true;
        }

        return false;
    }

    internal static FileStream OpenMaintenanceLease(string store) => DeploymentStorageLease.Open(store);

    internal async Task InstallAsync(string store, ManagedToolRelease release, IToolingRuntime runtime,
        CancellationToken ct, ArtifactSource? source = null, ManagedArchiveLayout? layout = null)
    {
        using FileStream deployment = OpenMaintenanceLease(store);
        if (release.Id != ManagedCMakeFormatter.Id &&
            release.Platform != ManagedComponentCatalog.Rid(ToolchainEnvironment.ExecutionHost()))
        {
            throw new PlatformNotSupportedException(
                $"Release {release.Id}/{release.Version} requires execution host {release.Platform}.");
        }

        string destination = Location(store, release);
        string parent = Path.GetDirectoryName(destination)!;
        string locks = Path.Combine(store, "locks");
        EnsureDirectory(locks);
        string lockPath = Path.Combine(locks, release.Sha256 + ".lock");
        RejectLink(new FileInfo(lockPath));
        await using FileStream lease = await LockAsync(lockPath, ct);
        if (await IsInstalledAsync(store, release, ct, allowLinks: layout?.AllowLinks,
                maximumExpandedBytes: layout?.MaximumExpandedBytes))
        {
            return;
        }

        EnsureDirectory(parent);
        string stagingRoot = Path.Combine(store, "staging");
        EnsureDirectory(stagingRoot);
        // Only the holder of this digest's stable lock may clean or use its staging area.
        string staging = Path.Combine(stagingRoot, release.Sha256);
        CheckDirectoryPath(staging);
        if (Directory.Exists(staging))
        {
            Directory.Delete(staging, recursive: true);
        }

        EnsureDirectory(staging);
        try
        {
            string archive = Path.Combine(staging, "download");
            await installer.DownloadVerifiedAsync((source ?? ArtifactSource.FromRelease(release)).Location,
                release.Sha256, archive, ct);
            string files = Path.Combine(staging, "files");
            EnsureDirectory(files);
            await ExtractAsync(release, archive, files, ct, layout);
            await VerifyTreeAsync(files, release, ct, allowLinks: layout?.AllowLinks,
                maximumExpandedBytes: layout?.MaximumExpandedBytes);
            if (layout is null)
            {
                await ProbeAsync(release, files, runtime, ct);
            }
            else
            {
                await layout.Probe(files, ct);
            }

            if (release.Id == "llvm" && release.Platform == "linux-x64")
            {
                ManagedLinuxSdk.RequireHostAbi();
                ComponentRequirement? requirement = ManagedComponentCatalog.Find(release.Id, release.Version)?
                    .Requires.SingleOrDefault(item => item.Id == "sysroot");
                ManagedToolRelease sdk = requirement is null
                    ? ToolCatalog.SysrootRelease
                    : ManagedComponentCatalog.Find(requirement.Id, requirement.Version)?.Release ??
                      throw new InvalidDataException("The compiler's required sysroot is unavailable in the catalog.");
                if (!await IsInstalledAsync(store, sdk, ct))
                {
                    throw new InvalidDataException(
                        "The pinned Linux SDK must be installed before LLVM. Apply linux-clang.");
                }

                await ManagedLinuxSdk.CompileAndLinkAsync(files, Location(store, sdk), staging, ct);
            }

            await VerifyTreeAsync(files, release, ct, allowLinks: layout?.AllowLinks,
                maximumExpandedBytes: layout?.MaximumExpandedBytes);

            await ProvisioningInterruption.PauseAsync("before-tool-publication", ct);
            ct.ThrowIfCancellationRequested();
            Directory.Move(files, destination);
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
    }

    internal static async Task<FileStream> LockAsync(string path, CancellationToken ct)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(12));
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when ((error.HResult & 0xffff) is 11 or 32 or 33 or 35)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(100), deadline.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException($"Timed out waiting for the managed tool lock: {path}", error);
                }
            }
        }
    }

    internal static void EnsureDirectory(string path)
    {
        CheckDirectoryPath(path);
        _ = OperatingSystem.IsWindows()
            ? Directory.CreateDirectory(path)
            : Directory.CreateDirectory(path, PrivateDirectory);
        CheckDirectoryPath(path);
    }

    internal static void CheckDirectoryPath(string path)
    {
        for (DirectoryInfo? directory = new(path); directory is not null; directory = directory.Parent)
        {
            RejectLink(directory);
            if (!directory.Exists || OperatingSystem.IsWindows())
            {
                continue;
            }

            UnixFileMode mode = File.GetUnixFileMode(directory.FullName);
            if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0 &&
                (directory.FullName is not ("/tmp" or "/private/tmp") || (mode & UnixFileMode.StickyBit) == 0))
            {
                throw new IOException($"Managed tool store path is writable by other users: {directory.FullName}");
            }
        }
    }

    internal static void RejectLink(FileSystemInfo entry)
    {
        if (entry.LinkTarget is not null || (entry.Exists && (entry.Attributes & FileAttributes.ReparsePoint) != 0))
        {
            throw new InvalidDataException($"Managed tool path contains a symbolic link: {entry.FullName}");
        }
    }

    internal static async Task ExtractAsync(ManagedToolRelease release, string archive, string root,
        CancellationToken ct,
        ManagedArchiveLayout? layout = null)
    {
        await using FileStream input = File.OpenRead(archive);
        ComponentArchive format = layout?.Format ?? Format(release);
        if (release.Id == ManagedCMakeFormatter.Id && release.Platform == "win-x64")
        {
            using ZipArchive zip = new(input, ZipArchiveMode.Read);
            string[] files =
            [
                "cmakefmt.exe", "LICENSE", "README.md", "_cmakefmt", "cmakefmt.1", "cmakefmt.bash",
                "cmakefmt.fish", "LICENSES/Apache-2.0.txt", "LICENSES/MIT.txt"
            ];
            if (zip.Entries.Count != files.Length)
            {
                throw new InvalidDataException("Unexpected Windows cmakefmt ZIP layout.");
            }

            long remaining = MaxExpandedBytes;
            foreach (string relative in files)
            {
                ZipArchiveEntry entry = zip.GetEntry(release.TarRoot + "/" + relative) ??
                                        throw new InvalidDataException($"Missing ZIP release entry: {relative}.");
                if (entry.Length > remaining || ((entry.ExternalAttributes >> 16) & 0xf000) is not (0 or 0x8000))
                {
                    throw new InvalidDataException("Invalid ZIP release entry.");
                }

                remaining -= entry.Length;
                await using Stream source = await entry.OpenAsync(ct);
                await WriteFileAsync(root, relative, source, entry.Length, false, ct);
            }

            return;
        }

        if (format == ComponentArchive.RawExecutable)
        {
            await WriteFileAsync(root, Path.GetRelativePath(root, ReleaseExecutable(root, release, release.Id)), input,
                input.Length, true, ct);
            return;
        }

        if (format is ComponentArchive.ZipTree or ComponentArchive.NuGet)
        {
            using ZipArchive zip = new(input, ZipArchiveMode.Read);
            await ExtractZipTreeAsync(zip, release, root, ct, layout?.MaximumExpandedBytes);
            return;
        }

        if (format == ComponentArchive.ZipExecutable)
        {
            using ZipArchive zip = new(input, ZipArchiveMode.Read, leaveOpen: false);
            if (zip.Entries.Count != 1 ||
                zip.Entries[0].FullName != (release.Platform == "win-x64" ? "ninja.exe" : "ninja") ||
                ((zip.Entries[0].ExternalAttributes >> 16) & 0xf000) is not (0 or 0x8000))
            {
                throw new InvalidDataException("Expected a single regular ninja file in the ZIP release.");
            }

            ZipArchiveEntry entry = zip.Entries[0];
            await using Stream source = await entry.OpenAsync(ct);
            await WriteFileAsync(root, Path.GetRelativePath(root, ReleaseExecutable(root, release, "ninja")), source,
                entry.Length, true, ct);
            return;
        }

        if (format == ComponentArchive.TarXz)
        {
            string expanded = archive + ".tar";
            await ExpandXzAsync(input, expanded, ct);
            await using FileStream tar = File.OpenRead(expanded);
            await ExtractTarAsync(tar, release, root, ct);
            return;
        }

        await using GZipStream gzip = new(input, CompressionMode.Decompress);
        if (release.TarRoot == "cmake-4.1.2-macos-universal")
        {
            // The .NET PAX reader drops a USTAR prefix when the PAX header only
            // provides ownership metadata. A seekable tar retains that header.
            string expanded = archive + ".tar";
            await using (FileStream output = new(expanded, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                _ = await CopyBoundedAsync(gzip, output, MaxExpandedBytes, ct);
            }

            await using FileStream tar = File.OpenRead(expanded);
            await ExtractTarAsync(tar, release, root, ct, recoverPaxPrefix: true);
            return;
        }

        await ExtractTarAsync(gzip, release, root, ct, layout: layout);
    }

    private static async Task ExtractZipTreeAsync(ZipArchive zip, ManagedToolRelease release, string root,
        CancellationToken ct,
        long? maximumExpandedBytes = null)
    {
        if (zip.Entries.Count > MaxEntries)
        {
            throw new InvalidDataException("ZIP release has too many entries.");
        }

        ArchivePaths paths = new(release.Platform);
        string prefix = release.TarRoot is { Length: > 0 } value ? value + "/" : "";
        long remaining = maximumExpandedBytes ?? MaxExpandedBytes;
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            string name = entry.FullName;
            bool directory = name.EndsWith('/');
            if (directory && name == prefix)
            {
                continue;
            }

            int mode = entry.ExternalAttributes >> 16;
            int type = mode & 0xf000;
            if (!name.StartsWith(prefix, StringComparison.Ordinal) || entry.Length > remaining ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                (directory ? type is not (0 or 0x4000) || entry.Length != 0 : type is not (0 or 0x8000)))
            {
                throw new InvalidDataException($"Invalid ZIP entry: {name}.");
            }

            string relative = directory ? name[prefix.Length..^1] : name[prefix.Length..];
            paths.Add(relative, directory);
            remaining -= entry.Length;
            if (directory)
            {
                _ = Directory.CreateDirectory(Path.Combine(root, relative));
                continue;
            }

            await using Stream source = await entry.OpenAsync(ct);
            await WriteFileAsync(root, relative, source, entry.Length, (mode & 0x40) != 0, ct);
        }
    }

    private sealed class ArchivePaths(string platform)
    {
        private readonly Dictionary<string, (string Name, bool Directory, bool Explicit)> paths =
            new(platform == "linux-x64" ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        internal void Add(string name, bool directory)
        {
            ValidateRelativePath(name, false);
            if (platform.StartsWith("win-", StringComparison.Ordinal) && name.Split('/').Any(InvalidWindowsSegment))
            {
                throw new InvalidDataException($"Unsafe Windows archive path: {name}.");
            }

            for (int end = name.IndexOf('/', StringComparison.Ordinal); end >= 0; end = name.IndexOf('/', end + 1))
            {
                Register(name[..end], true, false);
            }

            Register(name, directory, true);
        }

        private void Register(string name, bool directory, bool explicitEntry)
        {
            string key = name.Normalize(NormalizationForm.FormC);
            if (paths.TryGetValue(key, out (string Name, bool Directory, bool Explicit) existing) &&
                (existing.Name != name || existing.Directory != directory || (existing.Explicit && explicitEntry)))
            {
                throw new InvalidDataException($"Colliding archive paths: {existing.Name} and {name}.");
            }

            paths[key] = (name, directory, explicitEntry || existing.Explicit);
        }

        private static bool InvalidWindowsSegment(string segment)
        {
            string stem = segment.Split('.')[0].TrimEnd().ToUpperInvariant();
            return segment.EndsWith('.') || segment.EndsWith(' ') ||
                   segment.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0 ||
                   stem is "CON" or "PRN" or "AUX" or "NUL" ||
                   (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                                         stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                    "0123456789¹²³".Contains(stem[3], StringComparison.Ordinal));
        }
    }

    private static async Task ExpandXzAsync(FileStream input, string expanded, CancellationToken ct)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            await using XZStream decoder = PinnedXzDecoder.Open(input);
            await using FileStream output = new(expanded, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            _ = await CopyBoundedAsync(decoder, output, MaxExpandedBytes, deadline.Token);
            if (input.Position != input.Length)
            {
                throw new InvalidDataException("The managed XZ archive contains unexpected trailing data.");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out expanding the managed XZ archive.");
        }
    }

    private static class PinnedXzDecoder
    {
        static PinnedXzDecoder()
        {
            // The pinned Linux sysroot declares a 256 MiB LZMA2 dictionary.
            // SharpCompress configures this limit once per process.
            DictionarySizeLimits.Lzma2 = Math.Max(DictionarySizeLimits.Lzma2, 256L * 1024 * 1024);
        }

        internal static XZStream Open(Stream input) => new(input);
    }

    private static async Task ExtractTarAsync(Stream input, ManagedToolRelease release, string root,
        CancellationToken ct,
        bool recoverPaxPrefix = false, ManagedArchiveLayout? layout = null)
    {
        using TarReader tar = new(input, leaveOpen: true);
        string prefix = release.TarRoot ?? "";
        bool allowLinks = layout?.AllowLinks ?? AllowsLinks(release);
        bool legacyLinux = layout is null && release.Platform == "linux-x64";
        ArchivePaths? portablePaths = legacyLinux ? null : new(release.Platform);
        long maximum = ExpansionLimit(layout?.MaximumExpandedBytes);
        long size = 0;
        HashSet<string> entries = new(StringComparer.Ordinal);
        List<(string Name, string Target)> links = [];
        List<(string Name, string Target)> hardLinks = [];
        while (await tar.GetNextEntryAsync(cancellationToken: ct) is { } entry)
        {
            if (release.Id == "vcpkg-registry" && entries.Count == 0 &&
                entry is PaxGlobalExtendedAttributesTarEntry global &&
                global.GlobalExtendedAttributes.Count == 1 &&
                global.GlobalExtendedAttributes.TryGetValue("comment", out string? commit) && commit == release.Version)
            {
                continue;
            }

            string name = EntryName(recoverPaxPrefix ? PaxName((FileStream)input, entry) : entry.Name);
            if (entry.EntryType == TarEntryType.Directory && name == prefix)
            {
                continue;
            }

            ValidateRelativePath(name, legacyLinux && allowLinks);
            if (entries.Count >= MaxEntries || entry.Length > maximum - size || !entries.Add(name))
            {
                throw new InvalidDataException("Tar release exceeds extraction bounds or contains duplicate paths.");
            }

            size += entry.Length;
            string relative = ArchiveRelativeName(prefix, name);
            portablePaths?.Add(relative, entry.EntryType == TarEntryType.Directory);
            if (entry.EntryType == TarEntryType.Directory)
            {
                _ = Directory.CreateDirectory(Path.Combine(root, relative));
            }
            else if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
            {
                await WriteFileAsync(root, relative, entry.DataStream ?? Stream.Null, entry.Length,
                    (entry.Mode & UnixFileMode.UserExecute) != 0, ct);
            }
            else if (allowLinks && entry.EntryType == TarEntryType.SymbolicLink)
            {
                links.Add((relative, NormalizeLink(root, relative, entry.LinkName)));
            }
            else if (allowLinks && entry.EntryType == TarEntryType.HardLink)
            {
                string target = EntryName(entry.LinkName);
                ValidateRelativePath(target, legacyLinux && allowLinks);
                if (prefix.Length != 0 && !target.StartsWith(prefix + "/", StringComparison.Ordinal))
                {
                    throw new InvalidDataException("Hard link target is outside the release root.");
                }

                hardLinks.Add((relative, prefix.Length == 0 ? target : target[(prefix.Length + 1)..]));
            }
            else
            {
                throw new InvalidDataException($"Unexpected tar entry type: {entry.EntryType}.");
            }
        }

        // Files and directories are created before links. A link cannot redirect extraction.
        foreach ((string relative, string target) in hardLinks)
        {
            FileInfo source = new(Path.Combine(root, target));
            if (!source.Exists || source.Length > maximum - size)
            {
                throw new InvalidDataException($"Invalid or oversized hard link target: {target}.");
            }

            size += source.Length;
            await using FileStream contents = source.OpenRead();
            await WriteFileAsync(root, relative, contents, source.Length, IsExecutable(source.FullName), ct);
        }

        if (release.Id == "llvm" && release.Platform == "linux-x64")
        {
            // llvm-ar dispatches ranlib mode by argv[0]. Chromium does not ship this alias.
            links.Add(("bin/llvm-ranlib", "llvm-ar"));
        }

        HashSet<string> linkPaths = new(links.Select(link => link.Name), StringComparer.Ordinal);
        foreach ((string relative, string target) in links)
        {
            ct.ThrowIfCancellationRequested();
            for (string? parent = Path.GetDirectoryName(relative);
                 !string.IsNullOrEmpty(parent);
                 parent = Path.GetDirectoryName(parent))
            {
                if (linkPaths.Contains(parent))
                {
                    throw new InvalidDataException($"Cannot create an archive link below another link: {relative}.");
                }
            }

            string path = Path.Combine(root, relative);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            _ = File.CreateSymbolicLink(path, target);
        }
    }

    private static string ArchiveRelativeName(string prefix, string name) =>
        prefix.Length == 0 ? name :
        name.StartsWith(prefix + "/", StringComparison.Ordinal) ? name[(prefix.Length + 1)..] :
        throw new InvalidDataException($"Tar entry {name} is outside the release root.");

    private static string PaxName(FileStream tar, TarEntry entry)
    {
        if (entry is not PaxTarEntry pax || pax.ExtendedAttributes.ContainsKey("path"))
        {
            return entry.Name;
        }

        Span<byte> header = stackalloc byte[512];
        if (RandomAccess.Read(tar.SafeFileHandle, header, entry.DataOffset - header.Length) != header.Length)
        {
            throw new InvalidDataException("A PAX tar entry is missing its USTAR header.");
        }

        if (!header[257..263].SequenceEqual("ustar\0"u8))
        {
            return entry.Name;
        }

        ReadOnlySpan<byte> prefix = header[345..500];
        int end = prefix.IndexOf((byte)0);
        string directory = Encoding.UTF8.GetString(end < 0 ? prefix : prefix[..end]);
        return directory.Length == 0 ? entry.Name : directory + "/" + entry.Name;
    }

    private static string EntryName(string name) =>
        name.StartsWith("./", StringComparison.Ordinal) ? name[2..].TrimEnd('/') : name.TrimEnd('/');

    private static string NormalizeLink(string root, string relative, string target)
    {
        if (target.Length == 0 || Path.IsPathRooted(target) || target.Any(char.IsControl) ||
            target.Contains('\\', StringComparison.Ordinal) || target.Contains(':', StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Unsafe archive link: {relative} -> {target}");
        }

        string parent = Path.GetDirectoryName(Path.Combine(root, relative))!;
        string destination = Path.GetFullPath(target, parent);
        return IsDescendant(root, destination)
            ? Path.GetRelativePath(parent, destination)
            : throw new InvalidDataException($"Archive link escapes staging: {relative} -> {target}");
    }

    private static bool IsExecutable(string file) => !OperatingSystem.IsWindows() &&
                                                     (File.GetUnixFileMode(file) & UnixFileMode.UserExecute) != 0;

    private static void ValidateRelativePath(string name, bool allowLinuxBackslash)
    {
        if (name.Length > 4096 || (!allowLinuxBackslash && name.Contains('\\', StringComparison.Ordinal)) ||
            name.Contains(':', StringComparison.Ordinal) || name.Any(char.IsControl) ||
            name.Split('/').Any(part => part is "" or "." or ".."))
        {
            throw new InvalidDataException($"Unsafe archive path: {name}");
        }
    }

    private static async Task WriteFileAsync(string root, string relative, Stream source, long size, bool executable,
        CancellationToken ct)
    {
        if (size is < 0 or > MaxExpandedBytes)
        {
            throw new InvalidDataException("Archive entry exceeds extraction bounds.");
        }

        string path = Path.Combine(root, relative);
        _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using FileStream output = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        if (await CopyBoundedAsync(source, output, size, ct) != size)
        {
            throw new InvalidDataException("Truncated archive entry.");
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                                       (executable ? UnixFileMode.UserExecute : UnixFileMode.None));
        }
    }

    private static async Task<long> CopyBoundedAsync(Stream source, Stream output, long size, CancellationToken ct)
    {
        byte[] buffer = new byte[64 * 1024];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) != 0)
        {
            total += read;
            if (total > size)
            {
                throw new InvalidDataException("Archive entry exceeds its declared size.");
            }

            await output.WriteAsync(buffer.AsMemory(0, read), ct);
        }

        return total;
    }

    private static async Task VerifyTreeAsync(string root, ManagedToolRelease release, CancellationToken ct,
        Action<long>? consumeBytes = null,
        bool? allowLinks = null, long? maximumExpandedBytes = null, bool published = false)
    {
        string actual = await TreeHashAsync(root, allowLinks ?? AllowsLinks(release), release.Id == "vcpkg-registry",
            ct,
            windowsPayload: release.Platform.StartsWith("win-", StringComparison.Ordinal), consumeBytes,
            maximumExpandedBytes,
            ignoreEmptySdkMetadata: published && release.Id == "dotnet-sdk");
        if (actual != release.TreeSha256)
        {
            throw new InvalidDataException($"Managed {release.Id} tree failed SHA-256 verification: {root}. " +
                                           "Remove any damaged published installation while no workflows use it.");
        }
    }

    // The checkout Git directory is verified separately against the exact commit.
    // This digest covers the archive payload, including CMake modules and executable bits.
    // It is pinned in the catalog independently of the archive digest.
    internal static async Task<string> TreeHashAsync(string root, bool allowLinks, bool excludeGit,
        CancellationToken ct, bool windowsPayload = false,
        Action<long>? consumeBytes = null, long? maximumExpandedBytes = null, bool ignoreEmptySdkMetadata = false,
        Func<FileInfo, CancellationToken, Task<byte[]>>? hashFileAsync = null)
    {
        long maximum = ExpansionLimit(maximumExpandedBytes);
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        SortedDictionary<string, FileSystemInfo> entries = new(StringComparer.Ordinal);
        Stack<DirectoryInfo> pending = new();
        pending.Push(new(root));
        while (pending.TryPop(out DirectoryInfo? directory))
        {
            foreach (FileSystemInfo entry in directory.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if (!allowLinks || entry.LinkTarget is null)
                {
                    RejectLink(entry);
                }

                if (entries.Count >= MaxEntries)
                {
                    throw new InvalidDataException("Managed release has too many entries.");
                }

                string relative = Path.GetRelativePath(root, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
                if (excludeGit && relative == ".git")
                {
                    continue;
                }

                // Ordinary dotnet restore can create this directory before any workload is installed.
                if (ignoreEmptySdkMetadata && relative == "metadata" && entry is DirectoryInfo metadata &&
                    entry.LinkTarget is null && !metadata.EnumerateFileSystemInfos().Any())
                {
                    continue;
                }

                ValidateRelativePath(relative, allowLinks);
                entries.Add(relative, entry);
                if (entry is DirectoryInfo child && entry.LinkTarget is null)
                {
                    pending.Push(child);
                }
            }
        }

        long total = 0;
        foreach ((string relative, FileSystemInfo entry) in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (allowLinks && entry.LinkTarget is { } target)
            {
                if (NormalizeLink(root, relative, target) != target)
                {
                    throw new InvalidDataException($"Managed release contains a noncanonical link: {relative}.");
                }

                hash.AppendData(Encoding.UTF8.GetBytes($"l:{relative}:{target}\n"));
            }
            else if (entry is FileInfo file)
            {
                total += file.Length;
                if (total > maximum)
                {
                    throw new InvalidDataException("Managed release exceeds expanded size limit.");
                }

                UnixFileMode mode = OperatingSystem.IsWindows()
                    ? UnixFileMode.None
                    : File.GetUnixFileMode(file.FullName);
                bool execute = !windowsPayload && (mode & UnixFileMode.UserExecute) != 0;
                if ((mode & (UnixFileMode.SetUser | UnixFileMode.SetGroup |
                             UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                {
                    throw new InvalidDataException("Managed release contains a set-ID or externally writable file.");
                }

                consumeBytes?.Invoke(file.Length);
                hash.AppendData(Encoding.UTF8.GetBytes((execute ? "f:1:" : "f:0:") + relative + "\n"));
                hash.AppendData(await (hashFileAsync ?? HashFileAsync)(file, ct));
            }
            else
            {
                hash.AppendData(Encoding.UTF8.GetBytes("d:" + relative + "\n"));
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal static async Task<byte[]> HashFileAsync(FileInfo file, CancellationToken cancellationToken)
    {
        await using FileStream input = file.OpenRead();
        return await SHA256.HashDataAsync(input, cancellationToken);
    }

    private static long ExpansionLimit(long? requested) =>
        requested is null ? MaxExpandedBytes :
        requested is > 0 and <= 1024L * 1024 * 1024 ? requested.Value :
        throw new InvalidDataException("Managed release has an invalid expansion limit.");

    private static async Task ProbeAsync(ManagedToolRelease release, string root, IToolingRuntime runtime,
        CancellationToken ct)
    {
        if (release.Id == PortableMsvcProvider.Component)
        {
            PortableMsvcProvider.VerifyLayout(root);
            return;
        }

        if (release.Id == ManagedAppleSdkProvider.Component)
        {
            ManagedAppleSdkProvider.VerifyLayout(root, release.Version);
            return;
        }

        if (release.Id is "windows-sdk-headers" or "windows-sdk")
        {
            WindowsSdkLayout.VerifyPackage(release, root);
            return;
        }

        if (release.Id == "sysroot")
        {
            ManagedLinuxSdk.CheckLayout(root);
            return;
        }

        if (release.Id == "vcpkg-registry")
        {
            await ManagedVcpkgCheckout.PrepareAsync(root, release.Version, ct);
            return;
        }

        if (release.Id == "vcpkg")
        {
            ToolCommandResult vcpkg =
                await RunProbeAsync(runtime, ReleaseExecutable(root, release, "vcpkg"), ["version"], ct);
            if (vcpkg.ExitCode != 0 ||
                !vcpkg.Output.Contains("version " + release.Version + "-", StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Managed vcpkg did not report pinned version {release.Version}.");
            }

            return;
        }

        if (release.Id == "llvm" && release.Platform != "linux-x64")
        {
            ManagedComponent component = ManagedComponentCatalog.Find(release)!;
            foreach (string executable in component.Executables)
            {
                if (!File.Exists(Path.Combine(root, executable)))
                {
                    throw new InvalidDataException($"Managed LLVM lacks {executable}.");
                }
            }

            string compiler = ReleaseExecutable(root, release, release.Platform == "win-x64" ? "clang-cl" : "clang");
            ToolCommandResult version = await RunProbeAsync(runtime, compiler, ["--version"], ct);
            if (version.ExitCode != 0 || !version.Output.StartsWith("clang version ", StringComparison.Ordinal) ||
                ToolingService.ExtractVersion(version.Output)?.ToString() != release.Version)
            {
                throw new InvalidDataException($"Managed LLVM did not report pinned version {release.Version}.");
            }

            return;
        }

        string[] tools = release.Id switch
        {
            "llvm" => ["clang", "clang++", "ld.lld"],
            "cmake" => ["cmake", "ctest", "cpack"],
            ManagedCMakeFormatter.Id => [ManagedCMakeFormatter.Id],
            _ => ["ninja"]
        };
        foreach (string tool in tools)
        {
            string executable = ReleaseExecutable(root, release, tool);
            if (!File.Exists(executable))
            {
                throw new InvalidDataException($"Managed release lacks bin/{tool}.");
            }

            ToolCommandResult version = await RunProbeAsync(runtime, executable, ["--version"], ct);
            if (version.ExitCode != 0 || ToolingService.ExtractVersion(version.Output)?.ToString() != release.Version)
            {
                throw new InvalidDataException($"Managed {tool} did not report pinned version {release.Version}.");
            }
        }

        if (release.Id == "llvm" && release.Platform == "linux-x64")
        {
            ToolCommandResult target = await RunProbeAsync(runtime, Executable(root, "clang++"), ["-dumpmachine"], ct);
            if (target.ExitCode != 0 || target.Output.Trim() != ManagedLinuxSdk.TargetTriple)
            {
                throw new InvalidDataException("Managed Clang did not report the pinned Linux target triple.");
            }

            return;
        }

        if (release.Id == ManagedCMakeFormatter.Id)
        {
            return;
        }

        string[] probe = release.Id == "cmake" ? ["-E", "capabilities"] : ["-t", "list"];
        ToolCommandResult result =
            await RunProbeAsync(runtime, ReleaseExecutable(root, release, release.Id), probe, ct);
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Output))
        {
            throw new InvalidDataException($"Managed {release.Id} failed its functional probe.");
        }
    }

    private static Task<ToolCommandResult> RunProbeAsync(IToolingRuntime runtime, string executable,
        IReadOnlyList<string> args, CancellationToken ct)
    {
        TimeSpan timeout = TimeSpan.FromSeconds(15);
        if (runtime is not SystemToolingRuntime system)
        {
            return runtime.RunAsync(executable, args, timeout, ct);
        }

        Dictionary<string, string> environment = new(StringComparer.Ordinal)
        {
            ["LC_ALL"] = "C",
            ["PATH"] = Path.GetDirectoryName(executable)!
        };
        if (OperatingSystem.IsWindows() && System.Environment.GetEnvironmentVariable("SystemRoot") is { } systemRoot)
        {
            environment["SystemRoot"] = systemRoot;
        }

        return system.RunAsync(executable, args, timeout, environment, ct);
    }
}