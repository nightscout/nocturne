using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Match = System.Text.RegularExpressions.Match;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Every migration says whether it is safe to apply while the previous version still serves
/// (<see cref="OverlapSafeAttribute"/>, <see cref="NotOverlapSafeAttribute"/>), so an operator can
/// ask before an update (<see cref="MigrationPlan"/>). The rule is in
/// <c>docs/postgres/overlap-safe-migrations.md</c>.
/// <para>
/// A migration declared safe never removes, renames or retypes a table or a column, whatever its
/// reason. One whose <c>Up</c> does anything else the rule usually forbids, runs raw SQL or calls a
/// helper must say why an older version is unaffected. The match is syntactic and over-reports on
/// purpose: the reason is for the reviewer, and the guard proves nothing about it. It cannot see SQL
/// that <c>Up</c> takes from outside its own body, or a change of meaning that leaves the schema alone.
/// </para>
/// </summary>
[Trait("Category", "Unit")]
public class MigrationOverlapDeclarationGuardTests
{
    /// <summary>
    /// The newest migration that predates the rule. It and every migration before it may carry no
    /// declaration; <see cref="MigrationPlan"/> reads such a migration as not overlap-safe.
    /// </summary>
    private const string LastUndeclared = "20261210023642_RetireAapsIcfgInsulinRepairJobV2";

    private static readonly IReadOnlyDictionary<string, TypeInfo> Migrations = ReadMigrations();

    [Fact]
    public void EveryMigrationAfterTheRuleIsDeclared()
    {
        var undeclared = Migrations
            .Where(m => string.CompareOrdinal(m.Key, LastUndeclared) > 0)
            .Where(m => Declarations(m.Value) != 1)
            .Select(m => m.Key)
            .ToList();

        undeclared.Should().BeEmpty(
            "every migration carries exactly one of [OverlapSafe] and [NotOverlapSafe(\"reason\")], so "
            + "an operator can tell whether an update may run beside the previous version; see "
            + "docs/postgres/overlap-safe-migrations.md");
    }

    [Fact]
    public void TheLastUndeclaredMigrationExists()
    {
        Migrations.Keys.Should().Contain(LastUndeclared,
            "the cutoff names a real migration, or every migration before a renamed one escapes the rule");
    }

    [Fact]
    public void EveryReasonSaysSomething()
    {
        var blank = Migrations
            .Where(m => m.Value.GetCustomAttribute<NotOverlapSafeAttribute>() is { } notSafe
                && string.IsNullOrWhiteSpace(notSafe.Reason)
                || m.Value.GetCustomAttribute<OverlapSafeAttribute>() is { Reason: { } reason }
                && string.IsNullOrWhiteSpace(reason))
            .Select(m => m.Key)
            .ToList();

        blank.Should().BeEmpty("a reason is what the reviewer and the operator read");
    }

    /// <summary>
    /// A removal is safe at most for the version just before it, which stopped using the thing. An
    /// instance updated across several versions runs an older one beside it, so a removal is never
    /// declared safe, whatever the reason: that keeps every safe migration safe for every older
    /// version, and a plan of several versions' migrations as safe as each of them. A changed column
    /// type is refused the same way: it narrows what an older version may write, or rewrites the
    /// table under a lock that stops that version's reads and writes until it is done.
    /// </summary>
    [Fact]
    public void NoMigrationDeclaredSafeRemovesRenamesOrRetypes()
    {
        var offenders = Migrations
            .Where(m => m.Value.GetCustomAttribute<OverlapSafeAttribute>() is not null)
            .SelectMany(m => Offences("a reason", MigrationSourceFiles.UpBody(File(m.Key)))
                .Select(operation => $"{m.Key}: {operation}"))
            .ToList();

        offenders.Should().BeEmpty(
            "a migration that drops, renames or retypes a table or a column is [NotOverlapSafe(\"what it removes\")], "
            + "even when the previous version no longer uses it; see docs/postgres/overlap-safe-migrations.md");
    }

    [Fact]
    public void AMigrationDeclaredSafeWithoutAReasonDoesNothingTheRuleForbids()
    {
        var offenders = Migrations
            .Where(m => m.Value.GetCustomAttribute<OverlapSafeAttribute>() is { Reason: null })
            .SelectMany(m => Offences(null, MigrationSourceFiles.UpBody(File(m.Key)))
                .Select(operation => $"{m.Key}: {operation}"))
            .ToList();

        offenders.Should().BeEmpty(
            "a migration declared [OverlapSafe] that alters, tightens or writes to something an older "
            + "version may use, runs raw SQL or calls a helper gives [OverlapSafe(\"why it is unaffected\")], "
            + "or is [NotOverlapSafe(\"what breaks\")]; see docs/postgres/overlap-safe-migrations.md");
    }

