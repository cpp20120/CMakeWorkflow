using System.Text;
using System.Text.Json;
using CMakeWorkflow.LoreSnapshots;

if (args.Length == 0)
{
    Console.Error.WriteLine("Usage: capture <store> <source> <path>... | inspect <store> <id> | restore <store> <id> <destination> | self-test");
    return 2;
}

try
{
    switch (args[0])
    {
        case "capture" when args.Length >= 4:
            Console.WriteLine(new LoreSnapshotStore(args[1]).Capture(args[2], args[3..]));
            break;
        case "inspect" when args.Length == 3:
            Console.WriteLine(JsonSerializer.Serialize(
                new LoreSnapshotStore(args[1]).Inspect(args[2])));
            break;
        case "restore" when args.Length == 4:
            new LoreSnapshotStore(args[1]).Materialize(args[2], args[3]);
            Console.WriteLine("Materialized " + args[2]);
            break;
        case "self-test" when args.Length == 1:
            SelfTest();
            Console.WriteLine("Lore snapshot POC: capture, persistence, restore, immutability, checks and path policy passed.");
            break;
        default:
            throw new ArgumentException("Invalid arguments.");
    }
    return 0;
}
// Command-line boundary: report failures as a nonzero exit code, including unexpected failures.
#pragma warning disable CA1031
catch (Exception ex)
{
    Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
    return 1;
}
#pragma warning restore CA1031

static void SelfTest()
{
    string tmp = Path.Combine(Path.GetTempPath(), "cmwf-lore-" + Guid.NewGuid().ToString("N"));
    string source = Path.Combine(tmp, "source");
    string store = Path.Combine(tmp, "store");
    _ = Directory.CreateDirectory(Path.Combine(source, "include"));
    byte[] binary = [0, 1, 255, 23, 0, 200];
    try
    {
        File.WriteAllText(Path.Combine(source, "main.cpp"), "int main(){return 1;}\n");
        File.WriteAllText(Path.Combine(source, "include", "lib.hpp"), "#pragma once\n");
        File.WriteAllBytes(Path.Combine(source, "asset.bin"), binary);
        LoreSnapshotStore service = new(store);
        string[] paths = ["main.cpp", "include/lib.hpp", "asset.bin"];

        string first = service.Capture(source, paths);
        string same = service.Capture(source, ["asset.bin", "main.cpp", "include/lib.hpp"]);
        Check(first == same, "Identical selected files must have the same snapshot ID.");

        File.WriteAllText(Path.Combine(source, "main.cpp"), "int main(){return 2;}\n");
        string second = new LoreSnapshotStore(store).Capture(source, paths);
        Check(first != second, "Modified files must produce a different snapshot ID.");

        // Every call opens and closes a disk-backed Lore handle: this tests reopening.
        LoreSnapshotStore restarted = new(store);
        string one = Path.Combine(tmp, "restore-one");
        string two = Path.Combine(tmp, "restore-two");
        restarted.Materialize(first, one);
        restarted.Materialize(second, two);
        Check(File.ReadAllText(Path.Combine(one, "main.cpp")) == "int main(){return 1;}\n",
            "Old snapshot must not be affected by a modified working tree.");
        Check(File.ReadAllText(Path.Combine(two, "main.cpp")) == "int main(){return 2;}\n",
            "New snapshot must contain changed source.");
        Check(File.ReadAllBytes(Path.Combine(one, "asset.bin")).AsSpan().SequenceEqual(binary),
            "Binary content must be lossless.");
        Check(restarted.Inspect(first).Files.Length == paths.Length, "All selected paths must survive restore.");

        ExpectFailure(() => restarted.Capture(source, ["../outside"]), "Traversal selection");
        ExpectFailure(() => restarted.Capture(source, ["main.cpp", "MAIN.CPP"]), "Cross-platform case collision");
        ExpectFailure(() => restarted.Materialize(first, one), "Overwrite protection");
        ExpectFailure(() => restarted.Inspect(new string('0', 64)), "Unknown manifest");

        // Losing the physical store must not silently create an empty replacement
        // while published logical snapshots still reference its data.
        string orphanStore = Path.Combine(tmp, "orphan-store");
        string orphanManifests = Path.Combine(orphanStore, "manifests");
        _ = Directory.CreateDirectory(orphanManifests);
        File.Copy(Path.Combine(store, "manifests", first + ".json"),
            Path.Combine(orphanManifests, first + ".json"));
        File.Copy(Path.Combine(store, "manifests", first + ".lore.json"),
            Path.Combine(orphanManifests, first + ".lore.json"));
        ExpectFailure(() => new LoreSnapshotStore(orphanStore).Capture(source, paths),
            "Missing Lore store with existing manifests");
        ExpectFailure(() => new LoreSnapshotStore(orphanStore).Materialize(first, Path.Combine(tmp, "orphan-restore")),
            "Restore must not initialize missing Lore store");

        string manifest = Path.Combine(store, "manifests", first + ".json");
        File.AppendAllText(manifest, "\n", Encoding.UTF8);
        ExpectFailure(() => restarted.Inspect(first), "Corrupt manifest detection");
    }
    finally
    {
        if (Directory.Exists(tmp))
        {
            Directory.Delete(tmp, recursive: true);
        }
    }
}

static void Check(bool ok, string message)
{
    if (!ok)
    {
        throw new InvalidOperationException(message);
    }
}

static void ExpectFailure(Action action, string name)
{
    try
    {
        action();
    }
    catch (Exception e) when (e is InvalidDataException or IOException or ArgumentException)
    {
        return;
    }
    throw new InvalidOperationException($"Expected failure was not observed: {name}");
}
