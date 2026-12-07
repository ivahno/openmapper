#nullable enable

using System;
using System.ComponentModel;
using Microsoft.Data.SqlClient;

namespace OpenAutoMapper.Sql.SqlServer;

/// <summary>
/// Classifies SQL Server failures that are worth retrying, for callers' retry policies (for example
/// a Polly <c>ShouldHandle</c> predicate around a whole unit of work: open, begin, commands, commit).
/// Never retry a single command inside an open transaction, and only retry writes that are
/// idempotent or verified.
/// </summary>
/// <remarks>
/// The error numbers and the rule for error 203 are taken from Entity Framework Core's
/// <c>SqlServerTransientExceptionDetector</c> (MIT License, Copyright (c) .NET Foundation and
/// Contributors), retrieved 2026-12-06, so retry behaviour matches what EF users get.
/// </remarks>
public static class SqlServerTransientErrors
{
    /// <summary>True when the exception (a <see cref="SqlException"/> or a <see cref="TimeoutException"/>) is transient.</summary>
    public static bool IsTransient(Exception? exception)
    {
        if (exception is SqlException sqlException)
        {
            foreach (SqlError error in sqlException.Errors)
            {
                if (IsTransientErrorNumber(error.Number, exception.InnerException))
                {
                    return true;
                }
            }

            return false;
        }

        return exception is TimeoutException;
    }

    /// <summary>The per-error rule: listed numbers are transient; 203 only with a Win32 inner exception.</summary>
    public static bool IsTransientErrorNumber(int number, Exception? innerException = null) =>
        number switch
        {
            203 => innerException is Win32Exception,
            49983 or 49977 or 49920 or 49919 or 49918 or 49802 or 49510 or 47139 or 47137 or 47132 or 45547 or 45319
            or 45182 or 45179 or 45161 or 45157 or 45156 or 45153 or 42109 or 42108 or 42029 or 41840 or 41839 or 41823
            or 41701 or 41700 or 41640 or 41619 or 41614 or 41383 or 41339 or 41325 or 41305 or 41302 or 41301 or 40938
            or 40918 or 40903 or 40890 or 40675 or 40671 or 40648 or 40642 or 40623 or 40613 or 40540 or 40501 or 40197
            or 40189 or 40143 or 40106 or 39152 or 39151 or 39110 or 39108 or 39025 or 37327 or 37202 or 35293 or 35256
            or 35218 or 35216 or 33123 or 30085 or 30080 or 25740 or 25738 or 25003 or 22984 or 22760 or 22759 or 22758
            or 22754 or 22498 or 22493 or 22491 or 22430 or 22427 or 22358 or 22355 or 22353 or 22335 or 22226 or 22225
            or 21503 or 20041 or 19494 or 19416 or 19413 or 18858 or 18401 or 17889 or 17197 or 17067 or 17066 or 17065
            or 16555 or 16554 or 16528 or 14906 or 14868 or 14817 or 14355 or 11539 or 11001 or 10936 or 10930 or 10929
            or 10928 or 10922 or 10060 or 10054 or 10053 or 9985 or 9515 or 9020 or 8651 or 8645 or 8628 or 7951
            or 6292 or 5529 or 5280 or 4221 or 4184 or 4117 or 4060 or 3980 or 3966 or 3960 or 3957 or 3953
            or 3950 or 3948 or 3947 or 3941 or 3935 or 3635 or 3429 or 2816 or 2021 or 1807 or 1535 or 1534
            or 1533 or 1532 or 1438 or 1421 or 1413 or 1404 or 1232 or 1222 or 1221 or 1216 or 1215 or 1205
            or 1204 or 1203 or 997 or 988 or 982 or 952 or 941 or 927 or 926 or 921 or 669 or 617
            or 615 or 601 or 539 or 233 or 121 or 64 or 20 or -2 => true,
            _ => false,
        };
}
