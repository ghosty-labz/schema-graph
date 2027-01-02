using Xunit;

namespace SchemaGraph.Tests;

public sealed class SchemaCheckerTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("schema-graph-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    private CheckResult Check(string sql, params string[] ignore)
    {
        File.WriteAllText(Path.Combine(root, "b.sql"), sql);
        return SchemaChecker.Check(root, design: true, ignore);
    }

    private const string Parents = """
        CREATE TABLE P (Id bigint PRIMARY KEY);
        CREATE TABLE Q (Id bigint PRIMARY KEY);
        CREATE TABLE R (A bigint, B bigint, PRIMARY KEY (A, B));

        """;

    // Each rule gets a definition it must report and the nearest one it must not.
    public static TheoryData<string, string, string> Cases => new()
    {
        { "untrusted-constraint",
            "CREATE TABLE T (Id bigint PRIMARY KEY, N int NOT NULL); ALTER TABLE T WITH NOCHECK ADD CONSTRAINT C CHECK (N > 0); ALTER TABLE T CHECK CONSTRAINT C;",
            "CREATE TABLE T (Id bigint PRIMARY KEY, N int NOT NULL); ALTER TABLE T WITH NOCHECK ADD CONSTRAINT C CHECK (N > 0); ALTER TABLE T WITH CHECK CHECK CONSTRAINT C;" },
        { "untrusted-constraint",
            "CREATE TABLE T (Id bigint PRIMARY KEY, N int NOT NULL CONSTRAINT C CHECK (N > 0)); ALTER TABLE T NOCHECK CONSTRAINT ALL;",
            "CREATE TABLE T (Id bigint PRIMARY KEY, N int NOT NULL CONSTRAINT C CHECK (N > 0)); ALTER TABLE T CHECK CONSTRAINT ALL;" },
        { "nullable-composite-fk",
            "CREATE TABLE T (Id bigint PRIMARY KEY, A bigint NULL, B bigint NULL, FOREIGN KEY (A, B) REFERENCES R (A, B));",
            "CREATE TABLE T (Id bigint PRIMARY KEY, A bigint NOT NULL, B bigint NULL, FOREIGN KEY (A, B) REFERENCES R (A, B));" },
        { "unchecked-range",
            "CREATE TABLE T (Id bigint PRIMARY KEY, StartsAt datetime2 NOT NULL, EndsAt datetime2 NOT NULL);",
            "CREATE TABLE T (Id bigint PRIMARY KEY, StartsAt datetime2 NOT NULL, EndsAt datetime2 NOT NULL, CHECK (EndsAt > StartsAt));" },
        { "unchecked-range",
            "CREATE TABLE T (Id bigint PRIMARY KEY, min_qty int NOT NULL, max_qty int NOT NULL);",
            "CREATE TABLE T (Id bigint PRIMARY KEY, StartTime time NOT NULL, EndTime time NOT NULL);" },
        { "unchecked-status",
            "CREATE TABLE T (Id bigint PRIMARY KEY, OrderStatus varchar(20) NOT NULL);",
            "CREATE TABLE T (Id bigint PRIMARY KEY, OrderStatus varchar(20) NOT NULL CHECK (OrderStatus IN ('open', 'done')));" },
        { "flag-beside-timestamp",
            "CREATE TABLE T (Id bigint PRIMARY KEY, IsVerified bit NOT NULL, VerifiedAt datetime2 NULL);",
            "CREATE TABLE T (Id bigint PRIMARY KEY, IsVerified AS (CASE WHEN VerifiedAt IS NULL THEN 0 ELSE 1 END), VerifiedAt datetime2 NULL);" },
        { "nullable-unique",
            "CREATE TABLE T (Id bigint PRIMARY KEY, Code int NULL UNIQUE);",
            "CREATE TABLE T (Id bigint PRIMARY KEY, Code int NULL); CREATE UNIQUE INDEX I ON T (Code) WHERE Code IS NOT NULL;" },
        { "nullable-check",
            "CREATE TABLE T (Id bigint PRIMARY KEY, N int NULL CHECK (N > 0));",
            "CREATE TABLE T (Id bigint PRIMARY KEY, N int NULL CHECK (N IS NULL OR N > 0));" },
        { "blank-default",
            "CREATE TABLE T (Id bigint PRIMARY KEY, Note nvarchar(50) NULL); ALTER TABLE T ADD CONSTRAINT D DEFAULT (N'') FOR Note;",
            "CREATE TABLE T (Id bigint PRIMARY KEY, Note nvarchar(50) NULL DEFAULT (N'none'));" },
        { "unconstrained-owners",
            "CREATE TABLE T (Id bigint PRIMARY KEY, PId bigint NULL REFERENCES P(Id), QId bigint NULL REFERENCES Q(Id));",
            "CREATE TABLE T (Id bigint PRIMARY KEY, PId bigint NOT NULL REFERENCES P(Id), QId bigint NULL REFERENCES Q(Id));" },
        { "polymorphic-reference",
            "CREATE TABLE T (Id bigint PRIMARY KEY, TargetType varchar(20) NOT NULL, TargetId bigint NOT NULL);",
            "CREATE TABLE T (TargetId bigint PRIMARY KEY, TargetType varchar(20) NOT NULL);" },
        { "cascade-into-history",
            "CREATE TABLE Payments (Id bigint PRIMARY KEY, PId bigint NOT NULL REFERENCES P(Id) ON DELETE CASCADE);",
            "CREATE TABLE PaymentMethods (Id bigint PRIMARY KEY, PId bigint NOT NULL REFERENCES P(Id) ON DELETE CASCADE);" },
        { "cascade-into-history",
            "CREATE TABLE AuditLog (Id bigint PRIMARY KEY, PId bigint NOT NULL REFERENCES P(Id) ON DELETE CASCADE);",
            "CREATE TABLE Invoice (Id bigint PRIMARY KEY); CREATE TABLE InvoiceLine (Id bigint PRIMARY KEY, InvoiceId bigint NOT NULL REFERENCES Invoice(Id) ON DELETE CASCADE);" },
        { "soft-delete-unique",
            "CREATE TABLE T (Id bigint PRIMARY KEY, Email varchar(99) NOT NULL UNIQUE, DeletedAt datetime2 NULL);",
            "CREATE TABLE T (Id bigint PRIMARY KEY, Email varchar(99) NOT NULL, DeletedAt datetime2 NULL); CREATE UNIQUE INDEX I ON T (Email) WHERE DeletedAt IS NULL;" },
        { "missing-primary-key",
            "CREATE TABLE T (Id bigint NOT NULL);",
            "CREATE TABLE T (Id bigint NOT NULL); IF 1 = 1 BEGIN ALTER TABLE [dbo].[t] ADD CONSTRAINT PK PRIMARY KEY (Id); END" },
        { "float-money",
            "CREATE TABLE T (Id bigint PRIMARY KEY, UnitPrice float NOT NULL);",
            "CREATE TABLE T (Id bigint PRIMARY KEY, UnitPrice decimal(19, 4) NOT NULL, Weight float NOT NULL);" },
        { "local-time-default",
            "CREATE TABLE T (Id bigint PRIMARY KEY, CreatedAt datetime2 NOT NULL DEFAULT (getdate()));",
            "CREATE TABLE T (Id bigint PRIMARY KEY, CreatedAt datetime2 NOT NULL DEFAULT (sysutcdatetime()));" },
        { "plaintext-secret",
            "CREATE TABLE T (Id bigint PRIMARY KEY, APIKey varchar(99) NOT NULL);",
            "CREATE TABLE T (Id bigint PRIMARY KEY, PasswordHash varchar(99) NOT NULL, TokenCount int NOT NULL);" },
        { "tenant-missing-from-fk",
            "CREATE TABLE A (Id bigint PRIMARY KEY, TenantId bigint NOT NULL); CREATE TABLE T (Id bigint PRIMARY KEY, TenantId bigint NOT NULL, AId bigint NOT NULL REFERENCES A(Id));",
            "CREATE TABLE A (TenantId bigint PRIMARY KEY); CREATE TABLE T (Id bigint PRIMARY KEY, TenantId bigint NOT NULL REFERENCES A(TenantId));" },
        { "missing-fk-index",
            "CREATE TABLE T (Id bigint PRIMARY KEY, PId bigint NOT NULL REFERENCES P(Id)); CREATE INDEX I ON T (Id, PId);",
            "CREATE TABLE T (Id bigint PRIMARY KEY, PId bigint NULL REFERENCES P(Id)); CREATE INDEX I ON T (PId) WHERE ([PId] IS NOT NULL);" },
        { "missing-fk-index",
            "CREATE TABLE T (Id bigint PRIMARY KEY, PId bigint NULL REFERENCES P(Id)); CREATE INDEX I ON T (PId) WHERE PId > 5;",
            "CREATE TABLE T (Id bigint PRIMARY KEY, A bigint NOT NULL, B bigint NOT NULL, FOREIGN KEY (A, B) REFERENCES R (A, B), INDEX I (B, A, Id));" },
        { "duplicate-index",
            "CREATE TABLE T (Id bigint PRIMARY KEY, N int NOT NULL); CREATE INDEX I ON T (N); CREATE INDEX J ON T (N);",
            "CREATE TABLE T (Id bigint PRIMARY KEY, N int NOT NULL); CREATE INDEX I ON T (N); CREATE INDEX J ON T (N) INCLUDE (Id);" },
        { "mutable-primary-key",
            "CREATE TABLE T (Email varchar(99) PRIMARY KEY);",
            "CREATE TABLE T (CountryCode varchar(2) PRIMARY KEY);" },
        { "narrow-identity",
            "CREATE TABLE T (Id int IDENTITY PRIMARY KEY);",
            "CREATE TABLE T (Id bigint IDENTITY PRIMARY KEY, N int NOT NULL);" },
        { "random-clustered-key",
            "CREATE TABLE T (Id uniqueidentifier NOT NULL DEFAULT (newid()) PRIMARY KEY);",
            "CREATE TABLE T (Id uniqueidentifier NOT NULL DEFAULT (newid()) PRIMARY KEY NONCLUSTERED);" },
        { "numbered-columns",
            "CREATE TABLE T (Id bigint PRIMARY KEY, Tag1 varchar(9) NULL, Tag2 varchar(9) NULL);",
            "CREATE TABLE T (Id bigint PRIMARY KEY, AddressLine1 varchar(9) NULL, AddressLine2 varchar(9) NULL);" },
        { "table-per-period",
            "CREATE TABLE Sales_2024 (Id bigint PRIMARY KEY); CREATE TABLE Sales_2025 (Id bigint PRIMARY KEY);",
            "CREATE TABLE Sales_2024 (Id bigint PRIMARY KEY); CREATE TABLE Sales (Id bigint PRIMARY KEY);" },
        { "legacy-datetime",
            "CREATE TABLE T (Id bigint PRIMARY KEY, At datetime NOT NULL);",
            "CREATE TABLE T (Id bigint PRIMARY KEY, At datetime2 NOT NULL);" }
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void ReportsTheDefectButNotItsNearestValidForm(string rule, string bad, string good)
    {
        Assert.Contains(Check(Parents + bad).Findings, f => f.Rule == rule);
        Assert.DoesNotContain(Check(Parents + good).Findings, f => f.Rule == rule);
    }

    [Fact]
    public void EveryRuleHasACase() =>
        Assert.Equal(SchemaChecker.Rules.Select(r => r.Id).Order(), Cases.Select(c => (string)c[0]).Distinct().Order());

    [Fact]
    public void CombinesFilesRegardlessOfOrderAndReportsWhereTheProblemIs()
    {
        File.WriteAllText(Path.Combine(root, "a.sql"), "\nALTER TABLE T ADD Price float NOT NULL;");
        var finding = Assert.Single(Check("CREATE TABLE T (Id bigint PRIMARY KEY);").Findings);
        Assert.Equal(("float-money", "warning", "dbo.T", "a.sql", 2L),
            (finding.Rule, finding.Level, finding.Table, finding.Path, finding.Line));
        Assert.Equal("https://dbdeslop.com/#exact-money-types", finding.Reference);
    }

    [Fact]
    public void SkipsTemporalHistoryTables()
    {
        var result = Check("""
            CREATE TABLE T (
                Id bigint PRIMARY KEY,
                ValidFrom datetime2 GENERATED ALWAYS AS ROW START NOT NULL,
                ValidTo datetime2 GENERATED ALWAYS AS ROW END NOT NULL,
                PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo)
            ) WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = dbo.THistory));
            CREATE TABLE dbo.THistory (Id bigint NOT NULL, ValidFrom datetime2 NOT NULL, ValidTo datetime2 NOT NULL);
            """);
        Assert.Equal(1, result.Tables);
        Assert.Empty(result.Findings);
    }

    [Fact]
    public void DesignRulesAreOptInAndRulesCanBeIgnored()
    {
        const string sql = "CREATE TABLE T (Id int IDENTITY NOT NULL);";
        Assert.Equal(["missing-primary-key", "narrow-identity"], Check(sql).Findings.Select(f => f.Rule).Order());
        Assert.Equal("missing-primary-key", Assert.Single(SchemaChecker.Check(root).Findings).Rule);
        Assert.Empty(Check(sql, "missing-primary-key", "narrow-identity").Findings);
        Assert.Throws<ArgumentException>(() => Check(sql, "no-such-rule"));
    }

    [Theory]
    [InlineData("CREATE TABLE T (")]
    [InlineData("SELECT 1;")]
    [InlineData("CREATE TABLE T (Id int); CREATE TABLE dbo.t (Id int);")]
    public void RefusesSourceItCannotCheck(string sql) => Assert.Throws<InvalidDataException>(() => Check(sql));
}
