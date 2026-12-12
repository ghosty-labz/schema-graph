using Microsoft.Data.Sqlite;
using Xunit;

namespace SchemaGraph.Tests;

public sealed class IndexTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("schema-graph-").FullName;
    private string IndexPath => Path.Combine(root, "test.sqlite");

    public void Dispose() => Directory.Delete(root, recursive: true);

    private BuildResult Build(string sql)
    {
        File.WriteAllText(Path.Combine(root, "Objects.SQL"), sql);
        return IndexBuilder.Build(root, IndexPath);
    }

    [Fact]
    public void StoresExactStatementsAndSearchesSourceWithoutReopeningFiles()
    {
        const string table = "CREATE TABLE [sales].[Order] (Id int PRIMARY KEY);";
        const string proc = """
            CREATE OR ALTER PROC [sales].GetOrder @Id int AS
            BEGIN
                -- look up firmware versions
                SELECT Id FROM [sales].[Order] WHERE Id = @Id;
            END;
            """;
        var result = Build($"{table}\nGO\n{proc}");
        File.Delete(Path.Combine(root, "Objects.SQL"));
        using var db = new SchemaIndex(IndexPath);
        Assert.Equal(new BuildResult(1, 2, 1, 0), result);
        var context = db.Context("[SALES].[getorder]");
        Assert.Equal(new Definition("sales.GetOrder", "procedure", "Objects.SQL", 3, proc), context.Root);
        Assert.Equal(table, Assert.Single(context.Supporting).Sql);
        Assert.Equal("sales.GetOrder", Assert.Single(db.Search("firmware ver")).Name);
        Assert.Empty(db.Search("firmware OR missing"));
        Assert.Throws<KeyNotFoundException>(() => db.Get("dbo.GetOrder"));
    }

    [Fact]
    public void TracksAliasesWritesCallsAndForeignKeysWithoutInventingLocalTables()
    {
        Build("""
            CREATE TABLE dbo.Parent (Id int PRIMARY KEY);
            CREATE TABLE Child (Id int REFERENCES dbo.Parent(Id));
            GO
            CREATE PROC dbo.SaveChild AS
            BEGIN
                CREATE TABLE #stage (Id int);
                INSERT #stage SELECT Id FROM dbo.Parent;
                INSERT dbo.Child SELECT Id FROM #stage;
                UPDATE c SET Id = p.Id FROM dbo.Child AS c JOIN dbo.Parent p ON c.Id = p.Id;
                DELETE c FROM dbo.Child c WHERE c.Id = 1;
                EXEC dbo.Notify;
            END;
            """);
        using var db = new SchemaIndex(IndexPath);
        var edges = db.Dependencies("SaveChild");
        Assert.Equal(4, edges.Count);
        Assert.Contains(new Edge("dbo.SaveChild", "WRITES", "dbo.Child", "table"), edges);
        Assert.Contains(new Edge("dbo.SaveChild", "READS", "dbo.Child", "table"), edges);
        Assert.Contains(new Edge("dbo.SaveChild", "READS", "dbo.Parent", "table"), edges);
        Assert.Contains(new Edge("dbo.SaveChild", "CALLS", "dbo.Notify", null), edges);
        Assert.Equal("FOREIGN_KEY", Assert.Single(db.Dependencies("Child")).Relation);
    }

    [Fact]
    public void DistinguishesQuotedDotsFromDatabaseQualifiers()
    {
        Build("""
            CREATE TABLE [dbo].[Customer.History] (Id int);
            GO
            CREATE PROC dbo.History AS
            BEGIN
                SELECT Id FROM dbo.[Customer.History];
                SELECT Id FROM dbo.Customer.History;
            END;
            """);
        using var db = new SchemaIndex(IndexPath);
        var context = db.Context("History");
        Assert.Equal(db.Get("[dbo].[Customer.History]"), Assert.Single(context.Supporting));
        Assert.Contains(new Edge("dbo.History", "READS", "dbo.Customer.History", null), context.Dependencies);
    }

    [Fact]
    public void CteNamesDoNotLeakAcrossStatements()
    {
        Build("""
            CREATE PROC dbo.P AS
            BEGIN
                WITH items AS (SELECT Id FROM dbo.Device)
                SELECT Id FROM items;
                WITH temp AS (SELECT Id FROM dbo.Device)
                SELECT Id FROM temp;
                SELECT Id FROM items;
            END;
            """);
        using var db = new SchemaIndex(IndexPath);
        Assert.Equal(["dbo.Device", "dbo.items"], db.Dependencies("P").Select(e => e.Target));
    }

    [Fact]
    public void TraversesCyclesAndViewsInBothDirections()
    {
        Build("""
            CREATE TABLE dbo.Items (Id int);
            GO
            CREATE VIEW dbo.ActiveItems AS SELECT Id FROM dbo.Items;
            GO
            CREATE PROC dbo.A AS EXEC dbo.B;
            GO
            CREATE PROC dbo.B AS
            BEGIN
                SELECT * FROM dbo.ActiveItems;
                EXEC dbo.a;
            END;
            """);
        using var db = new SchemaIndex(IndexPath);
        Assert.Single(db.Dependencies("A"));
        Assert.Equal(4, db.Dependencies("A", deep: true).Count);
        Assert.Equal(4, db.Dependencies("Items", deep: true, reverse: true).Count);
        var context = db.Context("A");
        Assert.Equal(["dbo.ActiveItems", "dbo.B", "dbo.Items"], context.Supporting.Select(d => d.Name));
    }

    [Fact]
    public void IncludesFunctionDefinitionsButDoesNotExpandUnrelatedForeignKeyTrees()
    {
        Build("""
            CREATE TABLE dbo.Account (Id int PRIMARY KEY);
            CREATE TABLE dbo.Device (Id int REFERENCES dbo.Account(Id));
            GO
            CREATE FUNCTION dbo.Label(@Id int) RETURNS int AS BEGIN RETURN @Id; END;
            GO
            CREATE FUNCTION dbo.Devices() RETURNS TABLE AS RETURN (SELECT Id FROM dbo.Device);
            GO
            CREATE PROC dbo.ListDevices AS SELECT dbo.Label(Id) FROM dbo.Devices();
            """);
        using var db = new SchemaIndex(IndexPath);
        var context = db.Context("ListDevices");
        Assert.Equal(["dbo.Device", "dbo.Devices", "dbo.Label"], context.Supporting.Select(d => d.Name));
        Assert.Contains(new Edge("dbo.Device", "FOREIGN_KEY", "dbo.Account", "table"), context.Dependencies);
    }

    [Fact]
    public void ReportsUnknownAndDynamicTargetsRatherThanGuessing()
    {
        var result = Build("""
            CREATE TABLE dbo.Device (Id int);
            GO
            CREATE PROC dbo.Run AS
            BEGIN
                EXEC(N'SELECT * FROM dbo.Device');
                SELECT * FROM Archive.dbo.Device;
            END;
            """);
        using var db = new SchemaIndex(IndexPath);
        Assert.Equal(2, result.Unresolved);
        var context = db.Context("Run");
        Assert.Empty(context.Supporting);
        Assert.All(context.Dependencies, edge => Assert.False(edge.Resolved));
        Assert.Contains(context.Dependencies, edge => edge.Target == "Archive.dbo.Device");
    }

    [Theory]
    [InlineData("CREATE TABLE Invalid (")]
    [InlineData("CREATE TABLE T (Id int); CREATE TABLE dbo.t (X int);")]
    [InlineData("-- no objects")]
    public void FailedRebuildPreservesLastIndex(string invalid)
    {
        Build("CREATE TABLE dbo.Original (Id int);");
        Assert.Throws<InvalidDataException>(() => Build(invalid));
        using var db = new SchemaIndex(IndexPath);
        Assert.Equal("dbo.Original", db.Get("Original").Name);
    }

    [Fact]
    public void RebuildDropsStaleDefinitionsAndSkipsBuildOutputs()
    {
        var bin = Directory.CreateDirectory(Path.Combine(root, "bin"));
        File.WriteAllText(Path.Combine(bin.FullName, "generated.sql"), "CREATE TABLE Invalid (");
        Build("CREATE TABLE dbo.Original (Id int);");
        Build("CREATE TABLE dbo.Replacement (Id int);");
        using var db = new SchemaIndex(IndexPath);
        Assert.Empty(db.Search("Original"));
        Assert.Single(db.Search("Replacement"));
    }

    [Fact]
    public void RefusesToOverwriteAnUnrelatedDatabase()
    {
        using var db = new SqliteConnection($"Data Source={IndexPath};Pooling=false");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "CREATE TABLE Important (id INTEGER)";
        cmd.ExecuteNonQuery();
        db.Close();
        Assert.Throws<InvalidDataException>(() => Build("CREATE TABLE dbo.Device (Id int);"));
        db.Open();
        cmd.CommandText = "SELECT count(*) FROM Important";
        Assert.Equal(0L, cmd.ExecuteScalar());
    }
}