    [Theory]
    [InlineData("migrationBuilder.DropColumn(name: \"x\", table: \"t\");", "drops a column")]
    [InlineData("migrationBuilder.DropTable(name: \"t\");", "drops a table")]
    [InlineData("migrationBuilder.RenameColumn(name: \"a\", table: \"t\", newName: \"b\");", "renames a column")]
    [InlineData("migrationBuilder.RenameTable(name: \"t\", newName: \"u\");", "renames a table")]
    [InlineData("migrationBuilder.AlterColumn<int>(name: \"x\", table: \"t\", nullable: true);", "alters a column")]
    [InlineData("migrationBuilder.AlterColumn<long>(name: \"x\", table: \"t\", type: \"bigint\", oldClrType: typeof(int), oldType: \"integer\");", "changes a column's type")]
    [InlineData("migrationBuilder.AlterColumn<string>(name: \"x\", table: \"t\", type: \"character varying(16)\", oldType: \"character varying(64)\");", "changes a column's type")]
    [InlineData("migrationBuilder.AlterColumn<string>(name: \"x\", table: \"t\", type: \"character varying(64)\", oldType: \"character varying(16)\");", "widens a column's type")]
    [InlineData("migrationBuilder.AlterColumn<string>(name: \"x\", table: \"t\", type: \"text\", oldType: \"character varying(16)\");", "widens a column's type")]
    [InlineData("migrationBuilder.AddColumn<int>(name: \"x\", table: \"t\", type: \"integer\", nullable: false);", "adds a required column with no default")]
    [InlineData("migrationBuilder.AddCheckConstraint(name: \"c\", table: \"t\", sql: \"x > 0\");", "adds a constraint")]
    [InlineData("migrationBuilder.AddForeignKey(name: \"f\", table: \"t\", column: \"x\", principalTable: \"u\");", "adds a constraint")]
    [InlineData("migrationBuilder.CreateIndex(name: \"i\", table: \"t\", column: \"x\", unique: true);", "adds a unique index")]
    [InlineData("ConcurrentIndexBuilder.BuildUnique(migrationBuilder, \"i\", \"CREATE UNIQUE INDEX i ON t (x)\");", "adds a unique index")]
    [InlineData("migrationBuilder.Sql(\"UPDATE treatments SET entered_by = NULL;\");", "updates rows")]
    [InlineData("migrationBuilder.Sql(\"UPDATE ONLY treatments AS t SET x = 1;\");", "updates rows")]
    [InlineData("migrationBuilder.Sql(\"DELETE FROM job_ledger WHERE job = 'x';\");", "deletes rows")]
    [InlineData("migrationBuilder.Sql(\"TRUNCATE job_ledger;\");", "deletes rows")]
    [InlineData("migrationBuilder.Sql(\"ALTER TABLE t DROP COLUMN x;\");", "drops something")]
    [InlineData("migrationBuilder.Sql(\"ALTER TABLE t RENAME COLUMN x TO y;\");", "renames something")]
    [InlineData("migrationBuilder.Sql(\"ALTER TABLE t ALTER COLUMN x SET NOT NULL;\");", "alters a column")]
    [InlineData("migrationBuilder.Sql(\"ALTER TABLE t ADD CONSTRAINT c CHECK (x > 0);\");", "adds a constraint")]
    [InlineData("migrationBuilder.Sql(PagedTenantSql.ForTempBasals(\"SET x = 1\", 500));", "updates rows")]
    // The shapes an independent review found the guard did not see.
    [InlineData("migrationBuilder.Sql(\"ALTER TABLE entries DROP legacy_col;\");", "drops a column")]
    [InlineData("migrationBuilder.Sql(\"ALTER TABLE entries ALTER mills TYPE numeric;\");", "changes a column's type")]
    [InlineData("migrationBuilder.Sql(\"ALTER TABLE entries ALTER device SET NOT NULL;\");", "alters a column")]
    [InlineData("migrationBuilder.Sql($\"UPDATE {table} SET x = NULL WHERE tenant_id = '{tenant}';\");", "updates rows")]
    [InlineData("migrationBuilder.Sql(\"INSERT INTO new_t (a) SELECT a FROM old_t;\");", "copies rows")]
    [InlineData("migrationBuilder.DropUniqueConstraint(name: \"u\", table: \"t\");", "drops a key or an index")]
    [InlineData("migrationBuilder.Sql(\"DROP INDEX IF EXISTS ix_t_x;\");", "drops a key or an index")]
    [InlineData("migrationBuilder.Sql(\"CREATE TRIGGER t_guard BEFORE INSERT ON t FOR EACH ROW EXECUTE FUNCTION guard();\");", "adds a trigger or replaces a function")]
    [InlineData("migrationBuilder.AddColumn<Guid>(name: \"x\", table: \"t\", nullable: false, defaultValueSql: \"gen_random_uuid()\");", "adds a column whose default rewrites the table")]
    // Read before the review's cases, and no less able to break an older version.
    [InlineData("migrationBuilder.DropIndex(name: \"i\", table: \"t\");", "drops a key or an index")]
    [InlineData("migrationBuilder.DropPrimaryKey(name: \"pk\", table: \"t\");", "drops a key or an index")]
    [InlineData("migrationBuilder.Sql(\"ALTER TABLE t DROP CONSTRAINT u;\");", "drops a key or an index")]
    [InlineData("migrationBuilder.Sql(\"CREATE OR REPLACE FUNCTION f() RETURNS trigger AS $$ BEGIN RETURN NEW; END $$ LANGUAGE plpgsql;\");", "adds a trigger or replaces a function")]
    [InlineData("migrationBuilder.Sql(\"CREATE POLICY p ON t FOR UPDATE USING (true);\");", "changes a row level security policy")]
    [InlineData("migrationBuilder.Sql(\"DROP POLICY IF EXISTS p ON t;\");", "changes a row level security policy")]
    [InlineData("migrationBuilder.Sql(\"ALTER POLICY p ON t USING (false);\");", "changes a row level security policy")]
    [InlineData("migrationBuilder.Sql(\"ALTER TABLE t ENABLE ROW LEVEL SECURITY;\");", "changes a row level security policy")]
    [InlineData("migrationBuilder.Sql(\"SELECT 1;\");", "runs SQL or calls a helper")]
    [InlineData("ConcurrentIndexBuilder.Build(migrationBuilder, \"i\", \"CREATE INDEX i ON t (x)\");", "runs SQL or calls a helper")]
    [InlineData("RewriteRows(migrationBuilder);", "runs SQL or calls a helper")]
    public void TheGuardSeesEachOperationTheRuleForbids(string up, string expected)
    {
        RiskyOperations(up).Should().Contain(expected);
    }

