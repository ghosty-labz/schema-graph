using System.CommandLine;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SchemaGraph;

var root = new RootCommand("Explore SQL Server definitions and dependencies without a live database.");
var catalog = new RepositoryCatalog(".schema-graph");
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
var indexPath = new Option<string>("--index")
{
    Description = "Use a standalone SQLite file instead of the workspace catalog.",
    Recursive = true
};
root.Options.Add(indexPath);

var directory = new Argument<string>("directory") { Description = "Root of the SQL source tree." };
var buildRepo = new Option<string>("--repo") { Description = "Repo ID to build (defaults to local)." };
var makeDefault = new Option<bool>("--default") { Description = "Make this repo the default for queries." };
var build = new Command("build", "Rebuild one index from .sql files.") { directory, buildRepo, makeDefault };
build.SetAction(args =>
{
    var source = args.GetValue(directory)!;
    var id = args.GetValue(buildRepo);
    var setDefault = args.GetValue(makeDefault);
    var path = args.GetValue(indexPath);
    BuildResult result;
    if (path == null)
    {
        var built = catalog.Build(source, id, setDefault);
        result = built.Result;
        path = $"{built.Repo.IndexPath} (repo: {built.Repo.Id}{(built.Repo.IsDefault ? ", default" : "")})";
    }
    else
    {
        if (id != null || setDefault)
            throw new ArgumentException("--index cannot be combined with --repo or --default.");
        result = IndexBuilder.Build(source, path);
    }
    Console.WriteLine($"Indexed {result.Objects} objects from {result.Files} files in {path}.");
    Console.WriteLine($"{result.Dependencies} dependencies, {result.Unresolved} unresolved.");
});
root.Add(build);

var checkDirectory = new Argument<string>("directory") { Description = "Root of the SQL source tree." };
var checkFormat = new Option<string>("--format") { DefaultValueFactory = _ => "text" };
checkFormat.AcceptOnlyFromAmong("text", "json");
var design = new Option<bool>("--design") { Description = "Also apply rules meant for new schemas." };
var ignore = new Option<string[]>("--ignore") { Description = "Rule ID to skip. Repeat to skip several." };
var check = new Command("check", "Check table definitions for modeling problems. Exits 2 if there are warnings.")
{
    checkDirectory, checkFormat, design, ignore
};
check.SetAction(args =>
{
    if (args.GetValue(indexPath) != null)
        throw new ArgumentException("check reads SQL source, not --index.");
    var result = SchemaChecker.Check(args.GetValue(checkDirectory)!, args.GetValue(design), args.GetValue(ignore));
    var warnings = result.Findings.Count(f => f.Level == "warning");
    if (args.GetValue(checkFormat) == "json")
        Console.WriteLine(JsonSerializer.Serialize(result, json));
    else
    {
        foreach (var f in result.Findings)
            Console.WriteLine($"{f.Path}:{f.Line}: {f.Level} {f.Rule}: {f.Table}: {f.Message}");
        Console.WriteLine($"Checked {result.Tables} tables: {warnings} warnings, {result.Findings.Count - warnings} leads.");
    }
    return warnings > 0 ? 2 : 0;
});
root.Add(check);

var listFormat = new Option<string>("--format") { DefaultValueFactory = _ => "text" };
listFormat.AcceptOnlyFromAmong("text", "json");
var list = new Command("list", "List indexed repos in this workspace (* marks the default).") { listFormat };
list.SetAction(args =>
{
    if (args.GetValue(indexPath) != null)
        throw new ArgumentException("list operates on the workspace, not --index.");
    var repos = catalog.List();
    if (args.GetValue(listFormat) == "json")
        Console.WriteLine(JsonSerializer.Serialize(repos, json));
    else if (repos.Count == 0)
        Console.WriteLine("No repos indexed. Run 'schema-graph build <directory> --repo <id>'.");
    else
        foreach (var repo in repos)
            Console.WriteLine($"{(repo.IsDefault ? "*" : " ")} {repo.Id}\t{repo.IndexPath}");
});
root.Add(list);

var defaultId = new Argument<string>("id");
var setDefaultRepo = new Command("default", "Set the default repo for queries in this workspace.") { defaultId };
setDefaultRepo.SetAction(args =>
{
    if (args.GetValue(indexPath) != null)
        throw new ArgumentException("default operates on the workspace, not --index.");
    catalog.SetDefault(args.GetValue(defaultId)!);
    Console.WriteLine($"Default repo: {catalog.Resolve().Id}");
});
root.Add(setDefaultRepo);

foreach (var (command, kind) in new[] { ("proc", "procedure"), ("table", "table") })
{
    AddQuery(command, $"Print the original {kind} definition.", (db, name, _, _) =>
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
        (db, name, args, _) =>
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
var context = AddQuery("context", "Show the definition, dependencies and supporting SQL.", (db, name, args, repo) =>
{
    var data = db.Context(name);
    switch (args.GetValue(format))
    {
        case "json":
            Console.WriteLine(JsonSerializer.Serialize(new { repo, data.Root, data.Dependencies, data.Supporting }, json));
            break;
        case "sql":
            foreach (var obj in data.Supporting.Prepend(data.Root))
                Console.WriteLine($"{obj.Sql}\nGO");
            break;
        default:
            if (repo != null)
                Console.WriteLine($"Repository: `{repo}`\n");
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

var terms = new Argument<string>("text");
var searchRepos = new Option<string[]>("--repo")
{
    Description = "Repo ID to search. Repeat to search several repos.",
    Arity = ArgumentArity.OneOrMore
};
var search = new Command("search", "Search names and definitions by word or phrase prefix.") { terms, searchRepos };
search.SetAction(args =>
{
    var ids = args.GetValue(searchRepos) ?? [];
    var selected = ids.Length == 0
        ? [SelectIndex(args, null)]
        : ids.Distinct(StringComparer.OrdinalIgnoreCase).Select(id => SelectIndex(args, id)).ToArray();
    foreach (var (repo, path) in selected)
    {
        using var db = new SchemaIndex(path);
        var prefix = repo == null ? "" : $"{repo}\t";
        foreach (var match in db.Search(args.GetValue(terms)!))
            Console.WriteLine($"{prefix}{match.Name}\t{match.Kind}\t{match.Path}:{match.Line}");
    }
});
root.Add(search);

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

(string? Id, string Path) SelectIndex(ParseResult args, string? id)
{
    if (args.GetValue(indexPath) is { } path)
    {
        if (id != null)
            throw new ArgumentException("--index cannot be combined with --repo.");
        return (null, path);
    }
    var repo = catalog.Resolve(id);
    return (repo.Id, repo.IndexPath);
}

Command AddQuery(string verb, string description, Action<SchemaIndex, string, ParseResult, string?> run)
{
    var value = new Argument<string>("name");
    var repo = new Option<string>("--repo") { Description = "Repo ID (otherwise the workspace default)." };
    var command = new Command(verb, description) { value, repo };
    command.SetAction(args =>
    {
        var (id, path) = SelectIndex(args, args.GetValue(repo));
        using var db = new SchemaIndex(path);
        run(db, args.GetValue(value)!, args, id);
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
