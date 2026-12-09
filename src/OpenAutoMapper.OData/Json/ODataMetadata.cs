using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.OData.Json;

/// <summary>The service document and <c>$metadata</c> (CSDL) of a set of entity sets, composed from their member tables.</summary>
internal static class ODataMetadata
{
    /// <summary>
    /// CSDL: each entity set's type and each enum type its members use, once each, one Schema per namespace, and the
    /// entity container in the namespace of the first entity set. Every navigation leads to a mapped type (the service
    /// checks it before it answers), so the sets' types are all the types.
    /// </summary>
    public static string ComposeCsdl(IReadOnlyList<(string Name, ODataEntityType Type)> sets)
    {
        // Each entity type has its own instance of an enum type it uses: one per full name.
        var enums = new List<(ODataEnumType Type, ValueKind Underlying)>();
        foreach (var (_, t) in sets)
        {
            foreach (var m in t.Members)
            {
                if (m.Enum is { } e && !enums.Exists(x => x.Type.FullName == e.FullName))
                {
                    enums.Add((e, m.Kind));
                }
            }
        }

        var containerNamespace = sets.Count > 0 ? sets[0].Type.Namespace : "Default";
        var namespaces = sets.Select(s => s.Type.Namespace)
            .Concat(enums.Select(e => e.Type.Namespace))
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
            foreach (var (e, underlying) in enums)
            {
                if (e.Namespace == ns)
                {
                    AppendEnumType(sb, e, underlying);
                }
            }

            foreach (var (_, t) in sets)
            {
                if (t.Namespace == ns)
                {
                    AppendEntityType(sb, t);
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

    private static void AppendEnumType(StringBuilder sb, ODataEnumType e, ValueKind underlying)
    {
        sb.Append("      <EnumType Name=\"").Append(Escape(e.Name)).Append("\" UnderlyingType=\"").Append(EdmTypes.Of(underlying)).Append('"');
        sb.Append(e.IsFlags ? " IsFlags=\"true\">\n" : ">\n");
        for (var i = 0; i < e.Names.Length; i++)
        {
            sb.Append("        <Member Name=\"").Append(Escape(e.Names[i])).Append("\" Value=\"").Append(e.Values[i].ToString(CultureInfo.InvariantCulture)).Append("\"/>\n");
        }

        sb.Append("      </EnumType>\n");
    }

    /// <summary>
    /// An EntityType: its key, its properties (<c>Nullable="false"</c> where the C# member can't be null; a decimal has a
    /// variable scale) and its navigations. A single-valued navigation's foreign key is on this type (the dependent), so it
    /// has a ReferentialConstraint (CSDL 4.01 §8.5), and it is nullable when its foreign key is.
    /// </summary>
    private static void AppendEntityType(StringBuilder sb, ODataEntityType t)
    {
        sb.Append("      <EntityType Name=\"").Append(Escape(t.Name)).Append("\">\n        <Key>");
        foreach (var k in t.Key)
        {
            sb.Append("<PropertyRef Name=\"").Append(Escape(t.Members[k].Name)).Append("\"/>");
        }

        sb.Append("</Key>\n");
        foreach (var m in t.Members)
        {
            sb.Append("        <Property Name=\"").Append(Escape(m.Name)).Append("\" Type=\"").Append(Escape(m.EdmType)).Append('"');
            sb.Append(m.Nullable ? "" : " Nullable=\"false\"").Append(m.Kind == ValueKind.Decimal && m.Enum is null ? " Scale=\"variable\"" : "").Append("/>\n");
        }

        foreach (var n in t.Navigations)
        {
            sb.Append("        <NavigationProperty Name=\"").Append(Escape(n.Name)).Append("\" Type=\"");
            if (n.IsCollection)
            {
                sb.Append("Collection(").Append(Escape(n.Target.FullName)).Append(")\"/>\n");
                continue;
            }

            sb.Append(Escape(n.Target.FullName)).Append("\" Nullable=\"").Append(n.ParentKey.Nullable ? "true" : "false").Append("\">\n")
              .Append("          <ReferentialConstraint Property=\"").Append(Escape(n.ParentKey.Name)).Append("\" ReferencedProperty=\"").Append(Escape(n.ChildKey.Name)).Append("\"/>\n")
              .Append("        </NavigationProperty>\n");
        }

        sb.Append("      </EntityType>\n");
    }

    private static void AppendContainer(StringBuilder sb, IReadOnlyList<(string Name, ODataEntityType Type)> sets)
    {
        sb.Append("      <EntityContainer Name=\"Container\">\n");
        foreach (var (name, t) in sets)
        {
            sb.Append("        <EntitySet Name=\"").Append(Escape(name)).Append("\" EntityType=\"").Append(Escape(t.FullName)).Append('"');
            if (t.Navigations.Length == 0)
            {
                sb.Append("/>\n");
                continue;
            }

            sb.Append(">\n");
            foreach (var n in t.Navigations)
            {
                var target = sets.First(s => ReferenceEquals(s.Type, n.Target)).Name;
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
