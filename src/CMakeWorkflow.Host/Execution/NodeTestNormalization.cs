using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using CMakeWorkflow.Contracts.Node;

namespace CMakeWorkflow.Host.Execution;

internal static class NodeTestNormalization
{
    internal static async Task<byte[]> NormalizeAsync(string path, NodeTestReportFormat format, string sha256,
        bool succeeded, CancellationToken cancellationToken)
    {
        await using FileStream stream = File.OpenRead(path);
        if (stream.Length is < 1 or > 16 * 1024 * 1024)
        {
            throw new InvalidDataException("Test or coverage report is empty or exceeds 16 MiB.");
        }
        byte[] bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, cancellationToken);
        if (format == NodeTestReportFormat.Discovery)
        {
            NodeTestDiscovery plan = JsonSerializer.Deserialize(bytes, NodeWorkflowJson.Default.NodeTestDiscovery)
                ?? throw new InvalidDataException("A test discovery plan is required.");
            bool invalidDiscovery = !succeeded || plan.SchemaVersion != 1 || plan.Tests.IsDefault || plan.Tests.Length > 20_000 ||
                plan.Tests.Any(test => test is null || string.IsNullOrWhiteSpace(test.Id) ||
                    string.IsNullOrWhiteSpace(test.Suite) || string.IsNullOrWhiteSpace(test.Name) || test.Line is < 1) ||
                plan.Tests.DistinctBy(test => test.Id, StringComparer.Ordinal).Count() != plan.Tests.Length;
            return invalidDiscovery
                ? throw new InvalidDataException("Invalid test discovery evidence.")
                : JsonSerializer.SerializeToUtf8Bytes(plan, NodeWorkflowJson.Default.NodeTestDiscovery);
        }
        if (format is NodeTestReportFormat.Lcov or NodeTestReportFormat.Istanbul)
        {
            ImmutableArray<NodeCoverageEntry> coverage = format == NodeTestReportFormat.Lcov ? ReadLcov(bytes) : ReadIstanbul(bytes);
            return JsonSerializer.SerializeToUtf8Bytes(new NodeCoverageEvidence(1, sha256, coverage),
                NodeWorkflowJson.Default.NodeCoverageEvidence);
        }

