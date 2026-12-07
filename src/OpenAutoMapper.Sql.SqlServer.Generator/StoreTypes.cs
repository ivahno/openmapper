using System;
using System.Globalization;

using OpenAutoMapper.Sql.Generators;

namespace OpenAutoMapper.Sql.SqlServer.Generator;

/// <summary>A SQL Server type name parsed at build time (mirrors SqlServerStoreType in the runtime).</summary>
internal readonly struct StoreType
{
    private StoreType(string name, string sqlDbType, int size, int precision, int scale)
    {
        Name = name;
        SqlDbType = sqlDbType;
        Size = size;
        Precision = precision;
        Scale = scale;
    }

    public string Name { get; }

    public string SqlDbType { get; }

    public int Size { get; }

    public int Precision { get; }

    public int Scale { get; }

    public static bool TryParse(string? text, out StoreType result)
    {
        result = default;
        if (text is null || text.Trim().Length == 0)
        {
            return false;
        }

        var value = text.Trim().ToLowerInvariant();
        var name = value;
        var args = Array.Empty<string>();
        var open = value.IndexOf('(');
        if (open >= 0)
        {
            if (!value.EndsWith(")", StringComparison.Ordinal))
            {
                return false;
            }

            name = value.Substring(0, open).Trim();
            var inner = value.Substring(open + 1, value.Length - open - 2);
            args = inner.Split(',');
            for (var i = 0; i < args.Length; i++)
            {
                args[i] = args[i].Trim();
            }
        }

        int? Arg(int index, int fallback)
        {
            if (args.Length <= index)
            {
                return fallback;
            }

            if (args[index] == "max")
            {
                return -1;
            }

            return int.TryParse(args[index], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
        }

        string sqlDbType;
        int size = 0, precision = 0, scale = 0;
        switch (name)
        {
            case "bigint": sqlDbType = "BigInt"; break;
            case "int": sqlDbType = "Int"; break;
            case "smallint": sqlDbType = "SmallInt"; break;
            case "tinyint": sqlDbType = "TinyInt"; break;
            case "bit": sqlDbType = "Bit"; break;
            case "decimal":
            case "numeric":
                sqlDbType = "Decimal";
                if (args.Length > 2 || Arg(0, 18) is not { } p || Arg(1, 0) is not { } s || p < 1 || p > 38 || s < 0 || s > p) return false;
                precision = p; scale = s;
                break;
            case "money": sqlDbType = "Money"; break;
            case "smallmoney": sqlDbType = "SmallMoney"; break;
            case "float": sqlDbType = "Float"; break;
            case "real": sqlDbType = "Real"; break;
            case "date": sqlDbType = "Date"; break;
            case "datetime": sqlDbType = "DateTime"; break;
            case "smalldatetime": sqlDbType = "SmallDateTime"; break;
            case "datetime2":
            case "datetimeoffset":
            case "time":
                sqlDbType = name == "datetime2" ? "DateTime2" : name == "time" ? "Time" : "DateTimeOffset";
                if (args.Length > 1 || Arg(0, 7) is not { } sc || sc < 0 || sc > 7) return false;
                scale = sc;
                break;
            case "char":
            case "varchar":
            case "nchar":
            case "nvarchar":
            case "binary":
            case "varbinary":
                sqlDbType = name switch
                {
                    "char" => "Char",
                    "varchar" => "VarChar",
                    "nchar" => "NChar",
                    "nvarchar" => "NVarChar",
                    "binary" => "Binary",
                    _ => "VarBinary",
                };
                if (args.Length > 1 || Arg(0, 1) is not { } sz || sz == 0 || (sz == -1 && name is "char" or "nchar" or "binary")) return false;
                size = sz;
                break;
            case "text": sqlDbType = "Text"; break;
            case "ntext": sqlDbType = "NText"; break;
            case "image": sqlDbType = "Image"; break;
            case "uniqueidentifier": sqlDbType = "UniqueIdentifier"; break;
            case "rowversion":
            case "timestamp": sqlDbType = "Timestamp"; break;
            case "xml": sqlDbType = "Xml"; break;
            default: return false;
        }

        result = new StoreType(name, sqlDbType, size, precision, scale);
        return true;
    }

    /// <summary>Whether a column of this type can be read into / written from the CLR kind.</summary>
    public bool Fits(ClrKind kind, string? enumUnderlying = null)
    {
        switch (Name)
        {
            case "bit": return kind == ClrKind.Boolean;
            case "tinyint": return kind == ClrKind.Byte || (kind == ClrKind.Enum && enumUnderlying == "byte");
            case "smallint": return kind == ClrKind.Int16 || (kind == ClrKind.Enum && enumUnderlying == "short");
            case "int": return kind == ClrKind.Int32 || (kind == ClrKind.Enum && enumUnderlying == "int");
            case "bigint": return kind == ClrKind.Int64 || (kind == ClrKind.Enum && enumUnderlying == "long");
            case "decimal":
            case "numeric":
            case "money":
            case "smallmoney": return kind == ClrKind.Decimal;
            case "float": return kind == ClrKind.Double;
            case "real": return kind == ClrKind.Single;
            case "char":
            case "varchar":
            case "nchar":
            case "nvarchar":
            case "text":
            case "ntext":
            case "xml": return kind == ClrKind.String;
            case "date": return kind == ClrKind.DateTime || kind == ClrKind.DateOnly;
            case "datetime":
            case "datetime2":
            case "smalldatetime": return kind == ClrKind.DateTime;
            case "datetimeoffset": return kind == ClrKind.DateTimeOffset;
            case "time": return kind == ClrKind.TimeSpan || kind == ClrKind.TimeOnly;
            case "uniqueidentifier": return kind == ClrKind.Guid;
            case "binary":
            case "varbinary":
            case "image":
            case "rowversion":
            case "timestamp": return kind == ClrKind.Bytes;
            default: return false;
        }
    }
}