    [Theory]
    [InlineData("migrationBuilder.AddColumn<int>(name: \"x\", table: \"t\", type: \"integer\", nullable: true);")]
    [InlineData("migrationBuilder.AddColumn<int>(name: \"x\", table: \"t\", type: \"integer\", nullable: false, defaultValue: 0);")]
    [InlineData("migrationBuilder.AddColumn<bool>(name: \"x\", table: \"t\", nullable: false, defaultValueSql: \"false\");")]
    [InlineData("migrationBuilder.AddColumn<DateTime>(name: \"x\", table: \"t\", nullable: false, defaultValueSql: \"now()\");")]
    [InlineData("migrationBuilder.CreateTable(name: \"t\", columns: table => new { Id = table.Column<Guid>(type: \"uuid\", nullable: false, defaultValueSql: \"gen_random_uuid()\") });\nmigrationBuilder.CreateIndex(name: \"i\", table: \"t\", column: \"x\", unique: true);\nmigrationBuilder.AddForeignKey(name: \"f\", table: \"t\", column: \"x\", principalTable: \"u\");")]
    [InlineData("migrationBuilder.DropForeignKey(name: \"f\", table: \"t\");")]
    public void TheGuardPassesAdditiveOperations(string up)
    {
        RiskyOperations(up).Should().BeEmpty();
    }