        ImmutableArray<NodeTestCase> tests = format switch
        {
            NodeTestReportFormat.Structured => Structured(bytes),
            NodeTestReportFormat.JUnit => JUnit(bytes),
            NodeTestReportFormat.NodeTap => Tap(bytes),
            NodeTestReportFormat.JestJson => Jest(bytes),
            NodeTestReportFormat.PlaywrightJson => Playwright(bytes),
            NodeTestReportFormat.Lcov or NodeTestReportFormat.Istanbul or NodeTestReportFormat.Discovery =>
                throw new InvalidOperationException("Discovery and coverage have separate contracts."),
            _ => throw new InvalidDataException("Unsupported Node.js test report format.")
        };
        bool invalid = tests.IsDefault || tests.Length > 20_000 ||
            tests.Any(test => test is null || string.IsNullOrWhiteSpace(test.Id) || test.Attempt < 1 || !Enum.IsDefined(test.Outcome) ||
                test.DurationSeconds is < 0 || (test.DurationSeconds is { } duration && !double.IsFinite(duration))) ||
            tests.DistinctBy(test => (test.Id, test.Attempt)).Count() != tests.Length;
        return invalid
            ? throw new InvalidDataException("Invalid or duplicate test identities, attempts or outcomes.")
            : succeeded && tests.GroupBy(test => test.Id, StringComparer.Ordinal).Any(attempts =>
            attempts.MaxBy(test => test.Attempt)!.Outcome is not (NodeTestOutcome.Passed or NodeTestOutcome.Skipped or NodeTestOutcome.Disabled))
            ? throw new InvalidDataException("A successful test process contradicts its final reported outcomes.")
            : JsonSerializer.SerializeToUtf8Bytes(new NodeTestEvidence(1, sha256, format, succeeded, tests),
                NodeWorkflowJson.Default.NodeTestEvidence);
    }

    private static ImmutableArray<NodeTestCase> Structured(byte[] bytes)
    {
        NodeExternalTestReport document = JsonSerializer.Deserialize(bytes, NodeWorkflowJson.Default.NodeExternalTestReport)
            ?? throw new InvalidDataException("Expected a structured test report.");
        return document.SchemaVersion == 1 ? document.Cases : throw new InvalidDataException("Unsupported structured test schema.");
    }

    private static ImmutableArray<NodeTestCase> JUnit(byte[] bytes)
    {
        using MemoryStream input = new(bytes);
        using XmlReader reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = 16 * 1024 * 1024,
            XmlResolver = null
        });
        XElement root = XDocument.Load(reader).Root ?? throw new InvalidDataException("Missing JUnit root.");
        return root.Name.LocalName is not ("testsuites" or "testsuite") ?
            throw new InvalidDataException("Invalid JUnit root.") : [.. root.Descendants().Where(item => item.Name.LocalName == "testcase").Select(item =>
        {
            string suite = (string?)item.Attribute("classname") ?? (string?)item.Parent?.Attribute("name") ?? "";
            string name = (string?)item.Attribute("name") ?? throw new InvalidDataException("JUnit test case has no name.");
            XElement? outcome = item.Elements().FirstOrDefault(element => element.Name.LocalName is "failure" or "error" or "skipped");
            NodeTestOutcome state = outcome?.Name.LocalName switch
            {
                "failure" => NodeTestOutcome.Failed,
                "error" => NodeTestOutcome.InfrastructureFailure,
                "skipped" => NodeTestOutcome.Skipped,
                _ => NodeTestOutcome.Passed
            };
            return new NodeTestCase(suite + "/" + name, suite, name, state,
                DurationSeconds: Number((string?)item.Attribute("time")), Message: (string?)outcome?.Attribute("message") ?? outcome?.Value,
                Source: (string?)item.Attribute("file"), Line: Integer((string?)item.Attribute("line")));
        })];
    }

    private static ImmutableArray<NodeTestCase> Tap(byte[] bytes)
    {
        using StringReader input = new(Encoding.UTF8.GetString(bytes));
        if (input.ReadLine()?.TrimStart('\ufeff') != "TAP version 13")
        {
            throw new InvalidDataException("Expected Node.js TAP version 13.");
        }

        List<NodeTestCase> tests = [];
        int? plan = null;
        while (input.ReadLine() is { } line)
        {
            if (line.StartsWith("Bail out!", StringComparison.Ordinal))
            {
                throw new InvalidDataException("TAP runner bailed out.");
            }
            if (line.StartsWith("1..", StringComparison.Ordinal))
            {
                plan = Integer(line[3..].Split(' ')[0]);
            }
            bool failed = line.StartsWith("not ok ", StringComparison.Ordinal);
            if (!failed && !line.StartsWith("ok ", StringComparison.Ordinal))
            {
                continue;
            }

            string[] parts = line[(failed ? 7 : 3)..].Split(" - ", 2, StringSplitOptions.None);
            if (parts.Length != 2 || Integer(parts[0]) != tests.Count + 1)
            {
                throw new InvalidDataException("Invalid TAP result sequence.");
            }
            string name = parts[1];
            NodeTestOutcome outcome = name.Contains("# SKIP", StringComparison.OrdinalIgnoreCase) ? NodeTestOutcome.Skipped :
                name.Contains("# TODO", StringComparison.OrdinalIgnoreCase) ? NodeTestOutcome.Disabled :
                failed ? NodeTestOutcome.Failed : NodeTestOutcome.Passed;
            tests.Add(new(parts[0] + ":" + name, "", name, outcome));
        }
        return plan == tests.Count ? [.. tests] : throw new InvalidDataException("TAP results do not match the declared plan.");
    }

    private static ImmutableArray<NodeTestCase> Jest(byte[] bytes)
    {
        using JsonDocument document = JsonDocument.Parse(bytes);
        return [.. document.RootElement.GetProperty("testResults").EnumerateArray().SelectMany(suite =>
        {
            string file = Text(suite, "name") ?? "";
            return suite.GetProperty("assertionResults").EnumerateArray().Select(test =>
            {
                string name = Text(test, "title") ?? throw new InvalidDataException("Missing Jest/Vitest test name.");
                string id = Text(test, "fullName") ?? name;
                string status = Text(test, "status") ?? "";
                string? failure = test.TryGetProperty("failureMessages", out JsonElement messages)
                    ? string.Join("\n", messages.EnumerateArray().Select(item => item.GetString())) : null;
                return new NodeTestCase(file + "/" + id, file, name, status switch
                {
                    "passed" => NodeTestOutcome.Passed,
                    "failed" => NodeTestOutcome.Failed,
                    "pending" or "skipped" => NodeTestOutcome.Skipped,
                    "todo" or "disabled" => NodeTestOutcome.Disabled,
                    _ => throw new InvalidDataException("Unsupported Jest/Vitest result state.")
                }, DurationSeconds: Milliseconds(test), Message: failure, Source: file);
            });
        })];
    }

    private static ImmutableArray<NodeTestCase> Playwright(byte[] bytes)
    {
        using JsonDocument document = JsonDocument.Parse(bytes);
        List<NodeTestCase> results = [];
        foreach (JsonElement suite in document.RootElement.GetProperty("suites").EnumerateArray())
        {
            ReadSuite(suite, "");
        }
        return [.. results];

        void ReadSuite(JsonElement suite, string parent)
        {
            string title = parent + "/" + Text(suite, "title");
            foreach (JsonElement spec in Array(suite, "specs"))
            {
                string name = Text(spec, "title") ?? throw new InvalidDataException("Missing Playwright spec title.");
                foreach (JsonElement test in spec.GetProperty("tests").EnumerateArray())
                {
                    string id = (Text(spec, "id") ?? (title + "/" + name)) + "/" + Text(test, "projectName");
                    int attempt = 0;
                    foreach (JsonElement result in test.GetProperty("results").EnumerateArray())
                    {
                        NodeTestOutcome outcome = Text(result, "status") switch
                        {
                            "passed" => NodeTestOutcome.Passed,
                            "failed" => NodeTestOutcome.Failed,
                            "timedOut" => NodeTestOutcome.TimedOut,
                            "skipped" => NodeTestOutcome.Skipped,
                            "interrupted" => NodeTestOutcome.Canceled,
                            _ => throw new InvalidDataException("Unsupported Playwright result state.")
                        };
                        results.Add(new(id, title, name, outcome, ++attempt, Milliseconds(result),
                            result.TryGetProperty("error", out JsonElement error) ? Text(error, "message") : null,
                            Text(spec, "file"), spec.TryGetProperty("line", out JsonElement line) ? line.GetInt32() : null));
                    }
                }
            }

            foreach (JsonElement child in Array(suite, "suites"))
            {
                ReadSuite(child, title);
            }
        }
    }

    private static ImmutableArray<NodeCoverageEntry> ReadIstanbul(byte[] bytes)
    {
        using JsonDocument document = JsonDocument.Parse(bytes);
        ImmutableArray<NodeCoverageEntry>.Builder entries = ImmutableArray.CreateBuilder<NodeCoverageEntry>();
        foreach (JsonProperty file in document.RootElement.EnumerateObject())
        {
            JsonElement value = file.Value;
            string source = value.GetProperty("path").GetString() ?? throw new InvalidDataException("Missing coverage source.");
            JsonElement counts = value.GetProperty("s");
            Dictionary<int, long?> lines = [];
            foreach (JsonProperty statement in value.GetProperty("statementMap").EnumerateObject())
            {
                int line = statement.Value.GetProperty("start").GetProperty("line").GetInt32();
                long? hits = counts.TryGetProperty(statement.Name, out JsonElement count) ? count.GetInt64() : null;
                if (line < 1 || hits is < 0)
                {
                    throw new InvalidDataException("Invalid JavaScript statement coverage.");
                }
                lines[line] = hits is null ? lines.GetValueOrDefault(line) : Math.Max(hits.Value, lines.GetValueOrDefault(line) ?? 0);
            }
            foreach ((int line, long? hits) in lines.OrderBy(item => item.Key))
            {
                entries.Add(new(source, line, hits));
            }
            JsonElement branchHits = value.GetProperty("b");
            foreach (JsonProperty branch in value.GetProperty("branchMap").EnumerateObject())
            {
                JsonElement[] countsByBranch = branchHits.TryGetProperty(branch.Name, out JsonElement hits)
                    ? [.. hits.EnumerateArray()] : [];
                int index = 0;
                foreach (JsonElement location in branch.Value.GetProperty("locations").EnumerateArray())
                {
                    int line = location.GetProperty("start").GetProperty("line").GetInt32();
                    long? count = index < countsByBranch.Length ? countsByBranch[index].GetInt64() : null;
                    if (line < 1 || count is < 0)
                    {
                        throw new InvalidDataException("Invalid JavaScript branch coverage.");
                    }
                    entries.Add(new(source, line, count, branch.Name + ":" + index.ToString(CultureInfo.InvariantCulture)));
                    index++;
                }
            }
        }
        return entries.ToImmutable();
    }

    private static IEnumerable<JsonElement> Array(JsonElement node, string key)
    {
        if (node.TryGetProperty(key, out JsonElement value))
        {
            foreach (JsonElement element in value.EnumerateArray())
            {
                yield return element;
            }
        }
    }

    private static ImmutableArray<NodeCoverageEntry> ReadLcov(byte[] bytes)
    {
        using StringReader input = new(Encoding.UTF8.GetString(bytes));
        List<NodeCoverageEntry> entries = [];
        string? source = null;
        int records = 0;
        while (input.ReadLine() is { } line)
        {
            if (line.StartsWith("SF:", StringComparison.Ordinal))
            {
                source = line[3..];
            }
            else if (line.StartsWith("DA:", StringComparison.Ordinal) || line.StartsWith("BRDA:", StringComparison.Ordinal))
            {
                bool branch = line.StartsWith("BRDA:", StringComparison.Ordinal);
                string[] fields = line[(branch ? 5 : 3)..].Split(',');
                if (source is null || fields.Length < (branch ? 4 : 2) ||
                    Integer(fields[0]) is not > 0)
                {
                    throw new InvalidDataException("Invalid LCOV coverage entry.");
                }
                string value = branch ? fields[3] : fields[1];
                long? hits = value == "-" && branch ? null : long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long total)
                    ? total : throw new InvalidDataException("Invalid LCOV hit count.");
                entries.Add(new(source, Integer(fields[0])!.Value, hits, branch ? fields[1] + ":" + fields[2] : null));
            }
            else if (line == "end_of_record" && source is not null)
            {
                source = null;
                records++;
            }
        }
        return records > 0 && source is null ? [.. entries] : throw new InvalidDataException("LCOV input is missing a source record or is incomplete.");
    }

    private static string? Text(JsonElement node, string key) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static double? Milliseconds(JsonElement node) => node.TryGetProperty("duration", out JsonElement value) &&
        value.ValueKind == JsonValueKind.Number ? value.GetDouble() / 1000 : null;

    private static double? Number(string? value) => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double result)
        ? result : null;

    private static int? Integer(string? value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int result)
        ? result : null;
}
