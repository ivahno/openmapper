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
        string name = text;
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

        int Arg(int index, int fallback) =>
            args.Length > index
                ? string.Equals(args[index], "max", StringComparison.Ordinal) ? -1 : int.Parse(args[index], CultureInfo.InvariantCulture)
                : fallback;

        try
        {
            SqlServerStoreType? parsed = name switch
            {
                "bigint" => new SqlServerStoreType(SqlDbType.BigInt, 0, 0, 0),
                "int" => new SqlServerStoreType(SqlDbType.Int, 0, 0, 0),
                "smallint" => new SqlServerStoreType(SqlDbType.SmallInt, 0, 0, 0),
                "tinyint" => new SqlServerStoreType(SqlDbType.TinyInt, 0, 0, 0),
                "bit" => new SqlServerStoreType(SqlDbType.Bit, 0, 0, 0),
                "decimal" or "numeric" => new SqlServerStoreType(SqlDbType.Decimal, 0, (byte)Arg(0, 18), (byte)Arg(1, 0)),
                "money" => new SqlServerStoreType(SqlDbType.Money, 0, 0, 0),
                "smallmoney" => new SqlServerStoreType(SqlDbType.SmallMoney, 0, 0, 0),
                "float" => new SqlServerStoreType(SqlDbType.Float, 0, 0, 0),
                "real" => new SqlServerStoreType(SqlDbType.Real, 0, 0, 0),
                "date" => new SqlServerStoreType(SqlDbType.Date, 0, 0, 0),
                "datetime" => new SqlServerStoreType(SqlDbType.DateTime, 0, 0, 0),
                "smalldatetime" => new SqlServerStoreType(SqlDbType.SmallDateTime, 0, 0, 0),
                "datetime2" => new SqlServerStoreType(SqlDbType.DateTime2, 0, 0, (byte)Arg(0, 7)),
                "datetimeoffset" => new SqlServerStoreType(SqlDbType.DateTimeOffset, 0, 0, (byte)Arg(0, 7)),
                "time" => new SqlServerStoreType(SqlDbType.Time, 0, 0, (byte)Arg(0, 7)),
                "char" => new SqlServerStoreType(SqlDbType.Char, Arg(0, 1), 0, 0),
                "varchar" => new SqlServerStoreType(SqlDbType.VarChar, Arg(0, 1), 0, 0),
                "nchar" => new SqlServerStoreType(SqlDbType.NChar, Arg(0, 1), 0, 0),
                "nvarchar" => new SqlServerStoreType(SqlDbType.NVarChar, Arg(0, 1), 0, 0),
                "text" => new SqlServerStoreType(SqlDbType.Text, 0, 0, 0),
                "ntext" => new SqlServerStoreType(SqlDbType.NText, 0, 0, 0),
                "binary" => new SqlServerStoreType(SqlDbType.Binary, Arg(0, 1), 0, 0),
                "varbinary" => new SqlServerStoreType(SqlDbType.VarBinary, Arg(0, 1), 0, 0),
                "image" => new SqlServerStoreType(SqlDbType.Image, 0, 0, 0),
                "uniqueidentifier" => new SqlServerStoreType(SqlDbType.UniqueIdentifier, 0, 0, 0),
                "rowversion" or "timestamp" => new SqlServerStoreType(SqlDbType.Timestamp, 0, 0, 0),
                "xml" => new SqlServerStoreType(SqlDbType.Xml, 0, 0, 0),
                "sql_variant" => new SqlServerStoreType(SqlDbType.Variant, 0, 0, 0),
                _ => null,
            };

            if (parsed is not { } value)
            {
                return false;
            }

            result = value;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (OverflowException)
        {
            return false;
        }

    }
}
