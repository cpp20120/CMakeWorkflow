namespace CMakeWorkflow.Core.Persistence;

internal static class DirectoryIdentity
{
    internal static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    // Resolve the *stored* link target component-by-component. ResolveLinkTarget().FullName
    // may normalize ".." before following an intermediate symlink, which changes the
    // physical result (e.g. alias -> to-child/.. where to-child is itself a link).
    // Only existing directories are accepted; unknown paths must fail closed.
    internal static string CanonicalExistingDirectory(string path, bool allowMissing = false)
    {
        if (!Path.IsPathFullyQualified(path))
        {
            if (Path.IsPathRooted(path))
            {
                throw new ArgumentException($"Build directory must be fully qualified: {path}");
            }

            path = Path.Combine(Environment.CurrentDirectory, path);
        }

        string root = Path.GetPathRoot(path)
                      ?? throw new ArgumentException($"Build directory has no root: {path}");
        string current = root;
        LinkedList<string> pending = new(SplitComponents(path));
        int links = 0;

        while (pending.First is not null)
        {
            string part = pending.First.Value;
            pending.RemoveFirst();
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                current = Directory.GetParent(current)?.FullName ?? current;
                continue;
            }

            string next = Path.Combine(current, part);
            // LinkTarget gives the stored link text (including any ".." segments).
            // Do not use ResolveLinkTarget(...).FullName here: it may have already
            // lexically collapsed those segments.
            string? linkTarget = new DirectoryInfo(next).LinkTarget;
            if (linkTarget is not null)
            {
                if (++links > 64)
                {
                    throw new IOException($"Too many directory links while resolving '{path}'.");
                }

                if (Path.IsPathRooted(linkTarget) && !Path.IsPathFullyQualified(linkTarget))
                {
                    throw new IOException($"Ambiguous rooted link target: {linkTarget}");
                }

                if (Path.IsPathFullyQualified(linkTarget))
                {
                    current = Path.GetPathRoot(linkTarget)!;
                }

                // For a relative link target, 'current' is already its physical
                // parent. For an absolute one, start at the target's own root.
                string[] components = SplitComponents(linkTarget);
                for (int i = components.Length - 1; i >= 0; i--)
                {
                    _ = pending.AddFirst(components[i]);
                }

                continue;
            }

            if (!Directory.Exists(next) && !allowMissing)
            {
                throw new DirectoryNotFoundException($"Build directory does not exist: {next}");
            }

            current = next;
        }

        return Path.TrimEndingDirectorySeparator(current);
    }

    private static string[] SplitComponents(string path)
    {
        string? root = Path.GetPathRoot(path);
        return path[(root?.Length ?? 0)..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
    }
}