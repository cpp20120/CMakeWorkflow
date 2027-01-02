#:package Microsoft.CodeAnalysis.CSharp@4.14.0
#:property PublishAot=false
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

// Engineering inventory only. No dependency is introduced into production
// packages. Inputs are tracked source/project files, not command help output.
if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: p18-source-inventory REPOSITORY_ROOT OUTPUT_DIRECTORY");
    return 2;
}

string root = Path.GetFullPath(args[0]);
string output = Path.GetFullPath(args[1]);
_ = Directory.CreateDirectory(output);
string[] tracked = Tracked(root);
List<string> projects = ["project\tkind\tdependency\tversion_or_link"];
List<string> files = ["file\tclassification\tlines\tsha256"];
List<string> routes = ["route\tfile\tline\tmodule\tregistration\tbinding"];
List<string> grammar = ["file\tline\tmember\tkind\tliteral"];
List<string> api = ["file\tline\tcontaining_type\tkind\tsource_header"];
HashSet<string> exported = new(StringComparer.Ordinal)
{
    "CMakeWorkflow.Client", "CMakeWorkflow.Contracts", "CMakeWorkflow.Scripting",
    "CMakeWorkflow.PluginSdk", "CMakeWorkflow.Framework", "CMakeWorkflow.Framework.Mef",
    "CMakeWorkflow.Framework.ServiceBroker"
};
foreach (string path in tracked)
{
    if (!path.StartsWith("src/", StringComparison.Ordinal))
    {
        continue;
    }

    string absolute = Path.Combine(root, path);
    if (path.EndsWith(".csproj", StringComparison.Ordinal))
    {
        XElement project = XDocument.Load(absolute).Root ?? throw new InvalidDataException(path);
        projects.Add(Row(path, "project", "", ""));
        foreach (XElement item in project.Descendants().Where(element =>
                     element.Name.LocalName is "ProjectReference" or "PackageReference" or "FrameworkReference" or "Compile"))
        {
            string? include = (string?)item.Attribute("Include");
            if (include is null)
            {
                continue;
            }

            string value = (string?)item.Attribute("Version") ?? (string?)item.Attribute("Link") ??
                           item.Element("Version")?.Value ?? "";
            projects.Add(Row(path, item.Name.LocalName, include, value));
        }
    }

    if (!path.EndsWith(".cs", StringComparison.Ordinal))
    {
        continue;
    }

    string source = File.ReadAllText(absolute);
    SyntaxTree tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), path);
    CompilationUnitSyntax syntax = tree.GetCompilationUnitRoot();
    if (path is "src/CMakeWorkflow/Commands/CliModules.cs" or "src/CMakeWorkflow/Commands/ComponentBrokerCommand.cs")
    {
        foreach (InvocationExpressionSyntax invocation in syntax.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (invocation.Expression is not MemberAccessExpressionSyntax memberAccess ||
                memberAccess.Name.Identifier.ValueText is not ("AddRoute" or "AddTypedRoute"))
            {
                continue;
            }

            SeparatedSyntaxList<ArgumentSyntax> arguments = invocation.ArgumentList.Arguments;
            ExpressionSyntax name = arguments[0].Expression;
            string[] names = name switch
            {
                LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) =>
                    [literal.Token.ValueText],
                IdentifierNameSyntax identifier when invocation.Ancestors().OfType<ForEachStatementSyntax>()
                    .FirstOrDefault(loop => loop.Identifier.ValueText == identifier.Identifier.ValueText)?.Expression
                    is ImplicitArrayCreationExpressionSyntax array =>
                    [.. array.Initializer.Expressions.OfType<LiteralExpressionSyntax>().Select(literal => literal.Token.ValueText)],
                _ => throw new InvalidDataException("Unresolved route registration: " + invocation)
            };
            if (names.Length == 0)
            {
                throw new InvalidDataException("Empty route registration: " + invocation);
            }

            foreach (string route in names)
            {
                routes.Add(Row(route, path, Line(invocation), ContainingType(invocation),
                    memberAccess.Name.Identifier.ValueText, arguments[1].Expression.NormalizeWhitespace().ToString()));
            }
        }
    }

    string projectName = path.Split('/')[1];
    bool primary = string.Equals(projectName, "CMakeWorkflow", StringComparison.Ordinal);
    bool rawArguments = syntax.DescendantNodes().OfType<ParameterSyntax>().Any(parameter =>
        parameter.Type is ArrayTypeSyntax array && array.ElementType.ToString() == "string" &&
        parameter.Identifier.ValueText is "args" or "arguments");
    bool console = syntax.DescendantNodes().OfType<MemberAccessExpressionSyntax>().Any(access =>
        access.Expression.ToString() is "Console" or "Console.Out" or "Console.Error");
    bool named = Path.GetFileNameWithoutExtension(path).EndsWith("Command", StringComparison.Ordinal);
    // Broad, deliberately conservative source candidate set: retain false
    // positives for manual classification; never count a literal as a
    // qualified capability just because this extractor detected it.
    if (primary || rawArguments || named || console)
    {
        string category = primary ? "cli-project" : rawArguments ? "raw-argument-handler" :
            named ? "command-named-candidate" : "console-output-candidate";
        files.Add(Row(path, category, tree.GetText().Lines.Count.ToString(CultureInfo.InvariantCulture),
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(absolute)))));
        foreach (LiteralExpressionSyntax literal in syntax.DescendantNodes().OfType<LiteralExpressionSyntax>()
                     .Where(node => node.IsKind(SyntaxKind.StringLiteralExpression)))
        {
            string value = literal.Token.ValueText;
            if (value.Length == 0 || value.Length > 120 || value.Contains('\n', StringComparison.Ordinal))
            {
                continue;
            }

            string? kind = literal.Ancestors().TakeWhile(node => node is not MemberDeclarationSyntax).OfType<ConstantPatternSyntax>().Any()
                ? "pattern" : literal.Parent is CaseSwitchLabelSyntax ? "switch" : null;
            if (value.StartsWith('-'))
            {
                kind ??= "option-candidate";
            }

            InvocationExpressionSyntax? invocation = literal.Ancestors().OfType<InvocationExpressionSyntax>().FirstOrDefault();
            if (invocation is not null && invocation.Expression.ToString().Contains("AddRoute", StringComparison.Ordinal))
            {
                kind = "route";
            }

            if (invocation is not null && invocation.Expression.ToString().Contains("AddTypedRoute", StringComparison.Ordinal))
            {
                kind = "typed-route";
            }

            if (kind is null && !value.Any(char.IsWhiteSpace) && literal.Ancestors().Take(3).OfType<BinaryExpressionSyntax>().Any())
            {
                kind = "comparison-candidate";
            }

            if (kind is not null)
            {
                grammar.Add(Row(path, Line(literal), ContainingMember(literal), kind, value));
            }
        }
    }

    if (exported.Contains(projectName))
    {
        foreach (MemberDeclarationSyntax member in syntax.DescendantNodes().OfType<MemberDeclarationSyntax>())
        {
            if (member is NamespaceDeclarationSyntax or FileScopedNamespaceDeclarationSyntax ||
                !Visible(member))
            {
                continue;
            }

            string? header = Header(member, source);
            if (header is not null)
            {
                api.Add(Row(path, Line(member), ContainingType(member), member.Kind().ToString(), header));
            }
        }
    }
}

