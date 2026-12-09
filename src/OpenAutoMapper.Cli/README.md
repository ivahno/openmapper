# OpenAutoMapper.Cli

The `oam` tool for [OpenAutoMapper.Sql](https://www.nuget.org/packages/OpenAutoMapper.Sql), the build-time SQL mapper.

```sh
dotnet tool install -g OpenAutoMapper.Cli
```

| Command | What it does |
|---|---|
| `oam sql scaffold` | Writes the `[assembly: SqlColumn]` table metadata and row types (classes or records) for tables, views and procedure results; `--metadata-only` writes only the metadata; `--verify-types` compares the metadata files with the database. |
| `oam sql proc-template` | Writes a result type for a procedure or statement SQL Server can't describe (temp tables); runs it, rolled back, only with `--run-on-fixture` on a fixture database. |
| `oam sql prepare` | PostgreSQL: describes a project's queries into `SqlDescriptions.cs`, which the build checks them against (a changed query fails the build with OMSQL021 until it is described again); `--check` compares without writing, for CI. |
| `oam sql verify` | Builds a project and checks every query it registered and every table of its metadata against a database, reading the DLLs without loading them. Exit 0 match, 1 drift, 2 couldn't check. |
| `oam doctor` | Checks a project's wiring: each generator an analyzer once, one OpenAutoMapper version, no table metadata declared twice. |

The connection string comes from an environment variable (`--connection-env`), the project's appsettings and user
secrets, or the command line. Connection strings and passwords are never printed, including in errors.

- Reference: https://ivahno.github.io/openmapper/cli.html
