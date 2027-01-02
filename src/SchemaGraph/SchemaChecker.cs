using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SchemaGraph;

/// <summary>A warning is wrong in nearly every schema it matches. A lead needs someone who knows the domain.</summary>
public record Finding(string Rule, string Level, string Table, string Path, long Line, string Message, string Reference);
public record CheckResult(int Tables, IReadOnlyList<Finding> Findings);
public record RuleInfo(string Id, string Level, string Slug, bool DesignOnly);

/// <summary>SQL Server translations of the https://dbdeslop.com rules that DDL alone can decide.</summary>
public static class SchemaChecker
{
    private sealed record Rule(string Id, string Level, string Slug, Func<Schema, IEnumerable<Hit>> Run, bool DesignOnly = false);
    private sealed record Hit(Table Table, string Path, int Line, string Message);
    private sealed record Schema(IReadOnlyList<Table> Tables)
    {
        private readonly Dictionary<string, Table> byName = Tables.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
        public Table? Find(string name) => byName.GetValueOrDefault(name);
    }

    // DesignOnly rules guide new tables. Most are tagged [design] at the source; nullable-check and
    // unconstrained-owners joined them because they mostly match ordinary optional columns.
    private static readonly Rule[] All =
    [
        new("untrusted-constraint", "warning", "sql-invariants", UntrustedConstraint),
        new("nullable-composite-fk", "warning", "sql-invariants", NullableCompositeForeignKey),
        new("unchecked-range", "lead", "sql-invariants", UncheckedRange),
        new("unchecked-status", "lead", "sql-invariants", UncheckedStatus),
        new("flag-beside-timestamp", "lead", "single-source-of-truth", FlagBesideTimestamp),
        new("nullable-unique", "warning", "nulls-and-collation", NullableUnique),
        new("nullable-check", "lead", "nulls-and-collation", NullableCheck, DesignOnly: true),
        new("blank-default", "lead", "nulls-and-collation", BlankDefault),
        new("unconstrained-owners", "lead", "polymorphic-rows", UnconstrainedOwners, DesignOnly: true),
        new("polymorphic-reference", "lead", "polymorphic-rows", PolymorphicReference),
        new("cascade-into-history", "warning", "on-delete-actions", CascadeIntoHistory),
        new("soft-delete-unique", "warning", "soft-deletes", SoftDeleteUnique),
        new("missing-primary-key", "warning", "normalize-and-key-tables", MissingPrimaryKey),
        new("float-money", "warning", "exact-money-types", FloatMoney),
        new("local-time-default", "lead", "temporal-types", LocalTimeDefault),
        new("plaintext-secret", "lead", "protect-secrets-and-columns", PlaintextSecret),
        new("tenant-missing-from-fk", "lead", "composite-tenant-fks", TenantMissingFromForeignKey),
        new("missing-fk-index", "warning", "index-joins-and-fks", MissingForeignKeyIndex),
        new("duplicate-index", "warning", "index-joins-and-fks", DuplicateIndex),
        new("mutable-primary-key", "lead", "normalize-and-key-tables", MutablePrimaryKey, DesignOnly: true),
        new("narrow-identity", "lead", "normalize-and-key-tables", NarrowIdentity, DesignOnly: true),
        new("random-clustered-key", "lead", "normalize-and-key-tables", RandomClusteredKey, DesignOnly: true),
        new("numbered-columns", "lead", "normalize-and-key-tables", NumberedColumns, DesignOnly: true),
        new("table-per-period", "lead", "normalize-and-key-tables", TablePerPeriod, DesignOnly: true),
        new("legacy-datetime", "lead", "temporal-types", LegacyDatetime, DesignOnly: true)
    ];

    public static IReadOnlyList<RuleInfo> Rules { get; } =
        All.Select(r => new RuleInfo(r.Id, r.Level, r.Slug, r.DesignOnly)).ToArray();

