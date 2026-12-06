# Third-party notices for OpenAutoMapper.Sql.SqlServer

This package redistributes, or is derived from, the following components.

## Microsoft.SqlServer.TransactSql.ScriptDom

The SQL generator in `analyzers/dotnet/cs` contains Microsoft.SqlServer.TransactSql.ScriptDom
180.154.0, merged into the generator assembly with its types made internal.

- Project: https://github.com/microsoft/SqlScriptDOM
- License: MIT

```
MIT License

Copyright (c) Microsoft Corporation.

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Entity Framework Core (transient error numbers)

`SqlServerTransientErrors` lists the SQL Server error numbers that EF Core's
`SqlServerTransientExceptionDetector` treats as transient.

- Project: https://github.com/dotnet/efcore
- License: MIT, Copyright (c) .NET Foundation and Contributors (same terms as above)
