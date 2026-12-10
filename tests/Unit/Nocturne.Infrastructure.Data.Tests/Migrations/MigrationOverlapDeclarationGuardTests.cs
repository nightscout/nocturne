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
/// A migration declared safe never drops or renames a table or a column. One whose <c>Up</c> alters,
/// tightens or writes to existing rows must say why an older version is unaffected.
/// The match is syntactic and over-reports on purpose: the reason is for the reviewer, and the
/// guard proves nothing about it. It cannot see a rewrite whose SQL <c>Up</c> takes from outside
/// its own body, or a change of meaning that leaves the schema alone.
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
    /// version, and a plan of several versions' migrations as safe as each of them.
    /// </summary>
    [Fact]
    public void NoMigrationDeclaredSafeRemovesOrRenames()
    {
        var offenders = Migrations
            .Where(m => m.Value.GetCustomAttribute<OverlapSafeAttribute>() is not null)
            .SelectMany(m => RiskyOperations(MigrationSourceFiles.UpBody(File(m.Key)))
                .Where(Removals.Contains)
                .Select(operation => $"{m.Key}: {operation}"))
            .ToList();

        offenders.Should().BeEmpty(
            "a migration that drops or renames a table or a column is [NotOverlapSafe(\"what it removes\")], "
            + "even when the previous version no longer uses it; see docs/postgres/overlap-safe-migrations.md");
    }

    [Fact]
    public void AMigrationDeclaredSafeWithoutAReasonDoesNothingTheRuleForbids()
    {
        var offenders = Migrations
            .Where(m => m.Value.GetCustomAttribute<OverlapSafeAttribute>() is { Reason: null })
            .SelectMany(m => RiskyOperations(MigrationSourceFiles.UpBody(File(m.Key)))
                .Where(operation => !Removals.Contains(operation))
                .Select(operation => $"{m.Key}: {operation}"))
            .ToList();

        offenders.Should().BeEmpty(
            "a migration declared [OverlapSafe] that alters, tightens or writes to something an older "
            + "version may use gives [OverlapSafe(\"why it is unaffected\")], or is "
            + "[NotOverlapSafe(\"what breaks\")]; see docs/postgres/overlap-safe-migrations.md");
    }

    [Theory]
    [InlineData("migrationBuilder.DropColumn(name: \"x\", table: \"t\");", "drops a column")]
    [InlineData("migrationBuilder.DropTable(name: \"t\");", "drops a table")]
    [InlineData("migrationBuilder.RenameColumn(name: \"a\", table: \"t\", newName: \"b\");", "renames a column")]
    [InlineData("migrationBuilder.RenameTable(name: \"t\", newName: \"u\");", "renames a table")]
    [InlineData("migrationBuilder.AlterColumn<int>(name: \"x\", table: \"t\", nullable: true);", "alters a column")]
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
    public void TheGuardSeesEachOperationTheRuleForbids(string up, string expected)
    {
        RiskyOperations(up).Should().Contain(expected);
    }

    [Theory]
    [InlineData("migrationBuilder.AddColumn<int>(name: \"x\", table: \"t\", type: \"integer\", nullable: true);")]
    [InlineData("migrationBuilder.AddColumn<int>(name: \"x\", table: \"t\", type: \"integer\", nullable: false, defaultValue: 0);")]
    [InlineData("migrationBuilder.AddColumn<bool>(name: \"x\", table: \"t\", nullable: false, defaultValueSql: \"false\");")]
    [InlineData("migrationBuilder.CreateTable(name: \"t\", columns: table => new { });\nmigrationBuilder.CreateIndex(name: \"i\", table: \"t\", column: \"x\", unique: true);\nmigrationBuilder.AddForeignKey(name: \"f\", table: \"t\", column: \"x\", principalTable: \"u\");")]
    [InlineData("ConcurrentIndexBuilder.Build(migrationBuilder, \"i\", \"CREATE INDEX i ON t (x)\");")]
    [InlineData("migrationBuilder.DropIndex(name: \"i\", table: \"t\");")]
    [InlineData("migrationBuilder.Sql(\"CREATE POLICY p ON t FOR UPDATE USING (true);\");")]
    [InlineData("migrationBuilder.Sql(\"DROP POLICY IF EXISTS p ON t;\");")]
    public void TheGuardPassesAdditiveOperations(string up)
    {
        RiskyOperations(up).Should().BeEmpty();
    }

    /// <summary>Shipped migrations, so a pattern that stops matching real source cannot pass unseen.</summary>
    [Theory]
    [InlineData("20261207053446_DropTrackerConfirmationCount", "drops a column")]
    [InlineData("20261206030207_MakeTherapySettingsCarbsHrNullable", "alters a column")]
    [InlineData("20261210023642_RetireAapsIcfgInsulinRepairJobV2", "deletes rows")]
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

    /// <summary>What <paramref name="up"/> does that the rule usually forbids, one entry per kind.</summary>
    private static IReadOnlyList<string> RiskyOperations(string up)
    {
        var created = MigrationSourceFiles.TablesCreatedIn(up);
        var sql = MigrationSourceFiles.WithCommentsBlanked(up);
        var found = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var (pattern, operation) in Unconditional)
            if (pattern.IsMatch(sql))
                found.Add(operation);

        foreach (Match call in FluentCall.Matches(up))
        {
            var (method, arguments) = (call.Groups["method"].Value, call.Groups["arguments"].Value);
            var onExistingTable = !created.Contains(MigrationSourceFiles.FluentTable(arguments));
            switch (method)
            {
                case "AddColumn" when NotNullable.IsMatch(arguments) && !Default.IsMatch(arguments) && onExistingTable:
                    found.Add("adds a required column with no default");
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

    /// <summary>The operations no reason makes safe; see <see cref="NoMigrationDeclaredSafeRemovesOrRenames"/>.</summary>
    private static readonly IReadOnlySet<string> Removals = new HashSet<string>(StringComparer.Ordinal)
    {
        "drops a table", "drops a column", "drops something", "renames a table", "renames a column", "renames something",
    };

    private const RegexOptions Sql = RegexOptions.IgnoreCase | RegexOptions.Compiled;

    private static readonly (Regex Pattern, string Operation)[] Unconditional =
    [
        (new(@"\.DropTable\s*\(", RegexOptions.Compiled), "drops a table"),
        (new(@"\.DropColumn\s*\(", RegexOptions.Compiled), "drops a column"),
        (new(@"\.RenameTable\s*\(", RegexOptions.Compiled), "renames a table"),
        (new(@"\.RenameColumn\s*\(", RegexOptions.Compiled), "renames a column"),
        (new(@"\.AlterColumn\s*[<(]", RegexOptions.Compiled), "alters a column"),
        (new(@"\bBuildUnique\s*\(", RegexOptions.Compiled), "adds a unique index"),
        (new(@"\bPagedTenantSql\.", RegexOptions.Compiled), "updates rows"),
        (new(@"\bUPDATE\s+(?:ONLY\s+)?[\w.""]+\s+(?:AS\s+)?(?:\w+\s+)?SET\b", Sql), "updates rows"),
        (new(@"\bDELETE\s+FROM\b|\bTRUNCATE\b", Sql), "deletes rows"),
        (new(@"\bDROP\s+(?:TABLE|COLUMN|VIEW|MATERIALIZED\s+VIEW|TYPE|SCHEMA)\b", Sql), "drops something"),
        (new(@"\bRENAME\s+(?:TO|COLUMN|CONSTRAINT)\b|\bRENAME\s+\w+\s+TO\b", Sql), "renames something"),
        (new(@"\bALTER\s+COLUMN\b", Sql), "alters a column"),
        (new(@"\bADD\s+(?:CONSTRAINT|CHECK|UNIQUE|PRIMARY\s+KEY|FOREIGN\s+KEY)\b", Sql), "adds a constraint"),
        (new(@"\bCREATE\s+UNIQUE\s+INDEX\b", Sql), "adds a unique index"),
    ];

    /// <summary>
    /// A fluent call and its arguments, up to the <c>);</c> that ends the statement. An argument
    /// holding <c>);</c> ends it early, which only hides that call's own named arguments.
    /// </summary>
    private static readonly Regex FluentCall = new(
        @"\.(?<method>AddColumn|CreateIndex|AddUniqueConstraint|AddPrimaryKey|AddCheckConstraint|AddForeignKey)\s*(?:<[^>]*>)?\s*\((?<arguments>.*?)\)\s*;",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex NotNullable = new(@"\bnullable\s*:\s*false\b", RegexOptions.Compiled);
    private static readonly Regex Default = new(@"\bdefaultValue(?:Sql)?\s*:", RegexOptions.Compiled);
    private static readonly Regex Unique = new(@"\bunique\s*:\s*true\b", RegexOptions.Compiled);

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
