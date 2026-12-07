# Third-party notices for OpenAutoMapper.Sql.Postgres

This package is derived from the following component.

## Npgsql

`PgSqlText` (in the SQL generator in `analyzers/dotnet/cs` and in `OpenAutoMapper.Sql.Postgres.dll`) is a port of
the placeholder and literal scanner of Npgsql 10.0.3 (`src/Npgsql/SqlQueryParser.cs`), so that the generator reads
parameters exactly as Npgsql binds them. The package also depends on Npgsql (a separate package, not redistributed).

- Project: https://github.com/npgsql/npgsql
- License: PostgreSQL License

```
Copyright (c) 2002-2025, Npgsql

Permission to use, copy, modify, and distribute this software and its
documentation for any purpose, without fee, and without a written agreement
is hereby granted, provided that the above copyright notice and this
paragraph and the following two paragraphs appear in all copies.

IN NO EVENT SHALL NPGSQL BE LIABLE TO ANY PARTY FOR DIRECT, INDIRECT,
SPECIAL, INCIDENTAL, OR CONSEQUENTIAL DAMAGES, INCLUDING LOST PROFITS,
ARISING OUT OF THE USE OF THIS SOFTWARE AND ITS DOCUMENTATION, EVEN IF
Npgsql HAS BEEN ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

NPGSQL SPECIFICALLY DISCLAIMS ANY WARRANTIES, INCLUDING, BUT NOT LIMITED
TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR
PURPOSE. THE SOFTWARE PROVIDED HEREUNDER IS ON AN "AS IS" BASIS, AND Npgsql
HAS NO OBLIGATIONS TO PROVIDE MAINTENANCE, SUPPORT, UPDATES, ENHANCEMENTS,
OR MODIFICATIONS.
```
