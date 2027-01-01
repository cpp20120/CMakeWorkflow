using System.Reflection.PortableExecutable;
using System.Text.Json;

string root = Path.GetFullPath(args.Single());
string runtime = OperatingSystem.IsWindows() ? "coreclr.dll" :
    OperatingSystem.IsMacOS() ? "libcoreclr.dylib" : "libcoreclr.so";
if (!File.Exists(Path.Combine(root, runtime)))
{
    throw new InvalidDataException("Self-contained CoreCLR runtime missing.");
}

using JsonDocument config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "CMakeWorkflow.runtimeconfig.json")));
JsonElement properties = config.RootElement.GetProperty("runtimeOptions").GetProperty("configProperties");
foreach (string key in new[] { "System.Runtime.TieredCompilation", "System.Runtime.TieredPGO" })
{
    if (!properties.GetProperty(key).GetBoolean())
    {
        throw new InvalidDataException($"Missing runtime setting {key}.");
    }
}

foreach (string component in new[] { "CMakeWorkflow", "CMakeWorkflow.Host", "CMakeWorkflow.Core",
             "CMakeWorkflow.Execution.Persistence", "CMakeWorkflow.History" })
{
    using FileStream stream = File.OpenRead(Path.Combine(root, component + ".dll"));
    using PEReader reader = new(stream);
    DirectoryEntry header = reader.PEHeaders.CorHeader!.ManagedNativeHeaderDirectory;
    if (header.Size < 4 || reader.GetSectionData(header.RelativeVirtualAddress).GetReader().ReadUInt32() != 0x00525452)
    {
        throw new InvalidDataException($"Missing ReadyToRun header in {component}.");
    }
}

Console.WriteLine("PASS self-contained CoreCLR, ReadyToRun, tiered compilation and Dynamic PGO");