    [Theory]
    [InlineData("migrationBuilder.DropColumn(name: \"x\", table: \"t\");")]
    [InlineData("migrationBuilder.Sql(\"ALTER TABLE entries DROP legacy_col;\");")]
    [InlineData("migrationBuilder.RenameTable(name: \"t\", newName: \"u\");")]
    [InlineData("migrationBuilder.Sql(\"ALTER TABLE entries ALTER mills TYPE numeric;\");")]
    [InlineData("migrationBuilder.AlterColumn<string>(name: \"x\", table: \"t\", type: \"character varying(16)\", oldType: \"character varying(64)\");")]
    public void NoReasonMakesARemovalOrATypeChangeSafe(string up)
    {
        Offences("The previous version no longer uses it.", up).Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("migrationBuilder.Sql(\"UPDATE treatments SET entered_by = NULL;\");")]
    [InlineData("migrationBuilder.Sql(\"SELECT 1;\");")]
    [InlineData("ConcurrentIndexBuilder.Build(migrationBuilder, \"i\", \"CREATE INDEX i ON t (x)\");")]
    [InlineData("migrationBuilder.AlterColumn<string>(name: \"x\", table: \"t\", type: \"text\", oldType: \"character varying(16)\");")]
    [InlineData("migrationBuilder.DropIndex(name: \"i\", table: \"t\");")]
    public void AReasonClearsWhatItMayClear_AndNothingElseDoes(string up)
    {
        Offences(null, up).Should().NotBeEmpty("raw SQL, a helper, a write or a tightening needs a reason");
        Offences("Only rows no older version reads.", up).Should().BeEmpty();
    }

    /// <summary>Shipped migrations, so a pattern that stops matching real source cannot pass unseen.</summary>
    [Theory]
    [InlineData("20261207053446_DropTrackerConfirmationCount", "drops a column")]
    [InlineData("20261206030207_MakeTherapySettingsCarbsHrNullable", "alters a column")]
    [InlineData("20261210023642_RetireAapsIcfgInsulinRepairJobV2", "deletes rows")]
    [InlineData("20261027160711_ScopeReferencedClientIdKeysToTenant", "updates rows")]
    [InlineData("20261209155714_AddStateSpanTenantHistoryIndex", "runs SQL or calls a helper")]
    [InlineData("20261205233900_AddQualityToSensorGlucose", null)]
    public void TheGuardReadsShippedMigrations(string id, string? expected)
    {
        var operations = RiskyOperations(MigrationSourceFiles.UpBody(File(id)));

        if (expected is null)
            operations.Should().BeEmpty();
        else
            operations.Should().Contain(expected);
    }

    private static int Declarations(TypeInfo migration) =>
        (migration.GetCustomAttribute<OverlapSafeAttribute>() is null ? 0 : 1)
        + (migration.GetCustomAttribute<NotOverlapSafeAttribute>() is null ? 0 : 1);

    /// <summary>
    /// What a migration declared <c>[OverlapSafe(reason)]</c> may not do: with a reason, a removal or a
    /// type change; without one, anything <see cref="RiskyOperations"/> finds.
    /// </summary>
    private static IReadOnlyList<string> Offences(string? reason, string up) =>
        [.. RiskyOperations(up).Where(operation => reason is null || NeverSafe.Contains(operation))];

    /// <summary>What <paramref name="up"/> does that the rule usually forbids, one entry per kind.</summary>
    private static IReadOnlyList<string> RiskyOperations(string up)
    {
        var created = MigrationSourceFiles.TablesCreatedIn(up);
        var sql = MigrationSourceFiles.WithCommentsBlanked(up);
        var found = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var (pattern, operation) in Unconditional)
            if (pattern.IsMatch(sql))
                found.Add(operation);

        var code = CSharpString.Replace(Signature.Replace(sql, string.Empty, 1), "\"\"");
        if (Helper.IsMatch(code))
            found.Add("runs SQL or calls a helper");

        foreach (Match call in FluentCall.Matches(up))
        {
            var (method, arguments) = (call.Groups["method"].Value, call.Groups["arguments"].Value);
            var onExistingTable = !created.Contains(MigrationSourceFiles.FluentTable(arguments));
            switch (method)
            {
                case "AddColumn" when NotNullable.IsMatch(arguments) && !Default.IsMatch(arguments) && onExistingTable:
                    found.Add("adds a required column with no default");
                    break;
                case "AddColumn" when VolatileDefault.Match(arguments) is { Success: true } volatileDefault
                    && !StableDefaults.Contains(volatileDefault.Groups["function"].Value.ToLowerInvariant()) && onExistingTable:
                    found.Add("adds a column whose default rewrites the table");
                    break;
                case "AlterColumn" when NewType.Match(arguments) is { Success: true } to
                    && OldType.Match(arguments) is { Success: true } from
                    && to.Groups["type"].Value != from.Groups["type"].Value:
                    found.Add(Widens(from.Groups["type"].Value, to.Groups["type"].Value)
                        ? "widens a column's type"
                        : "changes a column's type");
                    break;
                case "CreateIndex" when Unique.IsMatch(arguments) && onExistingTable:
                    found.Add("adds a unique index");
                    break;
                case "AddUniqueConstraint" or "AddPrimaryKey" or "AddCheckConstraint" or "AddForeignKey" when onExistingTable:
                    found.Add("adds a constraint");
                    break;
            }
        }