    public static CheckResult Check(string directory, bool design = false, IReadOnlyCollection<string>? ignore = null)
    {
        ignore ??= [];
        if (ignore.FirstOrDefault(id => All.All(r => r.Id != id)) is { } unknown)
            throw new ArgumentException($"Unknown rule: {unknown}. Rules: {string.Join(", ", All.Select(r => r.Id))}.");

        var schema = new Schema(TableModel.Load(directory));
        var findings = All.Where(r => (design || !r.DesignOnly) && !ignore.Contains(r.Id))
            .SelectMany(r => r.Run(schema).Select(h => new Finding(
                r.Id, r.Level, h.Table.Name, h.Path, h.Line, h.Message, $"https://dbdeslop.com/#{r.Slug}")))
            .OrderBy(f => f.Path, StringComparer.Ordinal).ThenBy(f => f.Line).ThenBy(f => f.Rule, StringComparer.Ordinal)
            .ToArray();
        return new(schema.Tables.Count, findings);
    }

    private static Hit At(Table t, string message) => new(t, t.Path, t.Line, message);
    private static Hit At(Table t, Column c, string message) => new(t, c.Path, c.Line, message);
    private static Hit At(Table t, Key k, string message) => new(t, k.Path, k.Line, message);
    private static Hit At(Table t, ForeignKey f, string message) => new(t, f.Path, f.Line, message);
    private static string List(IEnumerable<string> names) => string.Join(", ", names);
    private static bool Same(IEnumerable<string> a, IEnumerable<string> b) =>
        a.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(b);
    private static string Singular(string word) => word.Length > 3 && word.EndsWith('s') ? word[..^1] : word;

    private static IEnumerable<Hit> UntrustedConstraint(Schema schema) =>
        from t in schema.Tables
        from c in t.Constraints
        where c.Disabled || c.Untrusted
        select new Hit(t, c.Path, c.Line, c.Disabled
            ? $"Constraint {c.Name ?? "(unnamed)"} is disabled with NOCHECK."
            : $"Constraint {c.Name ?? "(unnamed)"} was added WITH NOCHECK, so existing rows may violate it. Run WITH CHECK CHECK CONSTRAINT.");

    private static IEnumerable<Hit> NullableCompositeForeignKey(Schema schema) =>
        from t in schema.Tables
        from f in t.ForeignKeys
        where f.Columns.Length > 1
        let nullable = f.Columns.Select(t.Column).OfType<Column>().Where(c => c.Nullable).ToArray()
        // A lone nullable column beside required ones (TenantId, ParentId) is how an optional parent is written.
        where nullable.Length > 1 && !t.CheckCovers(nullable)
        select At(t, f, $"Foreign key ({List(f.Columns)}) is not enforced when any of {List(nullable.Select(c => c.Name))} is NULL. Make them NOT NULL or CHECK that they are all set or all NULL.");

    private static readonly (string Low, string High)[] Bounds =
    [
        ("start", "end"), ("starts", "ends"), ("started", "ended"), ("begin", "end"), ("from", "to"),
        ("min", "max"), ("minimum", "maximum")
    ];

    private static IEnumerable<Hit> UncheckedRange(Schema schema) =>
        from t in schema.Tables
        from low in t.Columns
        // Time of day wraps: a night shift starts after it ends.
        where (low.IsTemporal && low.Type != "time" || low.IsNumeric) && !t.IsForeignKey(low) && !t.PeriodColumns.Contains(low.Name)
        from bound in Bounds
        where low.Words.Contains(bound.Low)
        let wanted = low.Words.Select(w => w == bound.Low ? bound.High : w).ToArray()
        let high = t.Columns.FirstOrDefault(c => c.Words.SequenceEqual(wanted))
        where high != null && high.Type == low.Type && !t.CheckCovers(low, high)
        select At(t, low, $"No CHECK orders {low.Name} and {high.Name}, so an inverted range can be stored.");

    private static IEnumerable<Hit> UncheckedStatus(Schema schema) =>
        from t in schema.Tables
        from c in t.Columns
        where c.IsText && c.Words is [.., "status"] && !t.IsForeignKey(c) && !t.CheckCovers(c)
        select At(t, c, $"{c.Name} accepts any text. Add CHECK ({c.Name} IN (...)) or a foreign key to a lookup table.");

