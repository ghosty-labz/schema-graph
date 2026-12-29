using System.Text.RegularExpressions;

namespace SchemaGraph;

public record Repository(string Id, string IndexPath, bool IsDefault);

/// <summary>Workspace-local selection of independent, portable SQLite indexes.</summary>
public sealed class RepositoryCatalog(string workspace)
{
    public const string Local = "local";
    private readonly string repos = Path.Combine(workspace, "repos");
    private readonly string defaultFile = Path.Combine(workspace, "default-repo");

    private static string Normalize(string id)
    {
        if (!Regex.IsMatch(id, @"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}\z"))
            throw new ArgumentException("Repo IDs must start with a letter or digit and contain only ASCII letters, digits, '.', '_' or '-' (max 64 characters).");
        return id.ToLowerInvariant();
    }

    // Keep the original single-repo file usable without migration.
    private string IndexPath(string id) => id == Local
        ? Path.Combine(workspace, "index.sqlite")
        : Path.Combine(repos, $"repo-{id}.sqlite");

    private string DefaultId => File.Exists(defaultFile) ? Normalize(File.ReadAllText(defaultFile).Trim()) : Local;

    public IReadOnlyList<Repository> List()
    {
        var current = DefaultId;
        var ids = new List<string>();
        if (File.Exists(IndexPath(Local)))
            ids.Add(Local);
        if (Directory.Exists(repos))
            foreach (var file in Directory.EnumerateFiles(repos, "repo-*.sqlite"))
                ids.Add(Path.GetFileNameWithoutExtension(file)["repo-".Length..]);
        return ids.Order(StringComparer.Ordinal).Select(id => new Repository(id, IndexPath(id), id == current)).ToList();
    }

    public Repository Resolve(string? repo = null)
    {
        var current = DefaultId;
        var id = repo == null ? current : Normalize(repo);
        var path = IndexPath(id);
        if (!File.Exists(path))
            throw new KeyNotFoundException($"No index for repo '{id}'. Run 'schema-graph list' or 'schema-graph build <directory> --repo {id}'.");
        return new Repository(id, path, id == current);
    }

    public (Repository Repo, BuildResult Result) Build(string directory, string? repo = null, bool makeDefault = false)
    {
        // A default is a query preference, never an implicit destination for a destructive rebuild.
        var id = repo == null ? Local : Normalize(repo);
        var first = !File.Exists(defaultFile) && !File.Exists(IndexPath(Local));
        var result = IndexBuilder.Build(directory, IndexPath(id));
        if (makeDefault || (first && id != Local))
            SetDefault(id);
        return (Resolve(id), result);
    }

    public void SetDefault(string repo)
    {
        var item = Resolve(repo);
        using var index = new SchemaIndex(item.IndexPath);
        var temp = defaultFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, item.Id);
            File.Move(temp, defaultFile, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
