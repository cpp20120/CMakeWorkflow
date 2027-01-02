using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using CMakeWorkflow.PluginSdk;

namespace CMakeWorkflow.Framework;

// Read standard AssemblyMetadataAttribute records directly from the PE. No
// Assembly.Load, module initializer, attribute instance or MEF part is executed.
internal static class PluginAssemblyMetadata
{
    private const string Prefix = "cmwf.module.";
    private const string Requires = Prefix + "requires.";

    internal static PluginModuleRegistration? Read(string assemblyPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assemblyPath);
        string path = Path.GetFullPath(assemblyPath);
        using FileStream stream = File.OpenRead(path);
        using PEReader pe = new(stream);
        if (!pe.HasMetadata)
        {
            return null;
        }

        MetadataReader reader = pe.GetMetadataReader();
        if (!reader.IsAssembly)
        {
            return null;
        }

        Dictionary<string, string> values = new(StringComparer.Ordinal);
        foreach (CustomAttributeHandle handle in reader.GetAssemblyDefinition().GetCustomAttributes())
        {
            CustomAttribute attribute = reader.GetCustomAttribute(handle);
            if (!IsAssemblyMetadata(reader, attribute))
            {
                continue;
            }

            BlobReader blob = reader.GetBlobReader(attribute.Value);
            if (blob.ReadUInt16() != 1)
            {
                throw new InvalidDataException("Invalid assembly metadata attribute.");
            }

            string? key = blob.ReadSerializedString();
            string? value = blob.ReadSerializedString();
            if (key is null || !key.StartsWith(Prefix, StringComparison.Ordinal))
            {
                continue;
            }

            if (blob.ReadUInt16() != 0 || blob.RemainingBytes != 0 || string.IsNullOrWhiteSpace(value) || !values.TryAdd(key, value))
            {
                throw new InvalidDataException($"Invalid or duplicate module metadata '{key}' in '{path}'.");
            }
        }

        if (values.Count == 0)
        {
            return null;
        }

        string id = Required(Prefix + "id");
        Version version = ParseVersion(Prefix + "version", Required(Prefix + "version"));
        Version contract = ParseVersion(Prefix + "contract", Required(Prefix + "contract"));
        List<ModuleDependency> dependencies = [];
        foreach ((string key, string value) in values)
        {
            if (key.StartsWith(Requires, StringComparison.Ordinal) && key.Length > Requires.Length)
            {
                dependencies.Add(new(key[Requires.Length..], ParseVersion(key, value)));
            }
            else if (key is not (Prefix + "id" or Prefix + "version" or Prefix + "contract"))
            {
                throw new InvalidDataException($"Unknown module metadata '{key}' in '{path}'.");
            }
        }

        return new PluginModuleRegistration(new ModuleDescriptor(id, version, contract, dependencies), path);

        string Required(string key) => values.TryGetValue(key, out string? value)
            ? value : throw new InvalidDataException($"Missing module metadata '{key}' in '{path}'.");
    }

    private static Version ParseVersion(string key, string value) => Version.TryParse(value, out Version? version)
        ? version : throw new InvalidDataException($"Invalid module version '{value}' in '{key}'.");

    private static bool IsAssemblyMetadata(MetadataReader reader, CustomAttribute attribute)
    {
        if (attribute.Constructor.Kind != HandleKind.MemberReference)
        {
            return false;
        }

        MemberReference constructor = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
        if (!reader.StringComparer.Equals(constructor.Name, ".ctor") || constructor.Parent.Kind != HandleKind.TypeReference)
        {
            return false;
        }

        TypeReference type = reader.GetTypeReference((TypeReferenceHandle)constructor.Parent);
        if (!reader.StringComparer.Equals(type.Namespace, "System.Reflection") ||
            !reader.StringComparer.Equals(type.Name, "AssemblyMetadataAttribute") ||
            type.ResolutionScope.Kind != HandleKind.AssemblyReference)
        {
            return false;
        }

        AssemblyReference assembly = reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope);
        return reader.GetString(assembly.Name) is "System.Runtime" or "System.Private.CoreLib" or "mscorlib";
    }
}