    private static IEnumerable<Hit> FlagBesideTimestamp(Schema schema) =>
        from t in schema.Tables
        from flag in t.Columns
        where flag.Type == "bit"
        let fact = flag.Words.SkipWhile(w => w is "is" or "has" or "was").ToArray()
        where fact.Length > 0
        from time in t.Columns
        where time.IsTemporal && time.Words.Length > fact.Length && time.Words.Take(fact.Length).SequenceEqual(fact)
            && time.Words.Skip(fact.Length).All(w => w is "at" or "on" or "date" or "time" or "utc")
            && !t.CheckCovers(flag, time)
        select At(t, flag, $"{flag.Name} and {time.Name} can contradict each other. Derive one from the other or bind them with a CHECK.");

    private static IEnumerable<Hit> NullableUnique(Schema schema) =>
        from t in schema.Tables
        from k in t.Keys
        where k.Unique && !k.Primary && k.Filter == null && k.Columns.Length > 0
            && k.Columns.All(c => t.Column(c) is { Nullable: true })
        select At(t, k, $"SQL Server allows only one row where ({List(k.Columns)}) is NULL. Use a unique index filtered with IS NOT NULL, or make the column NOT NULL.");

    private static IEnumerable<Hit> NullableCheck(Schema schema) =>
        from t in schema.Tables
        from c in t.Columns
        where c.Nullable && t.Checks.Any(x => x.Columns.Count == 1 && x.Columns.Contains(c.Name) && !x.TestsNull)
        select At(t, c, $"The CHECK on {c.Name} passes when it is NULL. Add NOT NULL if a value is required.");

    private static IEnumerable<Hit> BlankDefault(Schema schema) =>
        from t in schema.Tables
        from c in t.Columns
        where c.Default is "''" or "n''"
        select At(t, c, $"{c.Name} defaults to an empty string. Use NULL for an absent value.");

    private static IEnumerable<Hit> UnconstrainedOwners(Schema schema) =>
        from t in schema.Tables
        let owners = t.ForeignKeys.Where(f => f.Columns.Length == 1).ToArray()
        let columns = owners.Select(f => t.Column(f.Columns[0])).OfType<Column>().ToArray()
        // One required parent means the others are ordinary optional references, not alternative owners.
        where t.ForeignKeys.Count > 1 && owners.Length == t.ForeignKeys.Count && columns.Length == owners.Length
            && columns.All(c => c.Nullable)
            && owners.Select(f => f.Parent).Distinct(StringComparer.OrdinalIgnoreCase).Count() == owners.Length
            && !t.CheckCovers(columns)
        select At(t, $"Every parent ({List(columns.Select(c => c.Name))}) is optional. If a row must have exactly one owner, add a CHECK.");

    private static IEnumerable<Hit> PolymorphicReference(Schema schema) =>
        from t in schema.Tables
        from type in t.Columns
        where type.IsText && type.Words is [_, .., "type"] && !t.IsForeignKey(type)
        let wanted = type.Words.SkipLast(1).Append("id").ToArray()
        from id in t.Columns
        where id.Words.SequenceEqual(wanted) && !t.IsForeignKey(id)
            && t.PrimaryKey?.Columns.Contains(id.Name, StringComparer.OrdinalIgnoreCase) != true
        select At(t, type, $"{type.Name}/{id.Name} cannot have a foreign key, so deleting a target orphans rows. Prefer one nullable foreign key per target and a CHECK.");

    private static readonly HashSet<string> HistoryWords =
        ["payment", "invoice", "ledger", "charge", "refund", "audit", "transaction", "receipt"];

    private static IEnumerable<Hit> CascadeIntoHistory(Schema schema)
    {
        return from t in schema.Tables
               where IsHistory(t.NameWords)
               from f in t.ForeignKeys
               // Invoice -> InvoiceLine is an aggregate deleting its own parts.
               where f.OnDelete == DeleteUpdateAction.Cascade && !IsHistory(Table.Words(f.Parent[(f.Parent.LastIndexOf('.') + 1)..]))
               select At(t, f, $"Deleting from {f.Parent} erases {t.Name} history. Use NO ACTION.");

        static bool IsHistory(string[] words) => words.Any(w => HistoryWords.Contains(Singular(w)))
            && Singular(words[^1]) is not ("method" or "type" or "status" or "setting" or "provider" or "term");
    }

