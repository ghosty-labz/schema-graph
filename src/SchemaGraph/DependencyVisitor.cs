using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SchemaGraph;

internal sealed class DependencyVisitor : TSqlFragmentVisitor
{
    public HashSet<Reference> References { get; } = [];
    private readonly HashSet<TableReference> targets = [];
    private readonly HashSet<string> ctes = new(StringComparer.OrdinalIgnoreCase);

    private void Add(SchemaObjectName name, string relation)
    {
        if (name.BaseIdentifier.Value.StartsWith('#'))
            return;
        if (relation is "READS" or "WRITES" && name.Identifiers.Count == 1 && ctes.Contains(name.BaseIdentifier.Value))
        {
            if (relation == "WRITES")
                References.Add(new($"(CTE write: {name.BaseIdentifier.Value})", relation));
            return;
        }
        References.Add(new(SqlSource.Name(name), relation));
    }

    public override void Visit(StatementWithCtesAndXmlNamespaces node)
    {
        ctes.Clear();
        if (node.WithCtesAndXmlNamespaces is { } clause)
            foreach (var cte in clause.CommonTableExpressions)
                ctes.Add(cte.ExpressionName.Value);
    }

    public override void Visit(NamedTableReference node)
    {
        if (!targets.Contains(node))
            Add(node.SchemaObject, "READS");
    }

    public override void Visit(DataModificationSpecification node)
    {
        if (node.Target is not NamedTableReference target)
            return;
        targets.Add(target);

        // UPDATE d SET ... FROM dbo.Device AS d: the write is to Device, not dbo.d.
        if (target.SchemaObject.Identifiers.Count == 1 &&
            node is UpdateDeleteSpecificationBase { FromClause: { } from })
        {
            var alias = target.SchemaObject.BaseIdentifier.Value;
            var source = from.TableReferences.SelectMany(Sources)
                .FirstOrDefault(t => string.Equals(t.Alias?.Value, alias, StringComparison.OrdinalIgnoreCase));
            if (source != null)
                target = source;
        }
        Add(target.SchemaObject, "WRITES");
    }

    private static IEnumerable<NamedTableReference> Sources(TableReference reference) => reference switch
    {
        NamedTableReference table => [table],
        JoinTableReference join => Sources(join.FirstTableReference).Concat(Sources(join.SecondTableReference)),
        JoinParenthesisTableReference group => Sources(group.Join),
        _ => []
    };

    public override void Visit(OutputIntoClause node)
    {
        if (node.IntoTable is NamedTableReference table)
        {
            targets.Add(table);
            Add(table.SchemaObject, "WRITES");
        }
    }

    public override void Visit(SelectStatement node)
    {
        if (node.Into != null)
            Add(node.Into, "WRITES");
    }

    public override void Visit(TruncateTableStatement node) => Add(node.TableName, "WRITES");

    public override void Visit(ForeignKeyConstraintDefinition node) =>
        Add(node.ReferenceTableName, "FOREIGN_KEY");

    public override void Visit(ExecuteSpecification node)
    {
        if (node.ExecutableEntity is ExecutableProcedureReference exec &&
            exec.ProcedureReference?.ProcedureReference?.Name is { } name &&
            !name.BaseIdentifier.Value.Equals("sp_executesql", StringComparison.OrdinalIgnoreCase) &&
            node.LinkedServer == null)
            Add(name, "CALLS");
        else
            References.Add(new($"(dynamic or remote EXEC at line {node.StartLine})", "CALLS"));
    }

    public override void Visit(SchemaObjectFunctionTableReference node) => Add(node.SchemaObject, "CALLS");

    public override void Visit(FunctionCall node)
    {
        if (node.CallTarget is MultiPartIdentifierCallTarget call)
            References.Add(new(SqlSource.Name(call.MultiPartIdentifier.Identifiers.Append(node.FunctionName)), "CALLS"));
    }
}
