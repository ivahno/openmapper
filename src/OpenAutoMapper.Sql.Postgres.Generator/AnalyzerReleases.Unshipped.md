; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules


Rule ID | Category | Severity | Notes
--------|----------|----------|-------
OMSQL001 | OpenAutoMapper.Sql | Error | SQL does not parse
OMSQL002 | OpenAutoMapper.Sql | Error | Unsupported [Sql] method shape
OMSQL003 | OpenAutoMapper.Sql | Error | SQL parameter without a method parameter
OMSQL004 | OpenAutoMapper.Sql | Error | Method parameter not used in the SQL
OMSQL005 | OpenAutoMapper.Sql | Error | Parameter type unresolved
OMSQL006 | OpenAutoMapper.Sql | Error | Table or column not in the SQL metadata
OMSQL007 | OpenAutoMapper.Sql | Error | Ambiguous column
OMSQL008 | OpenAutoMapper.Sql | Error | SELECT * is not allowed
OMSQL009 | OpenAutoMapper.Sql | Error | Unaliased expression in the result
OMSQL010 | OpenAutoMapper.Sql | Error | Result column without a member
OMSQL011 | OpenAutoMapper.Sql | Error | Member without a result column
OMSQL012 | OpenAutoMapper.Sql | Error | Column type or nullability doesn't fit the member
OMSQL013 | OpenAutoMapper.Sql | Error | First-or-default result must be nullable
OMSQL014 | OpenAutoMapper.Sql | Error | More than one result set
OMSQL015 | OpenAutoMapper.Sql | Error | Unsupported parameter type
OMSQL016 | OpenAutoMapper.Sql | Error | Unknown store type
OMSQL017 | OpenAutoMapper.Sql | Error | Parameter meets columns of different types
OMSQL018 | OpenAutoMapper.Sql | Error | SQL generator failure
OMSQL019 | OpenAutoMapper.Sql | Error | Duplicate result column
OMSQL020 | OpenAutoMapper.Sql | Error | SQL is not a string literal
OMSQL021 | OpenAutoMapper.Sql | Warning | Query not described
OMSQL022 | OpenAutoMapper.Sql | Error | Provider is ambiguous
OMSQL023 | OpenAutoMapper.Sql | Error | Base query is not a single SELECT
OMSQL024 | OpenAutoMapper.Sql | Error | Base query sorts, pages or redirects its rows
OMSQL025 | OpenAutoMapper.Sql | Error | [SqlIgnore] on a member of a SqlSource<T> view model
OMSQL026 | OpenAutoMapper.Sql | Error | Table name without a schema in a base query with a WITH
OMSQL027 | OpenAutoMapper.Sql | Error | CTE name too long for its prefix
OMSQL028 | OpenAutoMapper.Sql | Error | CTE names equal ignoring case
