; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
OMODATA001 | OpenAutoMapper.OData | Error | [ODataEntity] type is not partial
OMODATA002 | OpenAutoMapper.OData | Error | [ODataEntity] type is generic
OMODATA003 | OpenAutoMapper.OData | Error | [ODataEntity] type has no key
OMODATA004 | OpenAutoMapper.OData | Error | Member type not supported by OData
OMODATA005 | OpenAutoMapper.OData | Error | Two members have the same OData name
OMODATA006 | OpenAutoMapper.OData | Error | [ODataEntity] on a static or abstract type
OMODATA007 | OpenAutoMapper.OData | Error | No constructor the generated reader can call
OMODATA008 | OpenAutoMapper.OData | Error | OData name is not a valid identifier
OMODATA009 | OpenAutoMapper.OData | Error | Navigation without a usable foreign key
