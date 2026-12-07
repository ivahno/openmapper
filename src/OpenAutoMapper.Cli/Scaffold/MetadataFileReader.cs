using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using OpenAutoMapper.Sql.Schema;

namespace OpenAutoMapper.Cli.Scaffold;

internal sealed record MetadataEntry(string Schema, string Table, MetadataColumn Column, string Location);

internal sealed record MetadataFiles(IReadOnlyList<TableMetadata> Tables, IReadOnlyList<string> Problems, IReadOnlyList<string> Duplicates, int MetadataMarkers);

/// <summary>
/// Reads [assembly: SqlColumn(...)] from C# files by syntax alone (no build). Anything it can't read is a problem,
/// never silently skipped, so a check can't pass on metadata it didn't see.
/// </summary>
internal static class MetadataFileReader
{
    public static MetadataFiles Read(IEnumerable<string> files)
    {
        var entries = new List<MetadataEntry>();
        var problems = new List<string>();
        var markers = 0;
        foreach (var file in files)
        {
            var source = File.ReadAllText(file);
            if (!source.Contains("SqlColumn", StringComparison.Ordinal) && !source.Contains("SqlMetadata", StringComparison.Ordinal))
            {
                continue;
            }

            var tree = CSharpSyntaxTree.ParseText(source, path: file);
            foreach (var list in tree.GetRoot().DescendantNodes().OfType<AttributeListSyntax>().Where(l => l.Target?.Identifier.IsKind(SyntaxKind.AssemblyKeyword) == true))
            {
                foreach (var attribute in list.Attributes)
                {
                    var name = Simple(attribute.Name);
                    if (name is "SqlMetadata" or "SqlMetadataAttribute")
                    {
                        markers++;
                    }

                    if (name is not ("SqlColumn" or "SqlColumnAttribute"))
                    {
                        continue;
                    }

                    var location = $"{file}({attribute.GetLocation().GetLineSpan().StartLinePosition.Line + 1})";
                    var arguments = attribute.ArgumentList?.Arguments ?? default;
                    var positional = arguments.Where(a => a.NameEquals is null).Select(a => Text(a.Expression)).ToList();
                    if (positional.Count != 4 || positional.Any(p => p is null))
                    {
                        problems.Add($"{location}: SqlColumn needs four string literals (schema, table, column, type).");
                        continue;
                    }

                    var nullable = false;
                    foreach (var named in arguments.Where(a => a.NameEquals is not null))
                    {
                        if (named.NameEquals!.Name.Identifier.ValueText == "IsNullable")
                        {
                            if (named.Expression.IsKind(SyntaxKind.TrueLiteralExpression))
                            {
                                nullable = true;
                            }
                            else if (!named.Expression.IsKind(SyntaxKind.FalseLiteralExpression))
                            {
                                problems.Add($"{location}: IsNullable must be true or false.");
                            }
                        }
                    }

                    entries.Add(new MetadataEntry(positional[0]!, positional[1]!, new MetadataColumn(positional[2]!, positional[3]!, nullable), location));
                }
            }
        }

        var duplicates = entries
            .GroupBy(e => (Schema: e.Schema.ToUpperInvariant(), Table: e.Table.ToUpperInvariant(), Column: e.Column.Column.ToUpperInvariant()))
            .Where(g => g.Count() > 1)
            .Select(g => $"{g.First().Schema}.{g.First().Table}.{g.First().Column.Column} is declared {g.Count()} times: {string.Join(", ", g.Select(e => e.Location))}")
            .ToList();
        var tables = entries
            .GroupBy(e => (Schema: e.Schema.ToUpperInvariant(), Table: e.Table.ToUpperInvariant()))
            .Select(g =>
            {
                var first = g.First();
                return new TableMetadata(first.Schema, first.Table, g.Select(e => e.Column).ToList());
            })
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();
        return new MetadataFiles(tables, problems, duplicates, markers);
    }

    /// <summary>The C# files under <paramref name="directory"/>, without bin and obj.</summary>
    public static IReadOnlyList<string> Files(string directory) =>
        Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p is "bin" or "obj"))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

    private static string Simple(NameSyntax name) => name switch
    {
        QualifiedNameSyntax q => q.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax a => a.Name.Identifier.ValueText,
        SimpleNameSyntax s => s.Identifier.ValueText,
        _ => name.ToString(),
    };

    private static string? Text(ExpressionSyntax expression) =>
        expression is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression) ? literal.Token.ValueText : null;
}