// Supplemental read-only source evidence for baseline CLI consumers. A
// prefix match identifies a test/infrastructure reference, not proof that
// the scenario covers every option, asserts behavior, or even invokes CLI.
List<string> consumers = ["route\tfile\tline\tevidence_kind\tcontext"];
string[] prefixes = [.. routes.Skip(1).Select(row => row.Split('\t')[0])
    .OrderByDescending(route => route.Count(character => character == ' ')).ThenBy(route => route, StringComparer.Ordinal)];
foreach (string path in tracked.Where(path => path.StartsWith("tests/", StringComparison.Ordinal) ||
             path.StartsWith(".github/", StringComparison.Ordinal) || path.StartsWith("examples/", StringComparison.Ordinal) ||
             path.StartsWith("tools/", StringComparison.Ordinal) || path.StartsWith("benchmarks/", StringComparison.Ordinal)))
{
    if (path.StartsWith("tools/scripts/p18-", StringComparison.Ordinal))
    {
        continue;
    }

    string absolute = Path.Combine(root, path);
    if (path.EndsWith(".cs", StringComparison.Ordinal))
    {
        CompilationUnitSyntax syntax = CSharpSyntaxTree.ParseText(File.ReadAllText(absolute),
            new CSharpParseOptions(LanguageVersion.Preview), path).GetCompilationUnitRoot();
        foreach (SyntaxNode array in syntax.DescendantNodes().Where(node =>
                     node is CollectionExpressionSyntax or InitializerExpressionSyntax))
        {
            IEnumerable<ExpressionSyntax> expressions = array switch
            {
                CollectionExpressionSyntax collection => collection.Elements.OfType<ExpressionElementSyntax>()
                    .Select(element => element.Expression),
                InitializerExpressionSyntax initializer => initializer.Expressions,
                _ => []
            };
            string[] leading = [.. expressions.TakeWhile(expression =>
                    expression is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression))
                .OfType<LiteralExpressionSyntax>().Select(literal => literal.Token.ValueText)];
            string? matched = prefixes.FirstOrDefault(prefix =>
                leading.AsSpan().StartsWith(prefix.Split(' ')));
            if (matched is not null)
            {
                consumers.Add(Row(matched, path, Line(array), "literal-argv-candidate", ContainingMember(array)));
            }
        }
    }
    else if (Path.GetExtension(path) is ".sh" or ".ps1" or ".py" or ".yml" or ".yaml" or ".cmake" or ".md" ||
             Path.GetFileName(path) == "CMakeLists.txt")
    {
        int lineNumber = 0;
        foreach (string line in File.ReadLines(absolute))
        {
            lineNumber++;
            if (!line.Contains("cmakeworkflow", StringComparison.OrdinalIgnoreCase) &&
                !line.Contains("Cli", StringComparison.OrdinalIgnoreCase) &&
                !line.Contains("matrix.executable", StringComparison.Ordinal) &&
                !line.Contains("out/native", StringComparison.Ordinal))
            {
                continue;
            }

            string? matched = prefixes.FirstOrDefault(prefix =>
                line.Contains(" " + prefix + " ", StringComparison.Ordinal) ||
                line.TrimEnd().EndsWith(" " + prefix, StringComparison.Ordinal));
            if (matched is not null)
            {
                consumers.Add(Row(matched, path, lineNumber.ToString(CultureInfo.InvariantCulture),
                    "text-call-candidate", line.Trim()[..Math.Min(line.Trim().Length, 200)]));
            }
        }
    }
}