    private static IEnumerable<Hit> SoftDeleteUnique(Schema schema) =>
        from t in schema.Tables
        let marker = t.Columns.FirstOrDefault(c => (c.Type == "bit" || c.IsTemporal)
            && c.Words.SkipWhile(w => w == "is").ToArray() is ["deleted" or "archived", .. var rest]
            && rest.All(w => w is "at" or "on" or "date" or "time" or "utc"))
        where marker != null
        from k in t.Keys
        where k.Unique && !k.Primary && !k.Columns.Concat(k.FilterColumns).Contains(marker.Name, StringComparer.OrdinalIgnoreCase)
            // Uniqueness of a generated identifier is never reclaimed.
            && !k.Columns.Any(c => t.Column(c) is { Identity: true } or { Type: "uniqueidentifier" } && !t.IsForeignKey(t.Column(c)!))
        select At(t, k, $"Rows marked by {marker.Name} still occupy unique ({List(k.Columns)}), blocking reuse. Filter the unique index to active rows.");

    private static IEnumerable<Hit> MissingPrimaryKey(Schema schema) =>
        schema.Tables.Where(t => t.PrimaryKey == null).Select(t => At(t, "Table has no primary key."));

    private static readonly HashSet<string> MoneyWords =
        ["price", "amount", "balance", "cost", "fee", "tax", "subtotal", "salary", "payment", "refund"];

    private static IEnumerable<Hit> FloatMoney(Schema schema) =>
        from t in schema.Tables
        from c in t.Columns
        where c.Type is "float" or "real" && c.Words.Any(w => MoneyWords.Contains(w) || MoneyWords.Contains(Singular(w)))
        select At(t, c, $"{c.Name} stores money as {c.Type}, which cannot represent decimal amounts exactly. Use decimal.");

    private static IEnumerable<Hit> LocalTimeDefault(Schema schema) =>
        from t in schema.Tables
        let columns = t.Columns.Where(c => c.Type != "date" && c.Default is "getdate" or "sysdatetime" or "current_timestamp").ToArray()
        where columns.Length > 0
        select At(t, columns[0], $"Default for {List(columns.Select(c => c.Name))} is the server's local time with no offset. Use SYSUTCDATETIME(), or SYSDATETIMEOFFSET() with datetimeoffset.");

    private static IEnumerable<Hit> PlaintextSecret(Schema schema) =>
        from t in schema.Tables
        from c in t.Columns
        where c.IsText && c.Words is [.., "password" or "token" or "secret"] or [.., "api" or "private", "key"] or [.., "reset", "code"]
        where !c.Words.Any(w => w is "hash" or "hashed" or "encrypted")
        select At(t, c, $"{c.Name} looks like a plaintext secret. Store a hash, or name it for the encryption it uses.");

    private static IEnumerable<Hit> TenantMissingFromForeignKey(Schema schema)
    {
        var gaps = (from t in schema.Tables
                    from tenant in t.Columns
                    where tenant.Words is ["tenant" or "org" or "organization" or "organisation" or "workspace", "id"]
                    from f in t.ForeignKeys
                    where !f.Columns.Contains(tenant.Name, StringComparer.OrdinalIgnoreCase)
                    let parent = schema.Find(f.Parent)
                    where parent?.Column(tenant.Name) != null
                        && !(parent.PrimaryKey is { } key && Same(key.Columns, [tenant.Name]))
                    select (Table: t, Key: f, Tenant: tenant.Name)).ToArray();
        // One schema-wide decision, so one finding.
        if (gaps.Length > 0)
            yield return At(gaps[0].Table, gaps[0].Key,
                $"{gaps.Length} foreign key(s) omit {gaps[0].Tenant}, so a row can point at another tenant's parent: "
                + List(gaps.Select(g => $"{g.Table.Name} ({List(g.Key.Columns)})")) + ".");
    }

