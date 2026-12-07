#nullable enable

namespace OpenAutoMapper.Sql;

/// <summary>
/// How a result column meets a member: their names are equal ignoring case and underscores, so a snake_case column
/// item_id meets a member ItemId. The one rule for the PostgreSQL generator (which links this file), the runtime
/// (<see cref="SqlShape.ResolveOrdinals"/>), <c>oam sql verify</c> and scaffolding (<see cref="SqlShape.NamesMatch"/>).
/// </summary>
internal static class SqlColumnNames
{
    /// <summary>Whether the names are equal ignoring case and underscores, without allocating.</summary>
    public static bool Match(string column, string member)
    {
        int i = 0, j = 0;
        while (true)
        {
            while (i < column.Length && column[i] == '_')
            {
                i++;
            }

            while (j < member.Length && member[j] == '_')
            {
                j++;
            }

            if (i == column.Length || j == member.Length)
            {
                return i == column.Length && j == member.Length;
            }

            if (char.ToUpperInvariant(column[i]) != char.ToUpperInvariant(member[j]))
            {
                return false;
            }

            i++;
            j++;
        }
    }
}
