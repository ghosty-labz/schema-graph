using System.CommandLine;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SchemaGraph;

var root = new RootCommand("Explore SQL Server definitions and dependencies without a live database.");
var indexPath = new Option<string>("--index")
{
    Description = "SQLite index to build or query.",
    DefaultValueFactory = _ => Path.Combine(".schema-graph", "index.sqlite"),
    Recursive = true
};
root.Options.Add(indexPath);

var directory = new Argument<string>("directory") { Description = "Root of the SQL source tree." };
var build = new Command("build", "Rebuild the index from .sql files.") { directory };
build.SetAction(args =>
{
    var path = args.GetValue(indexPath)!;
    var result = IndexBuilder.Build(args.GetValue(directory)!, path);
    Console.WriteLine($"Indexed {result.Objects} objects from {result.Files} files in {path}.");
    Console.WriteLine($"{result.Dependencies} dependencies, {result.Unresolved} unresolved.");
});
root.Add(build);

foreach (var (command, kind) in new[] { ("proc", "procedure"), ("table", "table") })
{
    AddQuery(command, $"Print the original {kind} definition.", (db, name, _) =>
    {
        var definition = db.Get(name);
        if (definition.Kind != kind)
            throw new ArgumentException($"{definition.Name} is a {definition.Kind}, not a {kind}.");
        Console.WriteLine(definition.Sql);
    });
}

foreach (var reverse in new[] { false, true })
{
    var deep = new Option<bool>("--deep") { Description = "Follow transitive relationships." };
    var command = AddQuery(reverse ? "refs" : "deps",
        reverse ? "Find objects that reference this object." : "List dependencies of this object.",
        (db, name, args) =>
        {
            foreach (var edge in db.Dependencies(name, args.GetValue(deep), reverse))
                Console.WriteLine(Describe(edge));
        });
    command.Options.Add(deep);
}

var format = new Option<string>("--format")
{
    Description = "Context output format.",
    DefaultValueFactory = _ => "markdown"
};
format.AcceptOnlyFromAmong("markdown", "json", "sql");
var context = AddQuery("context", "Show the definition, dependencies and supporting SQL.", (db, name, args) =>
{
    var data = db.Context(name);
    switch (args.GetValue(format))
    {
        case "json":
            Console.WriteLine(JsonSerializer.Serialize(data, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                WriteIndented = true
            }));
            break;
        case "sql":
            foreach (var obj in data.Supporting.Prepend(data.Root))
                Console.WriteLine($"{obj.Sql}\nGO");
            break;
        default:
            PrintDefinition(data.Root, "#");
            if (data.Dependencies.Count > 0)
            {
                Console.WriteLine("## Dependencies\n");
                foreach (var edge in data.Dependencies)
                    Console.WriteLine($"- {Describe(edge)}");
                Console.WriteLine();
            }
            foreach (var obj in data.Supporting)
                PrintDefinition(obj, "##");
            break;
    }
});
context.Options.Add(format);

AddQuery("search", "Search names and definitions by word or phrase prefix.", (db, text, _) =>
{
    foreach (var match in db.Search(text))
        Console.WriteLine($"{match.Name}\t{match.Kind}\t{match.Path}:{match.Line}");
}, "text");

try
{
    return root.Parse(args).Invoke(new InvocationConfiguration { EnableDefaultExceptionHandler = false });
}
catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                           or ArgumentException or KeyNotFoundException or SqliteException)
{
    Console.Error.WriteLine($"schema-graph: {ex.Message}");
    return 1;
}

Command AddQuery(string verb, string description, Action<SchemaIndex, string, ParseResult> run,
    string argument = "name")
{
    var value = new Argument<string>(argument);
    var command = new Command(verb, description) { value };
    command.SetAction(args =>
    {
        using var db = new SchemaIndex(args.GetValue(indexPath)!);
        run(db, args.GetValue(value)!, args);
    });
    root.Add(command);
    return command;
}

static string Describe(Edge edge) =>
    $"{edge.Source} {edge.Relation} {edge.Target}" + (edge.Resolved ? "" : " (unresolved)");

static void PrintDefinition(Definition obj, string level)
{
    Console.WriteLine($"{level} {obj.Name} ({obj.Kind})\n");
    Console.WriteLine($"Source: `{obj.Path}:{obj.Line}`\n");
    Console.WriteLine($"```sql\n{obj.Sql}\n```\n");
}
