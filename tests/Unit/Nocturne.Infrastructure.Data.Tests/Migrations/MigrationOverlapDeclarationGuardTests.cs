using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Match = System.Text.RegularExpressions.Match;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Every migration says whether it is safe to apply while the previous version still serves
/// (<see cref="OverlapSafeAttribute"/>, <see cref="NotOverlapSafeAttribute"/>), so an operator can
/// ask before an update (<see cref="MigrationPlan"/>).
/// <para>
/// It reads a migration's <c>Up</c> and the class-level string constants <c>Up</c> names, comments
/// left out. A migration declared safe never removes, renames or retypes a table, a column or a
/// unique key, whatever its reason. One whose <c>Up</c> does anything else the rule usually forbids,
/// runs SQL that is not plainly additive (<see cref="AdditiveStatements"/>) or calls a helper must
/// say why an older version is unaffected. The match is syntactic: it recognises the usual spellings,
/// not every way to write SQL, and the reason is for the reviewer, who checks it. It cannot see SQL
/// from outside the class or built at run time, a statement assembled in a form it does not match,
/// whether a dropped index is unique, or a change of meaning that leaves the schema alone.
/// </para>
/// <para>
/// The <c>migration-overlap</c> job of CI (<c>e2e/scripts/migration-overlap.ts</c>) runs the previous build of
/// <c>main</c> beside the migrations. It does not show that a version before that one is safe, and it misses rows
/// written in the old shape after a backfill, a constraint on a table its requests do not write, and a short lock.
/// </para>
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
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
            + "OverlapSafeAttribute");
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
            .SelectMany(m => Offences("a reason", Read(m.Key))
                .Select(operation => $"{m.Key}: {operation}"))
            .ToList();

        offenders.Should().BeEmpty(
            "a migration that drops, renames or retypes a table or a column is [NotOverlapSafe(\"what it removes\")], "
            + "even when the previous version no longer uses it; see OverlapSafeAttribute");
    }

    [Fact]
    public void AMigrationDeclaredSafeWithoutAReasonDoesNothingTheRuleForbids()
    {
        var offenders = Migrations
            .Where(m => m.Value.GetCustomAttribute<OverlapSafeAttribute>() is { Reason: null })
            .SelectMany(m => Offences(null, Read(m.Key))
                .Select(operation => $"{m.Key}: {operation}"))
            .ToList();

        offenders.Should().BeEmpty(
            "a migration declared [OverlapSafe] that alters, tightens or writes to something an older "
            + "version may use, runs raw SQL or calls a helper gives [OverlapSafe(\"why it is unaffected\")], "
            + "or is [NotOverlapSafe(\"what breaks\")]; see OverlapSafeAttribute");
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
    [InlineData("migrationBuilder.DropUniqueConstraint(name: \"u\", table: \"t\");", "drops a unique key")]
    [InlineData("migrationBuilder.Sql(\"DROP INDEX IF EXISTS ix_t_x;\");", "drops a key or an index")]
    [InlineData("migrationBuilder.Sql(\"CREATE TRIGGER t_guard BEFORE INSERT ON t FOR EACH ROW EXECUTE FUNCTION guard();\");", "adds a trigger or replaces a function")]
    [InlineData("migrationBuilder.AddColumn<Guid>(name: \"x\", table: \"t\", nullable: false, defaultValueSql: \"gen_random_uuid()\");", "adds a column whose default rewrites the table")]
    // Read before the review's cases, and no less able to break an older version.
    [InlineData("migrationBuilder.DropIndex(name: \"i\", table: \"t\");", "drops a key or an index")]
    [InlineData("migrationBuilder.DropPrimaryKey(name: \"pk\", table: \"t\");", "drops a unique key")]
    [InlineData("migrationBuilder.Sql(\"ALTER TABLE t DROP CONSTRAINT u;\");", "drops a key or an index")]
    [InlineData("migrationBuilder.Sql(\"CREATE OR REPLACE FUNCTION f() RETURNS trigger AS $$ BEGIN RETURN NEW; END $$ LANGUAGE plpgsql;\");", "adds a trigger or replaces a function")]
    [InlineData("migrationBuilder.Sql(\"CREATE POLICY p ON t FOR UPDATE USING (true);\");", "changes a row level security policy")]
    [InlineData("migrationBuilder.Sql(\"DROP POLICY IF EXISTS p ON t;\");", "changes a row level security policy")]
    [InlineData("migrationBuilder.Sql(\"ALTER POLICY p ON t USING (false);\");", "changes a row level security policy")]
    [InlineData("migrationBuilder.Sql(\"ALTER TABLE t ENABLE ROW LEVEL SECURITY;\");", "changes a row level security policy")]
    [InlineData("migrationBuilder.Sql(\"SELECT 1;\");", "runs SQL or calls a helper")]
    [InlineData("RewriteRows(migrationBuilder);", "runs SQL or calls a helper")]
    [InlineData("migrationBuilder.Sql($\"CREATE INDEX i ON {table} (x);\");", "runs SQL or calls a helper")]
    [InlineData("migrationBuilder.Sql(\"ALTER TABLE t ENABLE ROW LEVEL SECURITY;\");", "runs SQL or calls a helper")]
    [InlineData("ConcurrentIndexBuilder.BuildUnique(migrationBuilder, \"i\", \"CREATE UNIQUE INDEX i ON t (x)\");", "runs SQL or calls a helper")]
    // The shapes the second review found the guard did not see.
    [InlineData("ConcurrentIndexBuilder.Drop(migrationBuilder, \"i\");", "drops a key or an index")]
    [InlineData("const string pin = \"x\";\nmigrationBuilder.Sql($\"CREATE POLICY p ON t USING (a = {pin});\");", "changes a row level security policy")]
    [InlineData("migrationBuilder.DeleteData(table: \"t\", keyColumn: \"id\", keyValue: 1);", "deletes rows")]
    [InlineData("migrationBuilder.UpdateData(table: \"t\", keyColumn: \"id\", keyValue: 1, column: \"x\", value: 2);", "updates rows")]
    [InlineData("migrationBuilder.DropSequence(name: \"s\");", "drops something")]
    [InlineData("migrationBuilder.DropSchema(name: \"s\");", "drops something")]
    [InlineData("// CREATE TABLE entries\nmigrationBuilder.AddColumn<int>(name: \"x\", table: \"entries\", type: \"integer\", nullable: false);", "adds a required column with no default")]
    [InlineData("migrationBuilder.Sql(\"UPDATE t SET url = 'https://x'; DROP TABLE y;\");", "drops something")]
    [InlineData("migrationBuilder.Sql(\"DO $$ BEGIN EXECUTE format('ALTER TABLE %I DROP %I', 't', 'x'); END $$;\");", "drops a column")]
    [InlineData("migrationBuilder.Sql(\"DO $$ BEGIN EXECUTE 'ALTER TABLE ' || quote_ident(t) || ' DROP x'; END $$;\");", "drops a column")]
    [InlineData("migrationBuilder.Sql(\"ALTER TABLE entries \" + \"DROP legacy\");", "drops a column")]
    [InlineData("migrationBuilder.Sql(\"ALTER TABLE \\\"public\\\".\\\"entries\\\" DROP \\\"x\\\"\");", "drops a column")]
    [InlineData("migrationBuilder.Sql(\"ALTER TABLE entries SET SCHEMA archive;\");", "renames something")]
    [InlineData("migrationBuilder.Sql(\"DROP FUNCTION f();\");", "drops something")]
    [InlineData("migrationBuilder.Sql(\"DROP SEQUENCE s;\");", "drops something")]
    [InlineData("migrationBuilder.Sql(\"DROP TRIGGER g ON t;\");", "drops something")]
    [InlineData("migrationBuilder.Sql(\"ALTER TABLE t ADD COLUMN x uuid NOT NULL DEFAULT gen_random_uuid();\");", "adds a column whose default rewrites the table")]
    [InlineData("migrationBuilder.AddColumn<Guid>(name: \"x\", table: \"t\", nullable: false, defaultValueSql: \"(gen_random_uuid())\");", "adds a column whose default rewrites the table")]
    [InlineData("migrationBuilder.CreateTable(name: \"t\");\nmigrationBuilder.Sql(\"ALTER TABLE t DISABLE ROW LEVEL SECURITY;\");", "changes a row level security policy")]
    [InlineData("migrationBuilder.CreateTable(name: \"t\");\nmigrationBuilder.Sql(\"ALTER POLICY p ON t USING (false);\");", "changes a row level security policy")]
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
    [InlineData("ConcurrentIndexBuilder.Build(migrationBuilder, \"i\", \"CREATE INDEX CONCURRENTLY i ON t (x)\");")]
    [InlineData("migrationBuilder.CreateTable(name: \"bell\");\nmigrationBuilder.Sql(\"ALTER TABLE bell ENABLE ROW LEVEL SECURITY;\");\nmigrationBuilder.Sql(\"ALTER TABLE bell FORCE ROW LEVEL SECURITY;\");\nmigrationBuilder.Sql(\"\"\"\n    DROP POLICY IF EXISTS tenant_isolation ON bell;\n    -- each tenant sees its own rows\n    CREATE POLICY tenant_isolation ON bell USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);\n    \"\"\");")]
    [InlineData("migrationBuilder.Sql(\"COMMENT ON TABLE t IS 'a; -- b';\");")]
    [InlineData("migrationBuilder.CreateTable(name: \"t\");\nmigrationBuilder.Sql(\"CREATE INDEX IF NOT EXISTS i ON t (x);\");")]
    [InlineData("const string Build = \"CREATE INDEX CONCURRENTLY IF NOT EXISTS i ON t (x);\";\nmigrationBuilder.Sql(Build, suppressTransaction: true);")]
    [InlineData("const string pin = \"NULLIF(current_setting('app.current_subject_id', true), '')::uuid\";\nmigrationBuilder.CreateTable(name: \"views\");\nmigrationBuilder.Sql($\"\"\"\n    CREATE POLICY subject_pin ON views USING (subject_id = {pin}) WITH CHECK (subject_id = {pin});\n    \"\"\");")]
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
    [InlineData("migrationBuilder.DropUniqueConstraint(name: \"u\", table: \"t\");")]
    [InlineData("migrationBuilder.Sql(\"DROP TRIGGER g ON t;\");")]
    public void NoReasonMakesARemovalOrATypeChangeSafe(string up)
    {
        Offences("The previous version no longer uses it.", up).Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("migrationBuilder.Sql(\"UPDATE treatments SET entered_by = NULL;\");")]
    [InlineData("migrationBuilder.Sql(\"SELECT 1;\");")]
    [InlineData("RewriteRows(migrationBuilder);")]
    [InlineData("migrationBuilder.AlterColumn<string>(name: \"x\", table: \"t\", type: \"text\", oldType: \"character varying(16)\");")]
    [InlineData("migrationBuilder.DropIndex(name: \"i\", table: \"t\");")]
    [InlineData("migrationBuilder.Sql(\"CREATE INDEX IF NOT EXISTS i ON t (x);\");")]
    [InlineData("internal const string Plain = \"CREATE INDEX ix ON t (x);\";\nmigrationBuilder.Sql(Plain);")]
    public void AReasonClearsWhatItMayClear_AndNothingElseDoes(string up)
    {
        Offences(null, up).Should().NotBeEmpty("raw SQL, a helper, a write or a tightening needs a reason");
        Offences("Only rows no older version reads.", up).Should().BeEmpty();
    }

    [Fact]
    public void TheGuardReadsTheSqlConstantsUpReads_AndNotThoseOnlyDownReads()
    {
        const string source = """"
            public partial class X : Migration
            {
                private const string DropSql = "ALTER TABLE entries " + "DROP legacy;";
                internal const string Restore = """
                    UPDATE entries SET legacy = '';
                    """;
                protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(DropSql);
                protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(Restore);
            }
            """";

        RiskyOperations(MigrationSourceFiles.UpAndItsSql(source))
            .Should().Contain("drops a column").And.Contain("runs SQL or calls a helper").And.NotContain("updates rows");
    }

    [Fact]
    public void TheGuardDoesNotReadAHelperOnlyDownCallsAsAnOperationOfUp()
    {
        const string source = """
            public partial class X : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.AddColumn<int>(name: "c", table: "entries", nullable: true);
                protected override void Down(MigrationBuilder migrationBuilder) => Restore(migrationBuilder);
                private static void Restore(MigrationBuilder migrationBuilder) => Again(migrationBuilder);
                private static void Again(MigrationBuilder migrationBuilder) => migrationBuilder.DropColumn(name: "c", table: "entries");
            }
            """;

        RiskyOperations(MigrationSourceFiles.UpAndItsSql(source)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Restore(migrationBuilder)")]
    [InlineData("this.Restore(migrationBuilder)")]
    [InlineData("X.Restore(migrationBuilder)")]
    public void TheGuardReadsAHelperBothUpAndDownCall(string call)
    {
        var source = """
            public partial class X : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder) => CALL;
                protected override void Down(MigrationBuilder migrationBuilder) => Restore(migrationBuilder);
                private static void Restore(MigrationBuilder migrationBuilder) => migrationBuilder.DropColumn(name: "c", table: "entries");
            }
            """.Replace("CALL", call);

        RiskyOperations(MigrationSourceFiles.UpAndItsSql(source)).Should().Contain("drops a column");
    }

    [Fact]
    public void TheGuardReadsAHelperUpNamesOnlyInAnInterpolationHole()
    {
        const string source = """
            public partial class X : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($"SELECT {Restore()};");
                protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(Restore());
                private static string Restore() => "ALTER TABLE entries DROP COLUMN c;";
            }
            """;

        RiskyOperations(MigrationSourceFiles.UpAndItsSql(source)).Should().Contain("drops something");
    }

    [Fact]
    public void AConstantThatHoldsOnlyAdditiveSqlIsReadAsAdditive()
    {
        const string source = """
            public partial class X : Migration
            {
                private const string Secure = "ALTER TABLE bell ENABLE ROW LEVEL SECURITY; ALTER TABLE bell FORCE ROW LEVEL SECURITY;";
                protected override void Up(MigrationBuilder migrationBuilder)
                {
                    migrationBuilder.CreateTable(name: "bell");
                    migrationBuilder.Sql(Secure);
                }
                protected override void Down(MigrationBuilder migrationBuilder) { }
            }
            """;

        RiskyOperations(MigrationSourceFiles.UpAndItsSql(source)).Should().BeEmpty();
    }

    [Fact]
    public void ACallOfAHelperInUpStillFlags_AndItsDeclarationAndAnAttributeDoNot()
    {
        const string declared = """
            [DbContext(typeof(NocturneDbContext))]
            [WriteBackEffect(WriteBackEffect.TouchesNoSentRow, "Only rows it creates.")]
            public partial class X : Migration
            {
                private static string Unused() => "x";
                protected override void Up(MigrationBuilder migrationBuilder)
                {
                    migrationBuilder.CreateTable(name: "bell");
                }
                protected override void Down(MigrationBuilder migrationBuilder) { }
            }
            """;
        var called = declared.Replace("migrationBuilder.CreateTable(name: \"bell\");", "Rewrite(migrationBuilder);");

        RiskyOperations(MigrationSourceFiles.UpAndItsSql(declared)).Should().BeEmpty();
        RiskyOperations(MigrationSourceFiles.UpAndItsSql(called)).Should().Contain("runs SQL or calls a helper");
    }

    [Fact]
    public void TheSqlInAHelperMethodUpCallsIsRead()
    {
        const string source = """
            public partial class X : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder) => Rewrite(migrationBuilder);
                private static void Rewrite(MigrationBuilder migrationBuilder)
                {
                    migrationBuilder.Sql("UPDATE entries SET legacy = '';");
                }
                protected override void Down(MigrationBuilder migrationBuilder) { }
            }
            """;

        RiskyOperations(MigrationSourceFiles.UpAndItsSql(source))
            .Should().Contain("updates rows").And.Contain("runs SQL or calls a helper");
    }

    /// <summary>Shipped migrations, so a pattern that stops matching real source cannot pass unseen.</summary>
    [Theory]
    [InlineData("20261207053446_DropTrackerConfirmationCount", "drops a column")]
    [InlineData("20261206030207_MakeTherapySettingsCarbsHrNullable", "alters a column")]
    [InlineData("20261210023642_RetireAapsIcfgInsulinRepairJobV2", "deletes rows")]
    [InlineData("20261027160711_ScopeReferencedClientIdKeysToTenant", "updates rows")]
    [InlineData("20261124161251_MaskNightscoutSourceUrls", "updates rows")]
    [InlineData("20261209155714_AddStateSpanTenantHistoryIndex", null)]
    [InlineData("20261209223859_AddNotificationBellMutes", null)]
    [InlineData("20261211111003_AddRemoteControlRegistrations", null)]
    [InlineData("20261205233900_AddQualityToSensorGlucose", null)]
    public void TheGuardReadsShippedMigrations(string id, string? expected)
    {
        var operations = RiskyOperations(Read(id));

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

    /// <summary>
    /// What <paramref name="up"/> does that the rule usually forbids, one entry per kind. It reads the
    /// migration's class without <c>Down</c> (<see cref="MigrationSourceFiles.UpAndItsSql"/>) as one text.
    /// </summary>
    private static IReadOnlyList<string> RiskyOperations(string up)
    {
        var created = MigrationSourceFiles.TablesCreatedIn(MigrationSourceFiles.WithCommentsBlanked(up));
        var sql = MigrationSourceFiles.WithOnlyCommentsBlanked(up);
        var found = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var (pattern, operation) in Unconditional)
            if (pattern.IsMatch(sql))
                found.Add(operation);

        foreach (Match column in RawColumnDefault.Matches(sql))
            if (!StableDefaults.Contains(column.Groups["function"].Value.ToLowerInvariant()))
                found.Add("adds a column whose default rewrites the table");

        if (ChangesRowLevelSecurity(sql, created))
            found.Add("changes a row level security policy");

        if (RunsSqlOrCallsAHelper(up, created))
            found.Add("runs SQL or calls a helper");

        foreach (Match call in FluentCall.Matches(sql))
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
    /// A policy created, changed or dropped, or row level security switched, on a table the migration
    /// did not create. Turning it on for a new table and giving that table its policies is how every
    /// tenant table starts, and an older version does not know the table.
    /// </summary>
    private static bool ChangesRowLevelSecurity(string sql, IReadOnlySet<string> created)
    {
        var onNewTables = NewTableSecurity.Matches(sql)
            .Where(m => created.Contains(MigrationSourceFiles.ResolveTable(m.Groups["table"].Value)))
            .Select(m => (Start: m.Index, End: m.Index + m.Length))
            .ToList();
        return RowLevelSecurity.Matches(sql)
            .Any(m => !onNewTables.Any(span => m.Index >= span.Start && m.Index < span.End));
    }

    /// <summary>
    /// A call that runs SQL the guard cannot read as additive, or a helper. A
    /// <c>migrationBuilder.Sql</c> whose argument is a literal, or a constant of the class that holds one,
    /// and whose interpolation holes each name such a constant, is read statement by statement, and passes when each is in <see cref="AdditiveStatements"/>. A
    /// non-unique <c>ConcurrentIndexBuilder.Build</c>, which the repository requires for an index on an
    /// existing table, is not a helper here; <c>BuildUnique</c> is a unique index.
    /// </summary>
    private static bool RunsSqlOrCallsAHelper(string up, IReadOnlySet<string> created)
    {
        var (_, literals) = MigrationSourceFiles.Scan(up);
        var code = DeclarationHeads.Replace(Attributes.Replace(MigrationSourceFiles.CodeOnly(up), Blank), Blank);
        if (Helper.IsMatch(ConcurrentBuild.Replace(Signature.Replace(code, string.Empty, 1), "(")))
            return true;

        var constants = MigrationSourceFiles.StringDeclarations(up);
        foreach (Match call in SqlCall.Matches(code))
        {
            var argument = call.Index + call.Length;
            while (argument < code.Length && char.IsWhiteSpace(code[argument]))
                argument++;

            string? text = null;
            if (literals.FirstOrDefault(l => l.Start > argument && l.Start <= argument + 6) is { End: > 0 } literal)
            {
                if (EndsArgument(code, literal.End))
                    text = MigrationSourceFiles.FilledText(up, literal, constants);
            }
            else if (Identifier.Match(code, argument) is { Success: true } name && name.Index == argument
                && EndsArgument(code, argument + name.Length)
                && constants.TryGetValue(name.Value, out var declaration))
            {
                var (_, inner) = MigrationSourceFiles.Scan(declaration);
                if (inner.Count == 1)
                    text = MigrationSourceFiles.FilledText(declaration, inner[0], constants);
            }

            if (text is null || !IsAdditive(text, created))
                return true;
        }

        return false;
    }

    /// <summary>Whether the first argument ends at <paramref name="at"/>: its closing quotes, then a comma or the call's end.</summary>
    private static bool EndsArgument(string code, int at)
    {
        while (at < code.Length && (code[at] == '"' || char.IsWhiteSpace(code[at])))
            at++;
        return at < code.Length && code[at] is ')' or ',';
    }

    /// <summary>
    /// Whether every statement of <paramref name="sql"/> is one of <see cref="AdditiveStatements"/>. A
    /// dollar-quoted body (a function, a <c>DO</c> block) is never read as additive.
    /// </summary>
    private static bool IsAdditive(string sql, IReadOnlySet<string> created)
    {
        var text = MigrationSourceFiles.SqlCommentsBlanked(sql);
        if (DollarQuote.IsMatch(text))
            return false;

        return SqlStatements(text).All(statement => AdditiveStatements.Any(shape =>
            shape.Pattern.Match(statement) is { Success: true } m
            && (!shape.OnNewTable || created.Contains(MigrationSourceFiles.ResolveTable(m.Groups["table"].Value)))));
    }

    /// <summary>The statements of a script, split at semicolons outside its single-quoted literals.</summary>
    private static IEnumerable<string> SqlStatements(string sql)
    {
        var start = 0;
        var quoted = false;
        for (var i = 0; i <= sql.Length; i++)
        {
            if (i < sql.Length && sql[i] == '\'')
                quoted = !quoted;
            if (i < sql.Length && (quoted || sql[i] != ';'))
                continue;
            var statement = sql[start..i].Trim();
            if (statement.Length > 0)
                yield return statement;
            start = i + 1;
        }
    }

    /// <summary>
    /// The SQL statements that add without changing what an older version reads or writes: a new
    /// table, row level security and its policies on that table, a non-unique index, a comment.
    /// </summary>
    private static readonly (Regex Pattern, bool OnNewTable)[] AdditiveStatements =
    [
        (new(@"^CREATE\s+TABLE\s+(?<table>[^\s(]+)\s*\(", SqlStatement), true),
        (new(@"^ALTER\s+TABLE\s+(?:ONLY\s+)?(?<table>\S+)\s+(?:ENABLE|FORCE)\s+ROW\s+LEVEL\s+SECURITY$", SqlStatement), true),
        (new(@"^(?:CREATE\s+POLICY\s+\S+|DROP\s+POLICY\s+IF\s+EXISTS\s+\S+)\s+ON\s+(?<table>[^\s;]+)(?:\s|$)", SqlStatement), true),
        (new(@"^CREATE\s+INDEX\s+CONCURRENTLY\s+(?:IF\s+NOT\s+EXISTS\s+)?\S+\s+ON\s", SqlStatement), false),
        (new(@"^CREATE\s+INDEX\s+(?:IF\s+NOT\s+EXISTS\s+)?\S+\s+ON\s+(?:ONLY\s+)?(?<table>[^\s(]+)", SqlStatement), true),
        (new(@"^COMMENT\s+ON\s", SqlStatement), false),
    ];

    private const RegexOptions SqlStatement = RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled;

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
        "changes a column's type", "drops a unique key",
    };

    private const RegexOptions Sql = RegexOptions.IgnoreCase | RegexOptions.Compiled;

    /// <summary>
    /// A table reference in SQL: an interpolated <c>{table}</c> hole, a C#-escaped quoted name, a
    /// <c>format</c> placeholder and a name concatenated in a <c>DO</c> block included.
    /// </summary>
    private const string Table = @"[\w.""{}\[\]\\%']+";

    private static readonly (Regex Pattern, string Operation)[] Unconditional =
    [
        (new(@"\.DropTable\s*\(", RegexOptions.Compiled), "drops a table"),
        (new(@"\.DropColumn\s*\(", RegexOptions.Compiled), "drops a column"),
        (new(@"\.RenameTable\s*\(", RegexOptions.Compiled), "renames a table"),
        (new(@"\.RenameColumn\s*\(", RegexOptions.Compiled), "renames a column"),
        (new(@"\.AlterColumn\s*[<(]", RegexOptions.Compiled), "alters a column"),
        (new(@"\.DropIndex\s*\(|\bConcurrentIndexBuilder\s*\.\s*Drop\s*\(", RegexOptions.Compiled), "drops a key or an index"),
        (new(@"\.(?:DropUniqueConstraint|DropPrimaryKey)\s*\(", RegexOptions.Compiled), "drops a unique key"),
        (new(@"\.(?:DropSequence|DropSchema)\s*\(", RegexOptions.Compiled), "drops something"),
        (new(@"\.DeleteData\s*\(", RegexOptions.Compiled), "deletes rows"),
        (new(@"\.UpdateData\s*\(", RegexOptions.Compiled), "updates rows"),
        (new(@"\bBuildUnique\s*\(", RegexOptions.Compiled), "adds a unique index"),
        (new(@"\bPagedTenantSql\.", RegexOptions.Compiled), "updates rows"),
        (new($@"\bUPDATE\s+(?:ONLY\s+)?{Table}\s+(?:AS\s+)?(?:\w+\s+)?SET\b", Sql), "updates rows"),
        (new(@"\bDELETE\s+FROM\b|\bTRUNCATE\b", Sql), "deletes rows"),
        (new(@"\bINSERT\s+INTO\b[^;]*?\bSELECT\b", Sql), "copies rows"),
        (new(@"\bDROP\s+(?:TABLE|COLUMN|VIEW|MATERIALIZED\s+VIEW|TYPE|SCHEMA|SEQUENCE|FUNCTION|PROCEDURE|TRIGGER)\b", Sql), "drops something"),
        (new(@"\bSET\s+SCHEMA\b", Sql), "renames something"),
        // PostgreSQL makes COLUMN optional: ALTER TABLE t DROP x.
        (new($@"\bALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?{Table}[^;]*?[\s,""]DROP\s+(?!CONSTRAINT\b|DEFAULT\b|NOT\s+NULL\b|IDENTITY\b|EXPRESSION\b|COLUMN\b)(?:IF\s+EXISTS\s+)?[\w""{{}}\\%']+", Sql), "drops a column"),
        (new(@"\bDROP\s+(?:INDEX|CONSTRAINT)\b", Sql), "drops a key or an index"),
        (new(@"\bRENAME\s+(?:TO|COLUMN|CONSTRAINT)\b|\bRENAME\s+\w+\s+TO\b", Sql), "renames something"),
        (new(@"\bALTER\s+COLUMN\b|\bSET\s+NOT\s+NULL\b", Sql), "alters a column"),
        // COLUMN is optional here too: ALTER TABLE t ALTER x TYPE numeric.
        (new(@"\bALTER\s+(?:COLUMN\s+)?[\w""{}\\%']+\s+(?:SET\s+DATA\s+)?TYPE\b", Sql), "changes a column's type"),
        (new(@"\bADD\s+(?:CONSTRAINT|CHECK|UNIQUE|PRIMARY\s+KEY|FOREIGN\s+KEY)\b", Sql), "adds a constraint"),
        (new(@"\bCREATE\s+UNIQUE\s+INDEX\b", Sql), "adds a unique index"),
        (new(@"\bCREATE\s+(?:OR\s+REPLACE\s+)?(?:CONSTRAINT\s+)?TRIGGER\b|\bCREATE\s+OR\s+REPLACE\s+(?:FUNCTION|PROCEDURE)\b", Sql), "adds a trigger or replaces a function"),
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

    /// <summary>
    /// An attribute list on its own line (<c>[OverlapSafe("...")]</c>) and the head of a member declaration
    /// (<c>private static string Cleanup(</c>): the class text <see cref="MigrationSourceFiles.UpAndItsSql"/> returns
    /// holds both, and neither is a call.
    /// </summary>
    private static readonly Regex Attributes = new(
        @"(?m)^[ \t]*\[[ \t]*[A-Z][^\]\r\n]*\][ \t\r]*$", RegexOptions.Compiled);

    private static readonly Regex DeclarationHeads = new(
        @"(?m)^[ \t]*(?:(?:public|private|protected|internal|static|override|partial|readonly|virtual|sealed|async|unsafe)[ \t]+)+[\w<>\[\],.?]+[ \t]+[A-Z]\w*[ \t]*\(",
        RegexOptions.Compiled);

    private static string Blank(Match match) => new(' ', match.Length);

    /// <summary>The start of <see cref="MigrationSourceFiles.UpBody"/>, whose <c>Up(</c> is not a call.</summary>
    private static readonly Regex Signature = new(@"^\s*void\s+Up\s*\(", RegexOptions.Compiled);

    private static readonly Regex SqlCall = new(@"\bmigrationBuilder\s*\.\s*Sql\s*\(", RegexOptions.Compiled);

    private static readonly Regex ConcurrentBuild = new(@"\bConcurrentIndexBuilder\s*\.\s*Build\s*\(", RegexOptions.Compiled);

    private static readonly Regex Identifier = new(@"[A-Za-z_]\w*", RegexOptions.Compiled);

    private static readonly Regex DollarQuote = new(@"\$\w*\$", RegexOptions.Compiled);

    private static readonly Regex RowLevelSecurity = new(
        @"\b(?:CREATE|ALTER|DROP)\s+POLICY\b|\b(?:ENABLE|DISABLE|FORCE)\s+ROW\s+LEVEL\s+SECURITY\b", Sql);

    /// <summary>Row level security turned on and forced on a table, and a policy given to it, with the table.</summary>
    private static readonly Regex NewTableSecurity = new(
        @"\bALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?(?<table>[^\s;]+)\s+(?:ENABLE|FORCE)\s+ROW\s+LEVEL\s+SECURITY\b"
        + @"|\b(?:CREATE\s+POLICY\s+[^\s;]+|DROP\s+POLICY\s+IF\s+EXISTS\s+[^\s;]+)\s+ON\s+(?<table>[^\s;]+)", Sql);

    /// <summary>A column added in raw SQL whose default calls a function; see <see cref="VolatileDefault"/>.</summary>
    private static readonly Regex RawColumnDefault = new(
        @"\bADD\s+(?!CONSTRAINT\b|CHECK\b|UNIQUE\b|PRIMARY\b|FOREIGN\b)(?:COLUMN\s+)?(?:IF\s+NOT\s+EXISTS\s+)?[\w""]+\s+[^;]*?\bDEFAULT\s+\(?\s*(?<function>[\w.]+)\s*\(", Sql);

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
        @"\bdefaultValueSql\s*:\s*""\(?\s*(?<function>[\w.]+)\s*\(", RegexOptions.Compiled);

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

    /// <summary>A migration's source as the chain runs it (<see cref="MigrationSourceFiles.UpAndItsSql"/>).</summary>
    private static string Read(string id) => MigrationSourceFiles.UpAndItsSql(MigrationSourceFiles.Source(File(id)));
}