    private static IEnumerable<Hit> MissingForeignKeyIndex(Schema schema) =>
        from t in schema.Tables
        from f in t.ForeignKeys
        where !t.Keys.Any(k => k.Columns.Length >= f.Columns.Length && Same(k.Columns.Take(f.Columns.Length), f.Columns)
            && (k.Filter == null || f.Columns.Length == 1 && k.Filter == $"{f.Columns[0].ToLowerInvariant()} is not null"))
        select At(t, f, $"No index leads with ({List(f.Columns)}), so deleting from {f.Parent} scans this table.");

    private static IEnumerable<Hit> DuplicateIndex(Schema schema) =>
        from t in schema.Tables
        from pair in t.Keys.Select((key, i) => (key, i))
        let first = t.Keys.Take(pair.i).FirstOrDefault(k => k.Filter == pair.key.Filter && k.Unique == pair.key.Unique
            && k.Columns.SequenceEqual(pair.key.Columns, StringComparer.OrdinalIgnoreCase)
            && Same(k.Included, pair.key.Included))
        where first != null
        select At(t, pair.key, $"{pair.key.Name ?? "Index"} has the same key ({List(pair.key.Columns)}) as {first.Name ?? "an earlier index"}.");

    private static IEnumerable<Hit> MutablePrimaryKey(Schema schema) =>
        from t in schema.Tables
        where t.PrimaryKey is { Columns.Length: 1 }
        let c = t.Column(t.PrimaryKey!.Columns[0])
        where c is { IsText: true, Words: [.., "email" or "slug" or "username" or "phone"] or [.., "email", "address"]
            or [.., "user", "name"] or [.., "phone", "number"] }
        select At(t, c, $"{c.Name} can change, but it is the primary key. Use a surrogate key and a UNIQUE constraint.");

    private static IEnumerable<Hit> NarrowIdentity(Schema schema) =>
        from t in schema.Tables
        from c in t.Columns
        where c.Identity && c.Type is "int" or "smallint" or "tinyint"
        select At(t, c, $"Identity {c.Name} is only {c.Type}. Use bigint unless the table is known to stay small.");

    private static IEnumerable<Hit> RandomClusteredKey(Schema schema) =>
        from t in schema.Tables
        // A primary key is clustered unless it says otherwise or another index already is.
        let clustered = t.Keys.FirstOrDefault(k => k.Clustered == true) ?? t.Keys.FirstOrDefault(k => k.Primary && k.Clustered == null)
        where clustered is { Columns.Length: > 0 }
        let c = t.Column(clustered.Columns[0])
        where c is { Type: "uniqueidentifier", Default: "newid" }
        select At(t, c, $"The clustered index leads with random {c.Name} values, causing page splits. Use NEWSEQUENTIALID() or a nonclustered key.");

    private static IEnumerable<Hit> NumberedColumns(Schema schema) =>
        from t in schema.Tables
        from g in t.Columns.Where(c => c.Words.Length > 1 && c.Words[^1].All(char.IsDigit))
            .GroupBy(c => (Stem: string.Join(" ", c.Words.SkipLast(1)), c.Type))
        where g.Any(c => c.Words[^1] == "1") && g.Any(c => c.Words[^1] == "2")
            && !g.First().Words.Any(w => w is "address" or "line" or "street")
        select At(t, g.First(), $"{List(g.Select(c => c.Name))} repeat one fact. Move them to a child table.");

    private static IEnumerable<Hit> TablePerPeriod(Schema schema) =>
        from g in schema.Tables
            .Where(t => t.NameWords.Any(w => w.Length is 4 or 6 or 8 && w.All(char.IsDigit) && w[..2] is "19" or "20"))
            .GroupBy(t => string.Join(" ", t.NameWords.Where(w => !w.All(char.IsDigit))))
        where g.Count() > 1
        select At(g.First(), $"{List(g.Select(t => t.Name))} split one table by period. Use one partitioned table.");

    private static IEnumerable<Hit> LegacyDatetime(Schema schema) =>
        from t in schema.Tables
        let columns = t.Columns.Where(c => c.Type is "datetime" or "smalldatetime").ToArray()
        where columns.Length > 0
        select At(t, columns[0], $"Legacy datetime type on {List(columns.Select(c => c.Name))}. Use datetimeoffset, or datetime2 in UTC.");
}
