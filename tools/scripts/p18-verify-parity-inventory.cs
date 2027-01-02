using System.Globalization;

// Engineering-only gate over the frozen P17 source-route manifest and the
// reviewed P18 capability matrix. Never infer parity from source literals.
if (args is not ([string] or [string, "--require-audit" or "--require-parity"]))
{
    Console.Error.WriteLine("Usage: p18-verify-parity-inventory INVENTORY_DIR [--require-audit|--require-parity]");
    return 2;
}

string directory = Path.GetFullPath(args[0]);
bool requireAudit = args.Length == 2;
bool requireParity = args is [_, "--require-parity"];
string[][] routeRows = Read("registered-routes.tsv",
    ["route", "file", "line", "module", "registration", "binding"]);
string[][] coverageRows = Read("route-coverage.tsv",
    ["route", "source", "module", "semantic_review", "capability_ids"]);
string[][] capabilityRows = Read("capabilities.tsv",
    ["id", "registered_route", "variant", "source", "arguments_and_validation", "result_errors_ownership",
        "application_api_at_baseline", "client_sdk_at_baseline", "mode", "baseline_tests", "parity_required", "status"]);

Dictionary<string, string[]> routes = Unique(routeRows, 0, "registered route");
Dictionary<string, string[]> coverage = Unique(coverageRows, 0, "coverage route");
Dictionary<string, string[]> capabilities = Unique(capabilityRows, 0, "capability ID");
if (!routes.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(coverage.Keys))
{
    throw new InvalidDataException("Coverage must contain exactly the frozen registered routes.");
}

Dictionary<string, List<string>> byRoute = routes.Keys.ToDictionary(route => route,
    _ => new List<string>(), StringComparer.Ordinal);
foreach (string[] capability in capabilities.Values)
{
    if (!byRoute.TryGetValue(capability[1], out List<string>? ids))
    {
        throw new InvalidDataException("Capability has no registered source route: " + capability[0]);
    }

    if (capability[11] is not ("PENDING" or "QUALIFIED"))
    {
        throw new InvalidDataException("Unknown parity status: " + capability[0]);
    }

    // Final parity assertions must reference an exact qualified commit/CI
    // and a concrete named scenario; this field begins as the planned test.
    // The test implementation and its evidence remain manually reviewable.
    if (capability[11] == "QUALIFIED" &&
        (!capability[10].Contains("evidence:", StringComparison.Ordinal) ||
         !capability[10].Contains("https://", StringComparison.Ordinal)))
    {
        throw new InvalidDataException("Qualified capability lacks concrete evidence: " + capability[0]);
    }

    ids.Add(capability[0]);
}

int pendingRoutes = 0;
foreach ((string route, string[] row) in coverage)
{
    if (row[1] != routes[route][1] + ":" + routes[route][2] || row[2] != routes[route][3])
    {
        throw new InvalidDataException("Coverage provenance mismatch: " + route);
    }

    string[] ids = row[4] == "-" ? [] : row[4].Split(',');
    bool reviewed = row[3] == "audited";
    if (row[3] is not ("audited" or "pending") ||
        !ids.ToHashSet(StringComparer.Ordinal).SetEquals(byRoute[route]) || ids.Length != byRoute[route].Count ||
        (reviewed && ids.Length == 0))
    {
        throw new InvalidDataException("Coverage/leaf evidence mismatch: " + route);
    }

    if (!reviewed)
    {
        pendingRoutes++;
    }
}

if (requireAudit)
{
    string[][] candidateRows = Read("cli-source-candidates.tsv", ["file", "classification", "lines", "sha256"]);
    string[][] dispositionRows = Read("candidate-disposition.tsv", ["file", "disposition", "reason"]);
    Dictionary<string, string[]> dispositions = Unique(dispositionRows, 0, "source disposition");
    if (!candidateRows.Select(row => row[0]).ToHashSet(StringComparer.Ordinal).SetEquals(dispositions.Keys))
    {
        throw new InvalidDataException("Every conservative source candidate must receive an explicit disposition.");
    }

    string grammar = File.ReadAllText(Path.Combine(directory, "capabilities.tsv")) +
                     File.ReadAllText(Path.Combine(directory, "shared-grammar.tsv"));
    string[][] optionRows = Read("cli-grammar-evidence.tsv", ["file", "line", "member", "kind", "literal"]);
    List<string> missingOptions = [];
    foreach (string[] option in optionRows)
    {
        if (option[3] != "option-candidate" || !IsOption(option[4]) ||
            dispositions[option[0]][1] is not ("cli-primary" or "cli-secondary" or "essential-entrypoint-and-dispatch"))
        {
            continue;
        }

        if (!ContainsOption(grammar, option[4]) && !missingOptions.Contains(option[4], StringComparer.Ordinal))
        {
            missingOptions.Add(option[4]);
        }
    }

    if (missingOptions.Count != 0)
    {
        throw new InvalidDataException("Unreconciled source option spellings: " + string.Join(", ", missingOptions));
    }

    // These are syntax evidence and file disposition gates, not a proof
    // of semantic completeness or SDK equivalence by themselves.
    Console.WriteLine("All conservative source candidates classified; option literal spelling reconciliation PASS.");
}

int pendingCapabilities = capabilities.Values.Count(row => row[11] != "QUALIFIED");
Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
    $"Inventory integrity PASS: {routes.Count} registered routes, {routes.Count - pendingRoutes} semantically reviewed, {capabilities.Count} capability rows, {pendingCapabilities} pending parity."));
if ((requireAudit && pendingRoutes != 0) || (requireParity && pendingCapabilities != 0))
{
    Console.Error.WriteLine("Required audit/parity gate blocked: unresolved route review or capability parity.");
    return 1;
}

return 0;

string[][] Read(string name, string[] columns)
{
    string[][] rows = [.. File.ReadAllLines(Path.Combine(directory, name)).Select(line => line.Split('\t'))];
    return rows.Length == 0 || !rows[0].SequenceEqual(columns, StringComparer.Ordinal) ||
           rows.Skip(1).Any(row => row.Length != columns.Length || row.Any(string.IsNullOrWhiteSpace))
        ? throw new InvalidDataException("Missing or malformed inventory columns/rows: " + name)
        : rows[1..];
}

static Dictionary<string, string[]> Unique(string[][] rows, int key, string kind)
{
    Dictionary<string, string[]> result = new(StringComparer.Ordinal);
    foreach (string[] row in rows)
    {
        if (!result.TryAdd(row[key], row))
        {
            throw new InvalidDataException("Duplicate " + kind + ": " + row[key]);
        }
    }

    return result;
}


static bool IsOption(string literal) => literal.Length > 2 && literal.StartsWith("--", StringComparison.Ordinal) &&
    char.IsAsciiLetter(literal[2]) && literal.AsSpan(3).ToArray().All(character => char.IsAsciiLetterOrDigit(character) || character == '-');

static bool ContainsOption(string source, string option)
{
    int position = 0;
    while ((position = source.IndexOf(option, position, StringComparison.Ordinal)) >= 0)
    {
        int end = position + option.Length;
        if (end == source.Length || (!char.IsAsciiLetterOrDigit(source[end]) && source[end] != '-'))
        {
            return true;
        }

        position = end;
    }

    return false;
}