Write("projects.tsv", projects);
Write("cli-source-candidates.tsv", files);
Write("cli-grammar-evidence.tsv", grammar);
Write("registered-routes.tsv", routes);
Write("test-and-consumer-evidence.tsv", consumers);
Write("public-source-declarations.tsv", api);
Console.WriteLine($"P18 baseline: {routes.Count - 1} registered routes, {projects.Count - 1} project/reference rows, {files.Count - 1} source candidates, {grammar.Count - 1} grammar evidence rows, {api.Count - 1} source declarations, {consumers.Count - 1} test/consumer references.");
return 0;

void Write(string name, List<string> rows) =>
    File.WriteAllText(Path.Combine(output, name), string.Join('\n', rows) + "\n", new UTF8Encoding(false));

static string Row(params string[] fields) => string.Join('\t', fields.Select(field =>
    (field.Length == 0 ? "-" : field).Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\t", "\\t", StringComparison.Ordinal)
        .Replace("\r", "", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)));

static string Line(SyntaxNode node) => (node.GetLocation().GetLineSpan().StartLinePosition.Line + 1)
    .ToString(CultureInfo.InvariantCulture);

static string ContainingType(SyntaxNode node) => string.Join('.', node.Ancestors().OfType<BaseTypeDeclarationSyntax>()
    .Reverse().Select(declaration => declaration.Identifier.ValueText));

static string ContainingMember(SyntaxNode node) =>
    ContainingType(node) + "." + (node.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText ?? "");

static bool Visible(MemberDeclarationSyntax member)
{
    return !member.Ancestors().OfType<BaseTypeDeclarationSyntax>().Any(type =>
               !type.Modifiers.Any(SyntaxKind.PublicKeyword) && !type.Modifiers.Any(SyntaxKind.ProtectedKeyword))
           && (member.Modifiers.Any(SyntaxKind.PublicKeyword) || member.Modifiers.Any(SyntaxKind.ProtectedKeyword) ||
               member.Parent is InterfaceDeclarationSyntax or EnumDeclarationSyntax);
}

static string? Header(MemberDeclarationSyntax member, string source)
{
    int end = member.Span.End;
    switch (member)
    {
        case BaseTypeDeclarationSyntax type when !type.OpenBraceToken.IsMissing:
            end = type.OpenBraceToken.SpanStart;
            break;
        case BaseMethodDeclarationSyntax method:
            end = method.Body?.SpanStart ?? method.ExpressionBody?.SpanStart ?? end;
            break;
        case BasePropertyDeclarationSyntax property:
            end = property.AccessorList?.SpanStart ?? (property as PropertyDeclarationSyntax)?.ExpressionBody?.SpanStart ?? end;
            break;
        default:
            break;
    }

    string suffix = member is BasePropertyDeclarationSyntax { AccessorList: { } accessors }
        ? " { " + string.Join("; ", accessors.Accessors.Select(accessor =>
            string.Join(' ', accessor.Modifiers.Select(modifier => modifier.Text).Append(accessor.Keyword.Text)))) + "; }"
        : "";
    return end < member.SpanStart
        ? null
        : string.Join(' ', source[member.SpanStart..end].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) + suffix;
}

static string[] Tracked(string root)
{
    ProcessStartInfo start = new("git") { WorkingDirectory = root, RedirectStandardOutput = true, UseShellExecute = false };
    start.ArgumentList.Add("ls-files");
    start.ArgumentList.Add("-z");
    using Process process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start git.");
    string result = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    return process.ExitCode != 0
        ? throw new InvalidOperationException("git ls-files failed.")
        : [.. result.Split('\0', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal)];
}
