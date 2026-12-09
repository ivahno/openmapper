using System.Buffers;
using System.Text;
using System.Text.Json;

namespace OpenAutoMapper.OData.Json;

/// <summary>The service document and <c>$metadata</c> (CSDL) of a set of entity sets, from the generated fragments.</summary>
internal static class ODataMetadata
{
    /// <summary>
    /// CSDL: enum and entity types once each (also those only reachable by navigation), one Schema per namespace, and
    /// the entity container in the namespace of the first entity set.
    /// </summary>
    public static string ComposeCsdl(IReadOnlyList<(string Name, ODataEntityType Type)> sets)
    {
        var types = new List<ODataEntityType>();
        void Add(ODataEntityType t)
        {
            if (types.Exists(x => x.FullName == t.FullName))
            {
                return;
            }

            types.Add(t);
            foreach (var n in t.Navigations)
            {
                Add(n.Target);
            }
        }

        foreach (var (_, t) in sets)
        {
            Add(t);
        }

        var enums = new List<ODataEnumType>();
        foreach (var t in types)
        {
            foreach (var e in t.Enums)
            {
                if (!enums.Exists(x => x.FullName == e.FullName))
                {
                    enums.Add(e);
                }
            }
        }

        var containerNamespace = sets.Count > 0 ? sets[0].Type.Namespace : types.FirstOrDefault()?.Namespace ?? "Default";
        var namespaces = types.Select(t => t.Namespace)
            .Concat(enums.Select(e => e.FullName[..e.FullName.LastIndexOf('.')]))
            .Append(containerNamespace)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n")
          .Append("<edmx:Edmx Version=\"4.0\" xmlns:edmx=\"http://docs.oasis-open.org/odata/ns/edmx\">\n")
          .Append("  <edmx:DataServices>\n");
        foreach (var ns in namespaces)
        {
            sb.Append("    <Schema Namespace=\"").Append(Escape(ns)).Append("\" xmlns=\"http://docs.oasis-open.org/odata/ns/edm\">\n");
            foreach (var e in enums)
            {
                if (e.FullName == ns + "." + e.Name)
                {
                    AppendFragment(sb, e.Csdl);
                }
            }

            foreach (var t in types)
            {
                if (t.Namespace == ns)
                {
                    AppendFragment(sb, t.Csdl);
                }
            }

            if (ns == containerNamespace)
            {
                AppendContainer(sb, sets);
            }

            sb.Append("    </Schema>\n");
        }

        sb.Append("  </edmx:DataServices>\n</edmx:Edmx>\n");
        return sb.ToString();
    }

    /// <summary>
    /// A type's CSDL element on lines of its own, at the schema's indentation. The generator writes it unindented and
    /// without a final line break; any indentation all its lines share is replaced, so nested lines keep theirs.
    /// </summary>
    private static void AppendFragment(StringBuilder sb, string csdl)
    {
        var lines = csdl.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var common = int.MaxValue;
        foreach (var line in lines)
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                common = Math.Min(common, line.Length - line.TrimStart().Length);
            }
        }

        foreach (var line in lines)
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                sb.Append("      ").Append(line, common, line.Length - common).Append('\n');
            }
        }
    }

    private static void AppendContainer(StringBuilder sb, IReadOnlyList<(string Name, ODataEntityType Type)> sets)
    {
        sb.Append("      <EntityContainer Name=\"Container\">\n");
        foreach (var (name, t) in sets)
        {
            sb.Append("        <EntitySet Name=\"").Append(Escape(name)).Append("\" EntityType=\"").Append(Escape(t.FullName)).Append('"');
            var bindings = new List<(ODataNavigation Navigation, string Target)>();
            foreach (var n in t.Navigations)
            {
                var target = sets.FirstOrDefault(s => s.Type.FullName == n.Target.FullName).Name;
                if (target is not null)
                {
                    bindings.Add((n, target));
                }
            }

            if (bindings.Count == 0)
            {
                sb.Append("/>\n");
                continue;
            }

            sb.Append(">\n");
            foreach (var (n, target) in bindings)
            {
                sb.Append("          <NavigationPropertyBinding Path=\"").Append(Escape(n.Name)).Append("\" Target=\"").Append(Escape(target)).Append("\"/>\n");
            }

            sb.Append("        </EntitySet>\n");
        }

        sb.Append("      </EntityContainer>\n");
    }

    private static string Escape(string s) => s.Replace("&", "&amp;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal)
        .Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);

    /// <summary><c>{"@odata.context":"…/$metadata","value":[{"name","kind":"EntitySet","url"}…]}</c>.</summary>
    public static void WriteServiceDocument(IBufferWriter<byte> output, string serviceRoot, IReadOnlyList<(string Name, ODataEntityType Type)> sets)
    {
        using var w = new Utf8JsonWriter(output);
        w.WriteStartObject();
        w.WriteString(ODataJson.Context, serviceRoot + "/$metadata");
        w.WriteStartArray(ODataJson.Value);
        foreach (var (name, _) in sets)
        {
            w.WriteStartObject();
            w.WriteString("name", name);
            w.WriteString("kind", "EntitySet");
            w.WriteString("url", name);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();
        w.Flush();
    }
}
