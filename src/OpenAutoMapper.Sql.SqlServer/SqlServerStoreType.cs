#nullable enable

using System;
using System.Data;
using System.Globalization;

namespace OpenAutoMapper.Sql.SqlServer;

/// <summary>
/// A SQL Server type name parsed into what a <see cref="Microsoft.Data.SqlClient.SqlParameter"/> needs:
/// "varchar(20)" (size 20), "nvarchar(max)" (size -1), "decimal(9,2)" (precision 9, scale 2),
/// "datetime2(3)" (scale 3). Defaults follow SQL Server: decimal(18,0), datetime2(7), char(1).
/// </summary>
public readonly record struct SqlServerStoreType(SqlDbType Type, int Size, byte Precision, byte Scale)
{
    public static SqlServerStoreType Parse(string storeType)
    {
        if (!TryParse(storeType, out var result))
        {
            throw new FormatException($"'{storeType}' is not a SQL Server type this provider supports.");
        }

        return result;
    }

    public static bool TryParse(string? storeType, out SqlServerStoreType result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(storeType))
        {
            return false;
        }

        var text = storeType.Trim().ToLowerInvariant();
        var name = text;
        string[] args = [];
        var open = text.IndexOf('(', StringComparison.Ordinal);
        if (open >= 0)
        {
            if (!text.EndsWith(')'))
            {
                return false;
            }

            name = text[..open].Trim();
            args = text[(open + 1)..^1].Split(',', StringSplitOptions.TrimEntries);
        }

        bool TryArg(int index, int fallback, out int value, bool allowMax = false)
        {
            if (args.Length <= index)
            {
                value = fallback;
                return true;
            }

            if (allowMax && string.Equals(args[index], "max", StringComparison.Ordinal))
            {
                value = -1;
                return true;
            }

            return int.TryParse(args[index], NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        switch (name)
        {
            case "bigint": result = new SqlServerStoreType(SqlDbType.BigInt, 0, 0, 0); return true;
            case "int": result = new SqlServerStoreType(SqlDbType.Int, 0, 0, 0); return true;
            case "smallint": result = new SqlServerStoreType(SqlDbType.SmallInt, 0, 0, 0); return true;
            case "tinyint": result = new SqlServerStoreType(SqlDbType.TinyInt, 0, 0, 0); return true;
            case "bit": result = new SqlServerStoreType(SqlDbType.Bit, 0, 0, 0); return true;
            case "decimal":
            case "numeric":
                if (args.Length > 2
                    || !TryArg(0, 18, out var precision)
                    || !TryArg(1, 0, out var decScale)
                    || precision is < 1 or > 38
                    || decScale < 0
                    || decScale > precision)
                {
                    return false;
                }

                result = new SqlServerStoreType(SqlDbType.Decimal, 0, (byte)precision, (byte)decScale);
                return true;
            case "money": result = new SqlServerStoreType(SqlDbType.Money, 0, 0, 0); return true;
            case "smallmoney": result = new SqlServerStoreType(SqlDbType.SmallMoney, 0, 0, 0); return true;
            case "float": result = new SqlServerStoreType(SqlDbType.Float, 0, 0, 0); return true;
            case "real": result = new SqlServerStoreType(SqlDbType.Real, 0, 0, 0); return true;
            case "date": result = new SqlServerStoreType(SqlDbType.Date, 0, 0, 0); return true;
            case "datetime": result = new SqlServerStoreType(SqlDbType.DateTime, 0, 0, 0); return true;
            case "smalldatetime": result = new SqlServerStoreType(SqlDbType.SmallDateTime, 0, 0, 0); return true;
            case "datetime2":
            case "datetimeoffset":
            case "time":
                if (args.Length > 1 || !TryArg(0, 7, out var timeScale) || timeScale is < 0 or > 7)
                {
                    return false;
                }

                var timeType = name == "datetime2" ? SqlDbType.DateTime2 : name == "time" ? SqlDbType.Time : SqlDbType.DateTimeOffset;
                result = new SqlServerStoreType(timeType, 0, 0, (byte)timeScale);
                return true;
            case "char":
            case "varchar":
            case "nchar":
            case "nvarchar":
            case "binary":
            case "varbinary":
                var allowMax = name is "varchar" or "nvarchar" or "varbinary";
                if (args.Length > 1 || !TryArg(0, 1, out var size, allowMax: allowMax) || size == 0)
                {
                    return false;
                }

                var sizedType = name switch
                {
                    "char" => SqlDbType.Char,
                    "varchar" => SqlDbType.VarChar,
                    "nchar" => SqlDbType.NChar,
                    "nvarchar" => SqlDbType.NVarChar,
                    "binary" => SqlDbType.Binary,
                    _ => SqlDbType.VarBinary,
                };
                result = new SqlServerStoreType(sizedType, size, 0, 0);
                return true;
            case "text": result = new SqlServerStoreType(SqlDbType.Text, 0, 0, 0); return true;
            case "ntext": result = new SqlServerStoreType(SqlDbType.NText, 0, 0, 0); return true;
            case "image": result = new SqlServerStoreType(SqlDbType.Image, 0, 0, 0); return true;
            case "uniqueidentifier": result = new SqlServerStoreType(SqlDbType.UniqueIdentifier, 0, 0, 0); return true;
            case "rowversion":
            case "timestamp": result = new SqlServerStoreType(SqlDbType.Timestamp, 0, 0, 0); return true;
            case "xml": result = new SqlServerStoreType(SqlDbType.Xml, 0, 0, 0); return true;
            case "sql_variant": result = new SqlServerStoreType(SqlDbType.Variant, 0, 0, 0); return true;
            default: return false;
        }
    }
}
