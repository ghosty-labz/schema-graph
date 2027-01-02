using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SchemaGraph;

internal sealed class Column(ColumnDefinition node, string path)
{
    public string Name { get; } = node.ColumnIdentifier.Value;
    public string[] Words { get; } = Table.Words(node.ColumnIdentifier.Value);
    public string Type { get; } = node.DataType?.Name?.BaseIdentifier.Value.ToLowerInvariant() ?? "";
    public string Path => path;
    public int Line { get; } = node.StartLine;
    public bool Identity { get; } = node.IdentityOptions != null;
    // Unspecified means NULL under the ANSI settings every current SQL Server client uses.
    public bool Nullable { get; set; } = node.ComputedColumnExpression == null && node.IdentityOptions == null &&
        (node.Constraints.OfType<NullableConstraintDefinition>().LastOrDefault()?.Nullable ?? true);
    public string? Default { get; set; }

    public bool IsText => Type is "char" or "varchar" or "nchar" or "nvarchar" or "text" or "ntext" or "sysname";
    public bool IsTemporal => Type is "date" or "datetime" or "datetime2" or "smalldatetime" or "datetimeoffset" or "time";
    public bool IsNumeric => Type is "tinyint" or "smallint" or "int" or "bigint" or "decimal" or "numeric"
        or "money" or "smallmoney" or "float" or "real";
}

internal record Key(string? Name, string[] Columns, string[] Included, bool Unique, bool Primary, bool? Clustered,
    string? Filter, string[] FilterColumns, string Path, int Line);

internal record ForeignKey(string[] Columns, string Parent, DeleteUpdateAction OnDelete, string Path, int Line);

internal record Check(HashSet<string> Columns, bool TestsNull);

internal sealed class EnforcedConstraint(string? name, string path, int line)
{
    public string? Name => name;
    public string Path => path;
    public int Line => line;
    public bool Disabled { get; set; }
    public bool Untrusted { get; set; }
}

internal sealed class Table(string name, string path, int line)
{
    public string Name => name;
    public string Path => path;
    public int Line => line;
    public string[] NameWords { get; } = Words(name[(name.LastIndexOf('.') + 1)..]);
    public List<Column> Columns { get; } = [];
    public List<Key> Keys { get; } = [];
    public List<ForeignKey> ForeignKeys { get; } = [];
    public List<Check> Checks { get; } = [];
    public List<EnforcedConstraint> Constraints { get; } = [];
    public HashSet<string> PeriodColumns { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Key? PrimaryKey => Keys.FirstOrDefault(k => k.Primary);

    public Column? Column(string column) =>
        Columns.FirstOrDefault(c => c.Name.Equals(column, StringComparison.OrdinalIgnoreCase));

    public bool IsForeignKey(Column column) =>
        ForeignKeys.Any(f => f.Columns.Contains(column.Name, StringComparer.OrdinalIgnoreCase));

    public bool CheckCovers(params Column[] columns) => Checks.Any(c => columns.All(x => c.Columns.Contains(x.Name)));

    // Split PascalCase, camelCase, and snake_case alike: APIKey, apiKey, api_key -> api key.
    public static string[] Words(string identifier) =>
        Regex.Matches(identifier, @"[A-Z]+(?![a-z])|[A-Z]?[a-z]+|\d+").Select(m => m.Value.ToLowerInvariant()).ToArray();
}

/// <summary>Combines CREATE TABLE with the ALTER TABLE and CREATE INDEX statements that complete it.</summary>
internal static class TableModel
{
    public static IReadOnlyList<Table> Load(string directory)
    {
        var root = Path.GetFullPath(directory);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"SQL directory not found: {root}");

        var parser = new SqlSource();
        var statements = new List<(string Path, TSqlStatement Node)>();
        foreach (var file in IndexBuilder.SqlFiles(root))
        {
            var path = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            var script = parser.ParseScript(path, File.ReadAllText(file));
            statements.AddRange(script.Batches.SelectMany(b => b.Statements).SelectMany(Flatten).Select(s => (path, s)));
        }

