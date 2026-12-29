using Xunit;

namespace SchemaGraph.Tests;

public sealed class RepositoryCatalogTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("sg-repos-").FullName;
    private RepositoryCatalog Catalog => new(Path.Combine(root, ".schema-graph"));

    public void Dispose() => Directory.Delete(root, recursive: true);

    private string Source(string folder, string sql)
    {
        var path = Directory.CreateDirectory(Path.Combine(root, folder)).FullName;
        File.WriteAllText(Path.Combine(path, "schema.sql"), sql);
        return path;
    }

    [Fact]
    public void SameNamedObjectsAndTheirReferencesAreIsolated()
    {
        Catalog.Build(Source("sales", """
            CREATE TABLE dbo.Customer (OrderId int);
            GO
            CREATE PROC dbo.Lookup AS SELECT OrderId FROM dbo.Customer;
            """), "Sales");
        Catalog.Build(Source("support", """
            CREATE TABLE dbo.Customer (TicketId int);
            GO
            CREATE PROC dbo.Lookup AS SELECT TicketId FROM dbo.Customer JOIN dbo.Ticket ON 1=1;
            """), "support");

        Assert.Equal(["sales", "support"], Catalog.List().Select(r => r.Id));
        Assert.Equal("sales", Catalog.Resolve().Id);
        using var sales = new SchemaIndex(Catalog.Resolve().IndexPath);
        using var support = new SchemaIndex(Catalog.Resolve("SUPPORT").IndexPath);
        Assert.Contains("OrderId", Assert.Single(sales.Context("Lookup").Supporting).Sql);
        Assert.Contains("TicketId", Assert.Single(support.Context("Lookup").Supporting).Sql);
        Assert.Empty(sales.Search("TicketId"));
        Assert.Single(sales.Dependencies("Lookup"));
        Assert.Contains(support.Dependencies("Lookup"), edge => !edge.Resolved);
        Assert.Equal("sales", Catalog.Resolve().Id);
    }

    [Fact]
    public void LegacyIndexRemainsSelectableAndUnnamedBuildDoesNotOverwriteNamedDefault()
    {
        var local = Source("old", "CREATE TABLE dbo.Original (Id int);");
        IndexBuilder.Build(local, Path.Combine(root, ".schema-graph", "index.sqlite"));
        var other = Source("new", "CREATE TABLE dbo.Other (Id int);");
        Catalog.Build(other, "new-db");
        Assert.Equal("local", Catalog.Resolve().Id);
        Catalog.SetDefault("new-db");
        Catalog.Build(local);
        Assert.Equal("new-db", Assert.Single(Catalog.List(), r => r.IsDefault).Id);
        using var db = new SchemaIndex(Catalog.Resolve().IndexPath);
        Assert.Equal("dbo.Other", db.Get("Other").Name);
        Catalog.Build(local, makeDefault: true);
        Assert.Equal("local", Catalog.Resolve().Id);
    }

    [Fact]
    public void BadSelectionsAndFailedBuildsDoNotChangeTheDefaultOrReplaceOtherIndexes()
    {
        Assert.Empty(Catalog.List());
        var source = Source("source", "CREATE TABLE dbo.Original (Id int);");
        Catalog.Build(source, "a");
        Catalog.Build(source, "b", makeDefault: true);
        Assert.Throws<KeyNotFoundException>(() => Catalog.SetDefault("missing"));
        Assert.Throws<KeyNotFoundException>(() => Catalog.Resolve("missing"));
        var bad = Source("broken", "CREATE TABLE invalid (");
        Assert.Throws<InvalidDataException>(() => Catalog.Build(bad, "a", makeDefault: true));
        Assert.Throws<InvalidDataException>(() => Catalog.Build(bad, "c", makeDefault: true));
        Assert.Equal("b", Catalog.Resolve().Id);
        Assert.Equal(2, Catalog.List().Count);
        using var db = new SchemaIndex(Catalog.Resolve("a").IndexPath);
        Assert.Equal("dbo.Original", db.Get("Original").Name);
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("catalog/other")]
    [InlineData(@"catalog\other")]
    [InlineData("")]
    public void RejectsInvalidIdentifiers(string id)
    {
        Assert.Throws<ArgumentException>(() => Catalog.Resolve(id));
        Assert.Throws<ArgumentException>(() => Catalog.Build(root, id));
    }
}
