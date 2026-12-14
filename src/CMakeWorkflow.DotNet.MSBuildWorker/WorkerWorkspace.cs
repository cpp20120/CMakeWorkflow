using System.Collections.Immutable;
using System.Xml.Linq;

namespace CMakeWorkflow.DotNet.MSBuildWorker;

internal sealed class WorkerWorkspace
{
    private readonly string rootPrefix;
    private readonly StringComparison pathComparison;

    internal WorkerWorkspace(string root)
    {
        Root = Path.GetFullPath(root);
        rootPrefix = Path.EndsInDirectorySeparator(Root) ? Root : Root + Path.DirectorySeparatorChar;
        bool ignoreCase = IsCaseInsensitiveDirectory(Root);
        PathComparer = ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        pathComparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    }

    internal string Root { get; }
    internal StringComparer PathComparer { get; }

    internal bool Contains(string path) => path.StartsWith(rootPrefix, pathComparison);

    internal string Relative(string path) => Path.GetRelativePath(Root, path).Replace(Path.DirectorySeparatorChar, '/');

    internal string RequireFile(string path)
    {
        string fullPath = Path.GetFullPath(path, Root);
        if (!Contains(fullPath))
        {
            throw new InvalidDataException("MSBuild project or solution path escapes Workspace confinement.");
        }

        string current = Root;
        foreach (string segment in Path.GetRelativePath(Root, fullPath)
                     .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException("MSBuild project or solution path traverses a filesystem link: " +
                                               Relative(current));
            }
        }

        return File.Exists(fullPath)
            ? fullPath
            : throw new FileNotFoundException("MSBuild project or solution file does not exist: " + Relative(fullPath));
    }

    internal string Identity(string path, ImmutableDictionary<string, string> globalProperties)
    {
        string relative = Relative(path);
        string pathKey = pathComparison == StringComparison.OrdinalIgnoreCase ? relative.ToUpperInvariant() : relative;
        return Uri.EscapeDataString(pathKey).Replace("%2F", "/", StringComparison.Ordinal) + "?" +
               string.Join("&", globalProperties.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                   .Select(pair =>
                       Uri.EscapeDataString(pair.Key.ToUpperInvariant()) + "=" +
                       Uri.EscapeDataString(IdentityValue(pair.Key, pair.Value))));
    }

    private string IdentityValue(string name, string value)
    {
        if (name.Equals("SolutionDir", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("SolutionPath", StringComparison.OrdinalIgnoreCase))
        {
            return Relative(value);
        }

        if (name.Equals("CurrentSolutionConfigurationContents", StringComparison.OrdinalIgnoreCase))
        {
            XElement configurations = XElement.Parse(value);
            foreach (XAttribute projectPath in configurations.Elements().Attributes("AbsolutePath"))
            {
                projectPath.Value = Contains(projectPath.Value)
                    ? Relative(projectPath.Value)
                    : Path.GetFileName(projectPath.Value);
            }

            return configurations.ToString(SaveOptions.DisableFormatting);
        }

        return value;
    }

    private static bool IsCaseInsensitiveDirectory(string directory)
    {
        DirectoryInfo? parent = Directory.GetParent(directory);
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
        string? alternate = AlternateCase(name);
        if (parent is null || alternate is null)
        {
            return OperatingSystem.IsWindows();
        }

        // A distinct sibling that happens to match the alternate spelling is not an alias.
        return Directory.Exists(Path.Combine(parent.FullName, alternate)) &&
               !parent.EnumerateDirectories()
                   .Any(candidate => candidate.Name.Equals(alternate, StringComparison.Ordinal));
    }

    private static string? AlternateCase(string name)
    {
        for (int index = 0; index < name.Length; index++)
        {
            char character = name[index];
            if (char.IsAsciiLetter(character))
            {
                char alternate = char.IsAsciiLetterUpper(character)
                    ? char.ToLowerInvariant(character)
                    : char.ToUpperInvariant(character);
                return string.Concat(name.AsSpan(0, index), new ReadOnlySpan<char>(in alternate),
                    name.AsSpan(index + 1));
            }
        }

        return null;
    }
}