        var tables = new Dictionary<string, Table>(StringComparer.OrdinalIgnoreCase);
        var history = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Files are not in deployment order, so find every table before applying what refers to it.
        foreach (var (path, node) in statements)
        {
            if (node is not CreateTableStatement { Definition: { } definition } create ||
                create.SchemaObjectName.BaseIdentifier.Value.StartsWith('#'))
                continue;
            var table = new Table(SqlSource.Name(create.SchemaObjectName), path, create.StartLine);
            if (!tables.TryAdd(table.Name, table))
            {
                var previous = tables[table.Name];
                throw new InvalidDataException(
                    $"Duplicate definition for {table.Name}: {previous.Path}:{previous.Line} and {path}:{table.Line}.");
            }
            AddElements(table, definition, path, untrusted: false);
            AddHistory(create.Options);
        }
        if (tables.Count == 0)
            throw new InvalidDataException($"No table definitions found in {root}.");

        foreach (var (path, node) in statements)
        {
            switch (node)
            {
                case AlterTableAddTableElementStatement add when Find(add.SchemaObjectName) is { } table:
                    AddElements(table, add.Definition, path,
                        add.ExistingRowsCheckEnforcement == ConstraintEnforcement.NoCheck);
                    break;
                case AlterTableConstraintModificationStatement change when Find(change.SchemaObjectName) is { } table:
                    var names = change.ConstraintNames.Select(n => n.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var constraint in table.Constraints)
                    {
                        if (!change.All && (constraint.Name == null || !names.Contains(constraint.Name)))
                            continue;
                        constraint.Disabled = change.ConstraintEnforcement == ConstraintEnforcement.NoCheck;
                        // Re-enabling trusts existing rows only when WITH CHECK is explicit.
                        if (constraint.Disabled)
                            constraint.Untrusted = true;
                        else if (change.ExistingRowsCheckEnforcement == ConstraintEnforcement.Check)
                            constraint.Untrusted = false;
                    }
                    break;
                case AlterTableSetStatement set:
                    AddHistory(set.Options);
                    break;
                case CreateIndexStatement index when Find(index.OnName) is { } table:
                    table.Keys.Add(new(index.Name.Value, Names(index.Columns), Names(index.IncludeColumns), index.Unique,
                        false, index.Clustered ?? false, Text(index.FilterPredicate), Columns(index.FilterPredicate),
                        path, index.StartLine));
                    break;
            }
        }

        foreach (var table in tables.Values)
            foreach (var column in table.PrimaryKey?.Columns ?? [])
                if (table.Column(column) is { } member)
                    member.Nullable = false;

        // SQL Server dictates the shape of temporal history tables.
        return tables.Values.Where(t => !history.Contains(t.Name)).ToList();

        Table? Find(SchemaObjectName name) => tables.GetValueOrDefault(SqlSource.Name(name));

        void AddHistory(IEnumerable<TableOption> options)
        {
            foreach (var option in options.OfType<SystemVersioningTableOption>())
                if (option.HistoryTable != null)
                    history.Add(SqlSource.Name(option.HistoryTable));
        }
    }

    // Idempotent scripts wrap DDL in IF NOT EXISTS. Procedure bodies are deliberately not entered.
    private static IEnumerable<TSqlStatement> Flatten(TSqlStatement? statement) => statement switch
    {
        null => [],
        IfStatement branch => Flatten(branch.ThenStatement).Concat(Flatten(branch.ElseStatement)),
        BeginEndBlockStatement block => block.StatementList.Statements.SelectMany(Flatten),
        TryCatchStatement attempt => attempt.TryStatements.Statements.SelectMany(Flatten),
        _ => [statement]
    };

    private static void AddElements(Table table, TableDefinition definition, string path, bool untrusted)
    {
        foreach (var node in definition.ColumnDefinitions)
        {
            var column = new Column(node, path) { Default = Text(node.DefaultConstraint?.Expression) };
            table.Columns.Add(column);
            foreach (var constraint in node.Constraints)
                AddConstraint(table, constraint, column.Name, path, untrusted);
            if (node.Index != null)
                AddIndex(table, node.Index, column.Name, path);
        }
        foreach (var constraint in definition.TableConstraints)
            AddConstraint(table, constraint, null, path, untrusted);
        foreach (var index in definition.Indexes)
            AddIndex(table, index, null, path);
        if (definition.SystemTimePeriod is { } period)
            table.PeriodColumns.UnionWith([period.StartTimeColumn.Value, period.EndTimeColumn.Value]);
    }

