using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SchemaGraph;

public record Definition(string Name, string Kind, string Path, long Line, string Sql);
internal record Reference(string Target, string Relation);
internal record ParsedObject(Definition Definition, IReadOnlyCollection<Reference> References);

internal sealed class SqlSource
{
    private readonly TSqlParser parser = new TSql170Parser(initialQuotedIdentifiers: true);

    public IEnumerable<ParsedObject> Parse(string path, string sql)
    {
        var script = ParseScript(path, sql);

        // Only top-level declarations are database objects. A temp table inside a proc isn't one.
        foreach (var statement in script.Batches.SelectMany(batch => batch.Statements))
        {
            var (kind, name) = statement switch
            {
                CreateTableStatement table => ("table", table.SchemaObjectName),
                ProcedureStatementBody proc => ("procedure", proc.ProcedureReference.Name),
                ViewStatementBody view => ("view", view.SchemaObjectName),
                FunctionStatementBody function => ("function", function.Name),
                _ => (null, null)
            };
            if (name == null || name.BaseIdentifier.Value.StartsWith('#'))
                continue;

            var source = sql.Substring(statement.StartOffset, statement.FragmentLength);
            var definition = new Definition(Name(name), kind!, path, statement.StartLine, source);
            var visitor = new DependencyVisitor();
            statement.Accept(visitor);
            yield return new ParsedObject(definition, visitor.References);
        }
    }

    public TSqlScript ParseScript(string path, string sql)
    {
        var script = (TSqlScript)parser.Parse(new StringReader(sql), out var errors);
        if (errors.Count != 0)
        {
            var error = errors[0];
            throw new InvalidDataException($"{path}:{error.Line}:{error.Column}: {error.Message}");
        }
        return script;
    }

    public static string Name(MultiPartIdentifier name) => Name(name.Identifiers);

    public static string Name(IEnumerable<Identifier> parts)
    {
        var identifiers = parts.Select(id => id.Value ?? "").ToArray();
        if (identifiers.Length == 1)
            return "dbo." + Escape(identifiers[0]);
        return string.Join(".", identifiers.Select(Escape));
    }

    // Keep common names readable without making [dbo].[A.B] collide with dbo.A.B.
    private static string Escape(string value) => value.IndexOfAny(['.', '[', ']']) < 0
        ? value : Identifier.EncodeIdentifier(value);

    public static string LookupName(string input)
    {
        if (input.Contains('[') || input.Contains('"'))
        {
            var name = new TSql170Parser(true).ParseSchemaObjectName(new StringReader(input), out var errors);
            if (errors.Count == 0 && name != null)
                return Name(name);
        }
        return input.Contains('.') ? input : "dbo." + input;
    }
}
