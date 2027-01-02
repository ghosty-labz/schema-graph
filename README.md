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
dotnet tool install --tool-path "$HOME/.local/bin" --add-source .schema-graph/packages SchemaGraph.Cli --version 0.2.0
```

With that directory on your `PATH`, run the following from your **API** checkout. Replace `../DatabaseRepo` with the directory containing the SQL definitions.

```sh
schema-graph build ../DatabaseRepo
schema-graph context dbo.GetDevicesByMerchant --format json
```

## Multiple database repos

Run these commands from the same working directory (for example, the root of your API checkout). Each ID identifies an independent SQL source tree, not necessarily a Git repository.

```sh
schema-graph build ../DeviceDatabase --repo devices --default
schema-graph build ../BillingDatabase --repo billing
schema-graph list                       # * marks the default
schema-graph list --format json         # id, indexPath, isDefault

schema-graph context dbo.GetDevice      # devices
schema-graph context dbo.GetInvoice --repo billing --format json
schema-graph search customer --repo devices --repo billing
schema-graph default billing            # change the default without rebuilding
```

- The first repo becomes the default. A query uses the saved default unless you pass `--repo <id>`. An unknown ID fails rather than silently querying a different database. IDs are case-insensitive and stored lowercase.
- Each repo has its own SQLite file. Two repos can both define `dbo.Customer`. Object lookups and dependency traversal stay within **one** repo; references to objects only present in other repos remain unresolved. To search several repos, repeat `--repo` on `search`. Results are prefixed with the repo ID.
- Rebuild a named index with `build <directory> --repo <id>`. Without `--repo`, **build always writes `local`**, even if another repo is the query default. This preserves the original `.schema-graph/index.sqlite` workflow and prevents accidentally overwriting a named repo. Use `--default` on a build to select it after success.
- Named indexes and the default selection live under `.schema-graph/` relative to the working directory. For a standalone SQLite file, pass `--index /path/to/index.sqlite` to build or query instead of using the catalog. It cannot be combined with `--repo` or `--default`.

Queries need only the index. It contains **source code**, including literals and comments inside definitions. Keep it private and ignore `.schema-graph/` in your API repository.

## Commands

| Command | Result |
| --- | --- |
| `build <directory> [--repo <id>] [--default]` | Recursively parse `.sql` files and replace one index on success. |
| `list [--format json]` | Show indexed repos and the current default. |
| `default <id>` | Save the default repo for queries in this workspace. |
| `proc <name>` / `table <name>` | Original statement, including parameter or column declarations. |
| `context <name> [--format markdown\|json\|sql]` | Definition and supporting objects. Markdown (default) and JSON also include dependencies and source locations. SQL is for inspection, not deployment order. |
| `deps <name> [--deep]` | Outgoing relationships, optionally transitive. |
| `refs <name> [--deep]` | Incoming relationships, optionally transitive. |
| `check <directory> [--design] [--ignore <rule>] [--format json]` | Check table definitions for modeling problems. See below. |
| `search <text>` | SQLite FTS5 phrase search over names and SQL. The last word is a prefix: `firmware` finds `FirmwareVersion`. |

`context` follows reads, writes, and calls through views, functions, and nested procedures. It shows foreign keys without recursively including every related table. `deps --deep` and `refs --deep` also follow foreign keys. Cycles terminate. Unresolved dependencies are labeled rather than supplied with guessed definitions.

## Check a schema

```sh
schema-graph check ../DatabaseRepo
```

```text
Tables.sql:9: warning missing-fk-index: dbo.Device: No index leads with (MerchantId), so deleting from dbo.Merchant scans this table.
Checked 2 tables: 1 warnings, 0 leads.
```

The rules are SQL Server translations of the parts of [Database Deslop](https://dbdeslop.com/) that table definitions alone can decide. JSON output links each finding to its source rule.

- A **warning** is wrong in nearly every schema it matches. A **lead** is often inferred from names and needs someone who knows the domain. The command exits 0 with no warnings, 2 with warnings, and 1 if it could not run. Leads never fail it.
- `--ignore <rule>` skips a rule; repeat it to skip several.
- `check` reads the SQL source, not an index. Unlike `build`, it applies separate `ALTER TABLE ... ADD`, constraint `CHECK`/`NOCHECK`, and `CREATE INDEX` statements, including those inside `IF` blocks. It does not apply dropped or altered columns, so point it at current definitions rather than migrations.

| Level | Rules |
| --- | --- |
| Warning | `untrusted-constraint`, `nullable-composite-fk`, `nullable-unique`, `cascade-into-history`, `soft-delete-unique`, `missing-primary-key`, `float-money`, `missing-fk-index`, `duplicate-index` |
| Lead | `unchecked-range`, `unchecked-status`, `flag-beside-timestamp`, `blank-default`, `polymorphic-reference`, `local-time-default`, `plaintext-secret`, `tenant-missing-from-fk` |
| Lead, only with `--design` | `nullable-check`, `unconstrained-owners`, `mutable-primary-key`, `narrow-identity`, `random-clustered-key`, `numbered-columns`, `table-per-period`, `legacy-datetime` |

`--design` adds advice for new tables that would mostly be noise on an existing schema. Rules about queries, transactions, migrations, and application code are not checked.

## What the index represents

- Microsoft ScriptDom parses T-SQL source, not a deployed schema. Use one database's current definitions per repo ID, not a history of migrations. Top-level `CREATE TABLE` and procedure, view, and function declarations are indexed. Separate `ALTER TABLE` statements, deployment scripts, and `.sqlproj` build rules are not applied. SQLCMD directives are not expanded.
- Unqualified names default to `dbo`. Matching uses SQLite `NOCASE` (ASCII case-insensitive). Three- and four-part names are not silently mapped to local objects.
- Relationships are syntactic, not a SQL Server execution plan. For example, `UPDATE ... FROM` can both read and write a table. Dynamic SQL is not executed or parsed; dynamic `EXEC` is marked unresolved. Complex aliases, synonyms, and dependencies outside supported statements may be missed.
- Rebuild after source changes. Parse errors, duplicate definitions, or an empty scan fail the build and leave the previous index intact. The scan skips symlinks and `.git`, `bin`, `obj`, `node_modules`, and `.schema-graph` directories.

## Development

`src/SchemaGraph` contains the parser, dependency visitor, and SQLite build/query layer. `src/SchemaGraph.Cli` provides the command line and output formats. `tests/SchemaGraph.Tests` exercises the library against temporary source trees and real SQLite files.

The next useful check is to compare `context` against a known procedure from a real database checkout. Automatic discovery of Dapper callers, contract checks, and semantic search are outside this version.