    private static void AddConstraint(Table table, ConstraintDefinition node, string? column, string path, bool untrusted)
    {
        var name = node.ConstraintIdentifier?.Value;
        switch (node)
        {
            case UniqueConstraintDefinition unique:
                table.Keys.Add(new(name, Or(Names(unique.Columns), column), [], true, unique.IsPrimaryKey,
                    Clustered(unique.IndexType) ?? unique.Clustered, null, [], path, node.StartLine));
                break;
            case ForeignKeyConstraintDefinition foreign:
                table.ForeignKeys.Add(new(Or(foreign.Columns.Select(c => c.Value).ToArray(), column),
                    SqlSource.Name(foreign.ReferenceTableName), foreign.DeleteAction, path, node.StartLine));
                table.Constraints.Add(new(name, path, node.StartLine) { Untrusted = untrusted });
                break;
            case CheckConstraintDefinition check:
                var visitor = new ColumnVisitor();
                check.CheckCondition.Accept(visitor);
                table.Checks.Add(new(visitor.Columns, visitor.TestsNull));
                table.Constraints.Add(new(name, path, node.StartLine) { Untrusted = untrusted });
                break;
            case DefaultConstraintDefinition { Column: { } target } value when table.Column(target.Value) is { } found:
                found.Default = Text(value.Expression);
                break;
        }
    }

    private static void AddIndex(Table table, IndexDefinition node, string? column, string path)
    {
        if (node.IndexType?.IndexTypeKind is IndexTypeKind.ClusteredColumnStore or IndexTypeKind.NonClusteredColumnStore)
            return;
        table.Keys.Add(new(node.Name?.Value, Or(Names(node.Columns), column), Names(node.IncludeColumns), node.Unique,
            false, Clustered(node.IndexType) ?? false, Text(node.FilterPredicate), Columns(node.FilterPredicate),
            path, node.StartLine));
    }

    private static bool? Clustered(IndexType? type) => type?.IndexTypeKind switch
    {
        IndexTypeKind.Clustered => true,
        null => null,
        _ => false
    };

    private static string[] Or(string[] names, string? column) => names.Length == 0 && column != null ? [column] : names;

    private static string[] Names(IEnumerable<ColumnWithSortOrder> columns) => Names(columns.Select(c => c.Column));

    private static string[] Names(IEnumerable<ColumnReferenceExpression> columns) =>
        columns.Where(c => c.MultiPartIdentifier != null).Select(c => c.MultiPartIdentifier.Identifiers[^1].Value).ToArray();

    private static string[] Columns(TSqlFragment? node)
    {
        var visitor = new ColumnVisitor();
        node?.Accept(visitor);
        return [.. visitor.Columns];
    }

    // Comparable text without the whitespace, brackets, and parentheses that scripting tools add.
    private static string? Text(TSqlFragment? node) => node == null ? null : string.Join(" ",
        node.ScriptTokenStream.Skip(node.FirstTokenIndex).Take(node.LastTokenIndex - node.FirstTokenIndex + 1)
            .Where(t => t.TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.LeftParenthesis
                or TSqlTokenType.RightParenthesis or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment))
            .Select(t => t.TokenType == TSqlTokenType.QuotedIdentifier ? t.Text[1..^1] : t.Text)).ToLowerInvariant();

    private sealed class ColumnVisitor : TSqlFragmentVisitor
    {
        public HashSet<string> Columns { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool TestsNull { get; private set; }

        public override void Visit(ColumnReferenceExpression node)
        {
            if (node.MultiPartIdentifier != null)
                Columns.Add(node.MultiPartIdentifier.Identifiers[^1].Value);
        }

        public override void Visit(BooleanIsNullExpression node) => TestsNull = true;
    }
}
