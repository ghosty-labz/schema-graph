using Dapper;
using Microsoft.Data.Sqlite;

namespace SchemaGraph;

public record Match(string Name, string Kind, string Path, long Line);
public record Edge(string Source, string Relation, string Target, string? TargetKind)
{
    public bool Resolved => TargetKind != null;
}
public record ObjectContext(Definition Root, IReadOnlyList<Edge> Dependencies, IReadOnlyList<Definition> Supporting);

public sealed class SchemaIndex : IDisposable
{
    private readonly SqliteConnection db;

    public SchemaIndex(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"No index at {path}. Run 'schema-graph build <directory>' first.");
        db = IndexBuilder.Open(path);
    }

    public void Dispose() => db.Dispose();

    public Definition Get(string name)
    {
        return db.QuerySingleOrDefault<Definition>("SELECT * FROM objects WHERE name = @name",
                   new { name = SqlSource.LookupName(name) })
               ?? throw new KeyNotFoundException($"Object not found: {name}");
    }

    public IReadOnlyList<Match> Search(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("Enter a search term.");
        // Literal phrase with a final token prefix, not user-supplied FTS operators.
        var phrase = "\"" + text.Trim().Replace("\"", "\"\"") + "\"*";
        return db.Query<Match>("""
            SELECT o.name, o.kind, o.path, o.line FROM object_search
            JOIN objects o ON o.rowid = object_search.rowid
            WHERE object_search MATCH @phrase
            ORDER BY bm25(object_search, 5, 1), o.name
            """, new { phrase }).AsList();
    }

    public IReadOnlyList<Edge> Dependencies(string name, bool deep = false, bool reverse = false)
    {
        var root = Get(name);
        return Traverse(root.Name, deep, reverse, followForeignKeys: true);
    }

    private List<Edge> Traverse(string name, bool deep, bool reverse, bool followForeignKeys)
    {
        var (from, to) = reverse ? ("target", "source") : ("source", "target");
        // UNION (not UNION ALL) visits each name once, even for mutually recursive procedures.
        return db.Query<Edge>($"""
            WITH RECURSIVE reachable(name) AS (
                SELECT name FROM objects WHERE name = @name
                UNION
                SELECT d.{to} FROM dependencies d JOIN reachable r ON d.{from} = r.name
                WHERE @deep AND (@followForeignKeys OR d.relation != 'FOREIGN_KEY')
            )
            SELECT d.source, d.relation, coalesce(o.name, d.target) AS target, o.kind AS TargetKind
            FROM reachable r JOIN dependencies d ON d.{from} = r.name
            LEFT JOIN objects o ON o.name = d.target
            ORDER BY d.source, d.relation, d.target
            """, new { name, deep, followForeignKeys }).AsList();
    }

    public ObjectContext Context(string name)
    {
        var root = Get(name);
        // Show foreign keys, but don't pull an entire connected database into a procedure prompt.
        var edges = Traverse(root.Name, deep: true, reverse: false, followForeignKeys: false);
        var names = edges.Where(e => e.Resolved && e.Relation != "FOREIGN_KEY" && e.Target != root.Name)
            .Select(e => e.Target).Distinct().ToArray();
        var supporting = db.Query<Definition>(
            "SELECT * FROM objects WHERE name IN @names ORDER BY name", new { names }).AsList();
        return new(root, edges, supporting);
    }
}
