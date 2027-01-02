using Dapper;
using Microsoft.Data.Sqlite;

namespace SchemaGraph;

public record BuildResult(int Files, int Objects, int Dependencies, int Unresolved);

public static class IndexBuilder
{
    private const int ApplicationId = 0x53475250; // SGRP

    public static BuildResult Build(string directory, string indexPath)
    {
        var root = Path.GetFullPath(directory);
        var path = Path.GetFullPath(indexPath);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"SQL directory not found: {root}");

        var replace = File.Exists(path);
        if (replace)
        {
            using var existing = Open(path);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var result = Populate(root, temp);
            File.Move(temp, path, overwrite: replace);
            return result;
        }
        finally
        {
            File.Delete(temp);
        }
    }

    internal static SqliteConnection Open(string path, bool create = false)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(path),
            Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        try
        {
            connection.Open();
            if (!create && connection.ExecuteScalar<int>("PRAGMA application_id") != ApplicationId)
                throw new InvalidDataException($"Not a Schema Graph index: {path}");
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static BuildResult Populate(string root, string path)
    {
        using var db = Open(path, create: true);
        using var tx = db.BeginTransaction();
        db.Execute($"""
            PRAGMA application_id = {ApplicationId};
            CREATE TABLE objects (
                name TEXT COLLATE NOCASE PRIMARY KEY,
                kind TEXT NOT NULL, path TEXT NOT NULL, line INTEGER NOT NULL, sql TEXT NOT NULL
            );
            CREATE TABLE dependencies (
                source TEXT COLLATE NOCASE NOT NULL REFERENCES objects(name),
                relation TEXT NOT NULL,
                target TEXT COLLATE NOCASE NOT NULL,
                PRIMARY KEY (source, relation, target)
            );
            CREATE INDEX reverse_dependencies ON dependencies(target);
            CREATE VIRTUAL TABLE object_search USING fts5(name, sql, content='objects');
            """, transaction: tx);

        var parser = new SqlSource();
        var files = 0;
        var objects = 0;
        foreach (var file in SqlFiles(root))
        {
            files++;
            var relative = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            foreach (var item in parser.Parse(relative, File.ReadAllText(file)))
            {
                var obj = item.Definition;
                var inserted = db.Execute("""
                    INSERT INTO objects VALUES (@Name, @Kind, @Path, @Line, @Sql)
                    ON CONFLICT(name) DO NOTHING
                    """, obj, tx);
                if (inserted == 0)
                {
                    var previous = db.QuerySingle<string>(
                        "SELECT path || ':' || line FROM objects WHERE name = @Name", new { obj.Name }, tx);
                    throw new InvalidDataException(
                        $"Duplicate definition for {obj.Name}: {previous} and {obj.Path}:{obj.Line}.");
                }
                objects++;
                db.Execute("""
                    INSERT OR IGNORE INTO dependencies VALUES (@Source, @Relation, @Target)
                    """, item.References.Select(r => new { Source = obj.Name, r.Relation, r.Target }), tx);
            }
        }
        if (objects == 0)
            throw new InvalidDataException($"No supported SQL definitions found in {root}.");

        db.Execute("INSERT INTO object_search(object_search) VALUES('rebuild')", transaction: tx);
        var count = db.ExecuteScalar<int>("SELECT count(*) FROM dependencies", transaction: tx);
        var unresolved = db.ExecuteScalar<int>("""
            SELECT count(*) FROM dependencies d LEFT JOIN objects o ON o.name = d.target
            WHERE o.name IS NULL
            """, transaction: tx);
        tx.Commit();
        return new(files, objects, count, unresolved);
    }

    internal static IEnumerable<string> SqlFiles(string root)
    {
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos("*", options)
                     .OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            if (entry is DirectoryInfo)
            {
                if (entry.Name is ".git" or "bin" or "obj" or ".schema-graph" or "node_modules")
                    continue;
                foreach (var file in SqlFiles(entry.FullName))
                    yield return file;
            }
            else if (entry.Extension.Equals(".sql", StringComparison.OrdinalIgnoreCase))
                yield return entry.FullName;
        }
    }
}
