; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
OMSQL021 | OpenAutoMapper.Sql | Warning | Query not described
OMSQL022 | OpenAutoMapper.Sql | Error | Provider is ambiguous
OMSQL023 | OpenAutoMapper.Sql | Error | Base query is not a single SELECT
OMSQL024 | OpenAutoMapper.Sql | Error | Base query sorts, pages or redirects its rows
OMSQL025 | OpenAutoMapper.Sql | Error | [SqlIgnore] on a member of a SqlSource<T> view model
OMSQL026 | OpenAutoMapper.Sql | Error | Table reference spelled like a CTE only loosely
OMSQL027 | OpenAutoMapper.Sql | Error | CTE name too long for its prefix
