# Schema Graph

When a Dapper call names a stored procedure in another repository, use `schema-graph context` to see the procedure, its dependencies, and the SQL that defines the supporting tables. No SQL Server connection, application build, or AI service is required.

## Try it from source

Use a .NET SDK with the .NET 8 runtime. From this directory:

```sh
dotnet test
dotnet run --project src/SchemaGraph.Cli -- build samples/DeviceDatabase
dotnet run --project src/SchemaGraph.Cli -- context dbo.GetDevicesByMerchant
dotnet run --project src/SchemaGraph.Cli -- refs dbo.Device
```

The last command shows which procedures use the table:

```text
dbo.GetDevicesByMerchant READS dbo.Device
dbo.UpdateFirmware WRITES dbo.Device
```

## Use from an API checkout

To install the CLI in a directory of your choice without publishing a package, run these commands from the Schema Graph checkout:

```sh
dotnet pack src/SchemaGraph.Cli -o .schema-graph/packages
dotnet tool install --tool-path "$HOME/.local/bin" --add-source .schema-graph/packages SchemaGraph.Cli --version 0.1.0
```

With that directory on your `PATH`, run the following from your **API** checkout. Replace `../DatabaseRepo` with the directory containing the SQL definitions.

```sh
schema-graph build ../DatabaseRepo
schema-graph context dbo.GetDevicesByMerchant --format json
```

The default index is `.schema-graph/index.sqlite` relative to the current directory. Use `--index /path/to/index.sqlite` on any command to build or query a different file. Queries need only the index. It contains **source code**, including literals and comments inside definitions. Keep it private and ignore `.schema-graph/` in your API repository.

## Commands

| Command | Result |
| --- | --- |
| `build <directory>` | Recursively parse `.sql` files and replace the index on success. |
| `proc <name>` / `table <name>` | Original statement, including parameter or column declarations. |
| `context <name> [--format markdown\|json\|sql]` | Definition and supporting objects. Markdown (default) and JSON also include dependencies and source locations. SQL is for inspection, not deployment order. |
| `deps <name> [--deep]` | Outgoing relationships, optionally transitive. |
| `refs <name> [--deep]` | Incoming relationships, optionally transitive. |
| `search <text>` | SQLite FTS5 phrase search over names and SQL. The last word is a prefix: `firmware` finds `FirmwareVersion`. |

`context` follows reads, writes, and calls through views, functions, and nested procedures. It shows foreign keys without recursively including every related table. `deps --deep` and `refs --deep` also follow foreign keys. Cycles terminate. Unresolved dependencies are labeled rather than supplied with guessed definitions.

## What the index represents

- Microsoft ScriptDom parses T-SQL source, not a deployed schema. Use a **single database's current definitions**, not a history of migrations. Top-level `CREATE TABLE` and procedure, view, and function declarations are indexed. Separate `ALTER TABLE` statements, deployment scripts, and `.sqlproj` build rules are not applied. SQLCMD directives are not expanded.
- Unqualified names default to `dbo`. Matching uses SQLite `NOCASE` (ASCII case-insensitive). Three- and four-part names are not silently mapped to local objects.
- Relationships are syntactic, not a SQL Server execution plan. For example, `UPDATE ... FROM` can both read and write a table. Dynamic SQL is not executed or parsed; dynamic `EXEC` is marked unresolved. Complex aliases, synonyms, and dependencies outside supported statements may be missed.
- Rebuild after source changes. Parse errors, duplicate definitions, or an empty scan fail the build and leave the previous index intact. The scan skips symlinks and `.git`, `bin`, `obj`, `node_modules`, and `.schema-graph` directories.

## Development

`src/SchemaGraph` contains the parser, dependency visitor, and SQLite build/query layer. `src/SchemaGraph.Cli` provides the command line and output formats. `tests/SchemaGraph.Tests` exercises the library against temporary source trees and real SQLite files.

The next useful check is to compare `context` against a known procedure from a real database checkout. Automatic discovery of Dapper callers, contract checks, and semantic search are outside this version.
