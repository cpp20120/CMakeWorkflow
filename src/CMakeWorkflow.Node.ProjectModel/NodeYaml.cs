using System.Text;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace CMakeWorkflow.Node.ProjectModel;

internal static class NodeYaml
{
    internal static YamlMappingNode Read(byte[] bytes, CancellationToken cancellationToken, bool allowAliases = false)
    {
        string text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\ufeff');
        using StringReader input = new(text);
        Parser parser = new(input);
        int nesting = 0;
        int count = 0;
        while (parser.MoveNext())
        {
            cancellationToken.ThrowIfCancellationRequested();
            ParsingEvent item = parser.Current!;
            nesting += item.NestingIncrease;
            if (nesting > 48 || ++count > 500_000 || (!allowAliases && item is AnchorAlias))
            {
                throw new InvalidDataException("YAML exceeds structural limits or uses unsupported aliases.");
            }
        }

        YamlStream stream = [];
        using StringReader replay = new(text);
        stream.Load(replay);
        return stream.Documents.Count == 1 && stream.Documents[0].RootNode is YamlMappingNode root
            ? root
            : throw new InvalidDataException("Expected a single YAML mapping.");
    }

    internal static YamlNode? Get(YamlMappingNode map, string key) =>
        map.Children.TryGetValue(new YamlScalarNode(key), out YamlNode? value) ? value : null;
}