        return [.. found];
    }

    /// <summary>
    /// A type change PostgreSQL makes in the catalog alone, which no value an older version writes
    /// can fail: a longer <c>varchar</c>, or <c>text</c> for a <c>varchar</c>.
    /// </summary>
    private static bool Widens(string from, string to)
    {
        var old = Varchar.Match(from);
        if (!old.Success)
            return false;
        if (to == "text" || to == "character varying")
            return true;
        var wider = Varchar.Match(to);
        return wider.Success && old.Groups["length"].Success && wider.Groups["length"].Success
            && int.Parse(wider.Groups["length"].Value) >= int.Parse(old.Groups["length"].Value);
    }

    /// <summary>
    /// The operations no reason makes safe; see <see cref="NoMigrationDeclaredSafeRemovesRenamesOrRetypes"/>.
    /// </summary>
    private static readonly IReadOnlySet<string> NeverSafe = new HashSet<string>(StringComparer.Ordinal)
    {
        "drops a table", "drops a column", "drops something", "renames a table", "renames a column", "renames something",
        "changes a column's type",
    };

    private const RegexOptions Sql = RegexOptions.IgnoreCase | RegexOptions.Compiled;

    /// <summary>A table reference in SQL, an interpolated <c>{table}</c> hole included.</summary>
    private const string Table = @"[\w.""{}\[\]]+";

    private static readonly (Regex Pattern, string Operation)[] Unconditional =
    [
        (new(@"\.DropTable\s*\(", RegexOptions.Compiled), "drops a table"),
        (new(@"\.DropColumn\s*\(", RegexOptions.Compiled), "drops a column"),
        (new(@"\.RenameTable\s*\(", RegexOptions.Compiled), "renames a table"),
        (new(@"\.RenameColumn\s*\(", RegexOptions.Compiled), "renames a column"),
        (new(@"\.AlterColumn\s*[<(]", RegexOptions.Compiled), "alters a column"),
        (new(@"\.(?:DropIndex|DropUniqueConstraint|DropPrimaryKey)\s*\(", RegexOptions.Compiled), "drops a key or an index"),
        (new(@"\bBuildUnique\s*\(", RegexOptions.Compiled), "adds a unique index"),
        (new(@"\bPagedTenantSql\.", RegexOptions.Compiled), "updates rows"),
        (new(@"\bmigrationBuilder\s*\.\s*Sql\s*\(", RegexOptions.Compiled), "runs SQL or calls a helper"),
        (new($@"\bUPDATE\s+(?:ONLY\s+)?{Table}\s+(?:AS\s+)?(?:\w+\s+)?SET\b", Sql), "updates rows"),
        (new(@"\bDELETE\s+FROM\b|\bTRUNCATE\b", Sql), "deletes rows"),
        (new(@"\bINSERT\s+INTO\b[^;]*?\bSELECT\b", Sql), "copies rows"),
        (new(@"\bDROP\s+(?:TABLE|COLUMN|VIEW|MATERIALIZED\s+VIEW|TYPE|SCHEMA)\b", Sql), "drops something"),
        // PostgreSQL makes COLUMN optional: ALTER TABLE t DROP x.
        (new($@"\bALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?{Table}[^;]*?[\s,]DROP\s+(?!CONSTRAINT\b|DEFAULT\b|NOT\s+NULL\b|IDENTITY\b|EXPRESSION\b|COLUMN\b)(?:IF\s+EXISTS\s+)?[\w""{{}}]+", Sql), "drops a column"),
        (new(@"\bDROP\s+(?:INDEX|CONSTRAINT)\b", Sql), "drops a key or an index"),
        (new(@"\bRENAME\s+(?:TO|COLUMN|CONSTRAINT)\b|\bRENAME\s+\w+\s+TO\b", Sql), "renames something"),
        (new(@"\bALTER\s+COLUMN\b|\bSET\s+NOT\s+NULL\b", Sql), "alters a column"),
        // COLUMN is optional here too: ALTER TABLE t ALTER x TYPE numeric.
        (new(@"\bALTER\s+(?:COLUMN\s+)?[\w""{}]+\s+(?:SET\s+DATA\s+)?TYPE\b", Sql), "changes a column's type"),
        (new(@"\bADD\s+(?:CONSTRAINT|CHECK|UNIQUE|PRIMARY\s+KEY|FOREIGN\s+KEY)\b", Sql), "adds a constraint"),
        (new(@"\bCREATE\s+UNIQUE\s+INDEX\b", Sql), "adds a unique index"),
        (new(@"\bCREATE\s+(?:OR\s+REPLACE\s+)?(?:CONSTRAINT\s+)?TRIGGER\b|\bCREATE\s+OR\s+REPLACE\s+(?:FUNCTION|PROCEDURE)\b", Sql), "adds a trigger or replaces a function"),
        (new(@"\b(?:CREATE|ALTER|DROP)\s+POLICY\b|\b(?:ENABLE|DISABLE|FORCE)\s+ROW\s+LEVEL\s+SECURITY\b", Sql), "changes a row level security policy"),
    ];

    /// <summary>
    /// A call that is not a fluent <c>migrationBuilder</c> operation: a static call on a type
    /// (<c>ConcurrentIndexBuilder.Build(…)</c>) or a method of the migration's own
    /// (<c>RewriteRows(…)</c>). The fluent builders inside <c>CreateTable</c> are on a lowercase
    /// lambda parameter and are not matched.
    /// </summary>
    private static readonly Regex Helper = new(
        @"(?<![\w.])(?:[A-Z]\w*\s*\.\s*[A-Z]\w*|(?<!new\s+)[A-Z]\w*)\s*(?:<[^<>()]*>)?\s*\(",
        RegexOptions.Compiled);

    /// <summary>The start of <see cref="MigrationSourceFiles.UpBody"/>, whose <c>Up(</c> is not a call.</summary>
    private static readonly Regex Signature = new(@"^\s*void\s+Up\s*\(", RegexOptions.Compiled);

    /// <summary>A C# string literal, raw or not: its text is SQL, not code that calls anything.</summary>
    private static readonly Regex CSharpString = new(
        @"[$@]*""""""[\s\S]*?""""""|[$@]*""(?:[^""\\\n]|\\.)*""", RegexOptions.Compiled);

    /// <summary>
    /// A fluent call and its arguments, up to the <c>);</c> that ends the statement. An argument
    /// holding <c>);</c> ends it early, which only hides that call's own named arguments.
    /// </summary>
    private static readonly Regex FluentCall = new(
        @"\.(?<method>AddColumn|AlterColumn|CreateIndex|AddUniqueConstraint|AddPrimaryKey|AddCheckConstraint|AddForeignKey)\s*(?:<[^>]*>)?\s*\((?<arguments>.*?)\)\s*;",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex NotNullable = new(@"\bnullable\s*:\s*false\b", RegexOptions.Compiled);
    private static readonly Regex Default = new(@"\bdefaultValue(?:Sql)?\s*:", RegexOptions.Compiled);
    private static readonly Regex Unique = new(@"\bunique\s*:\s*true\b", RegexOptions.Compiled);
    private static readonly Regex NewType = new(@"(?<![\w])type\s*:\s*""(?<type>[^""]+)""", RegexOptions.Compiled);
    private static readonly Regex OldType = new(@"\boldType\s*:\s*""(?<type>[^""]+)""", RegexOptions.Compiled);
    private static readonly Regex Varchar = new(@"^character varying(?:\((?<length>\d+)\))?$", RegexOptions.Compiled);

    /// <summary>
    /// A <c>defaultValueSql</c> that calls a function. PostgreSQL stores a constant or a stable
    /// default once in the catalog, and evaluates a volatile one for every existing row, rewriting the
    /// table under a lock that stops an older version's reads and writes.
    /// </summary>
    private static readonly Regex VolatileDefault = new(
        @"\bdefaultValueSql\s*:\s*""(?<function>[\w.]+)\s*\(", RegexOptions.Compiled);

    private static readonly IReadOnlySet<string> StableDefaults =
        new HashSet<string>(StringComparer.Ordinal) { "now", "current_timestamp", "transaction_timestamp", "statement_timestamp" };

    private static IReadOnlyDictionary<string, TypeInfo> ReadMigrations()
    {
        using var context = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseNpgsql(npgsql => npgsql.UseNocturneMigrations())
            .Options);
        return context.GetService<IMigrationsAssembly>().Migrations;
    }

    private static string File(string id) =>
        MigrationSourceFiles.All().Single(f => MigrationSourceFiles.Name(f) == id);
}
