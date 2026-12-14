using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CMakeWorkflow.Contracts.DotNet;

public sealed record DotNetProjectInspection(
    int SchemaVersion,
    Guid Workspace,
    ImmutableArray<DotNetProjectSummary> Projects,
    ImmutableArray<DotNetProjectDiagnostic> Diagnostics,
    bool EvaluationAuthorized,
    bool EvaluationCompleted,
    ImmutableArray<DotNetProjectGraphEdge> GraphEdges = default)
{
    public ImmutableArray<string> WorkspaceConfigurationFiles { get; init; } = [];
    public ImmutableArray<DotNetSolutionProject> SolutionProjects { get; init; } = [];
}

public sealed record DotNetProjectSummary(
    string Identity,
    string ProjectPath,
    string? Configuration,
    [property: JsonConverter(typeof(DotNetProjectPropertiesJsonConverter))]
    ImmutableDictionary<string, string> GlobalProperties,
    [property: JsonConverter(typeof(DotNetProjectPropertiesJsonConverter))]
    ImmutableDictionary<string, string> EvaluatedProperties,
    ImmutableArray<DotNetProjectItem> ProjectReferences,
    ImmutableArray<DotNetProjectItem> PackageReferences,
    ImmutableArray<DotNetProjectItem> FrameworkReferences,
    ImmutableArray<DotNetProjectItem> RuntimeReferences,
    ImmutableArray<string> ImportedProjects,
    ImmutableArray<string> SolutionFiles,
    bool IsOuterBuild);

public sealed record DotNetProjectItem(
    string Include,
    [property: JsonConverter(typeof(DotNetProjectPropertiesJsonConverter))]
    ImmutableDictionary<string, string> Metadata);

public sealed record DotNetProjectGraphEdge(string From, string To, string Kind, bool IsDynamic = false);

public sealed record DotNetSolutionProject(
    string SolutionFile,
    string ProjectFile,
    [property: JsonConverter(typeof(DotNetProjectPropertiesJsonConverter))]
    ImmutableDictionary<string, string> ConfigurationMappings)
{
    public ImmutableArray<string> ExcludedBuildConfigurations { get; init; } = [];
}

public sealed record DotNetProjectDiagnostic(string Code, string Path, string Message, bool IsError = false);

/// <summary>Serializes MSBuild property maps in ordinal key order while preserving case-insensitive lookup.</summary>
public sealed class DotNetProjectPropertiesJsonConverter : JsonConverter<ImmutableDictionary<string, string>>
{
    public override ImmutableDictionary<string, string> Read(ref Utf8JsonReader reader, Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected a .NET project property object.");
        }

        ImmutableDictionary<string, string>.Builder properties =
            ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            string name = reader.GetString()!;
            if (!reader.Read() || reader.TokenType != JsonTokenType.String)
            {
                throw new JsonException("Expected a string .NET project property value.");
            }

            properties[name] = reader.GetString()!;
        }

        return reader.TokenType == JsonTokenType.EndObject
            ? properties.ToImmutable()
            : throw new JsonException("Unterminated .NET project property object.");
    }

    public override void Write(Utf8JsonWriter writer, ImmutableDictionary<string, string> value,
        JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStartObject();
        foreach (KeyValuePair<string, string> property in value.OrderBy(property => property.Key,
                     StringComparer.Ordinal))
        {
            writer.WriteString(property.Key, property.Value);
        }

        writer.WriteEndObject();
    }
}