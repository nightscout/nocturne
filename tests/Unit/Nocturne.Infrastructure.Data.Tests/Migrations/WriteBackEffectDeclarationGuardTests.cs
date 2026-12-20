using System.Reflection;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// A migration that writes a table write-back sends (<see cref="WriteBackWrites.Sendable"/>) says what it does
/// to rows write-back already sent (<see cref="WriteBackEffectAttribute"/>): a step that is not a person's
/// write emits no write-back event, so the upstream keeps the copy it was sent
/// (<c>docs/postgres/write-back-effect.md</c>). Jobs and startup data passes are held to the same rule by the
/// API tests' <c>WriteBackEffectJobGuardTests</c>.
/// <para>
/// It reads a migration's source through <see cref="MigrationSourceFiles.UpAndItsSql"/>, the text
/// <see cref="MigrationOverlapDeclarationGuardTests"/> reads: the class without <c>Down</c>, so the SQL a constant,
/// a property or a helper holds is read too. The match is syntactic and the reason is for the
/// reviewer. It cannot see a write through a helper outside the migration's class, SQL built at run time, or a write whose
/// table it cannot read as a name (which it reads as a write of a sendable table), and it cannot tell whether a
/// declared reason is true. An identity column is one of <see cref="WriteBackWrites.Sendable"/>'s: it sees the
/// <c>SET</c> list of an <c>UPDATE</c> and the columns of <c>UpdateData</c>, not an identity changed by a
/// <c>DELETE</c> and re-insert.
/// </para>
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class WriteBackEffectDeclarationGuardTests
{
    /// <summary>The squashed baseline (its file is <c>…_Baseline.cs</c>, and it keeps the id of the last migration it replaced). Every migration after it carries a declaration if it writes a sendable table.</summary>
    private const string Baseline = "20261026195407_AddReleaseNotices";

    private static readonly IReadOnlyDictionary<string, TypeInfo> Migrations = ReadMigrations();

    [Fact]
    public void TheBaselineExists()
    {
        Migrations.Keys.Should().Contain(Baseline,
            "the cutoff names a real migration, or every migration before a renamed one escapes the rule");
    }

    [Fact]
    public void EveryMigrationThatWritesASendableTableDeclaresItsEffect()
    {
        var undeclared = Migrations.Keys
            .Where(id => string.CompareOrdinal(id, Baseline) > 0)
            .Where(id => WriteBackWrites.InMigration(Read(id)).Writes && Declaration(id) is null)
            .Select(id => $"{id}: {string.Join("; ", WriteBackWrites.InMigration(Read(id)).Evidence.Distinct())}")
            .ToList();

        string.Join("\n", undeclared).Should().BeEmpty(
            "a migration whose Up writes a table write-back sends carries [WriteBackEffect(kind, \"reason\")]; "
            + "see docs/postgres/write-back-effect.md");
    }

    [Fact]
    public void EveryReasonSaysSomething()
    {
        var blank = Migrations
            .Where(m => m.Value.GetCustomAttribute<WriteBackEffectAttribute>() is { } declared
                && string.IsNullOrWhiteSpace(declared.Reason))
            .Select(m => m.Key)
            .ToList();

        blank.Should().BeEmpty("a reason is what the reviewer reads");
    }

    [Fact]
    public void NoMigrationThatWritesAnIdentityColumnCallsItALocalChange()
    {
        var offenders = Migrations.Keys
            .Where(id => string.CompareOrdinal(id, Baseline) > 0)
            .Where(id => WriteBackWrites.InMigration(Read(id)).Identity
                && Declaration(id) is { } declared && WriteBackWrites.Refuses(declared.Effect, identity: true))
            .ToList();

        offenders.Should().BeEmpty(
            "a migration that writes legacy_id, original_id or a fingerprint of a sendable table is "
            + "TouchesNoSentRow, ChangesIdentityKeepingUpstreamResolvable or, for a known gap that cites its issue, "
            + "LosesSentIdentity; see docs/postgres/write-back-effect.md");
    }

    [Theory]
    [InlineData("migrationBuilder.Sql(\"UPDATE boluses SET insulin = 0;\");", "UPDATE boluses")]
    [InlineData("migrationBuilder.Sql(\"UPDATE ONLY state_spans AS s SET ended_at = now();\");", "UPDATE state_spans")]
    [InlineData("migrationBuilder.Sql(\"INSERT INTO carb_intakes (id) SELECT id FROM x;\");", "INSERT INTO carb_intakes")]
    [InlineData("migrationBuilder.Sql(\"DELETE FROM temp_basals WHERE id = 1;\");", "DELETE FROM temp_basals")]
    [InlineData("migrationBuilder.Sql(\"MERGE INTO notes n USING x ON n.id = x.id WHEN MATCHED THEN DELETE;\");", "MERGE INTO notes")]
    [InlineData("migrationBuilder.Sql(\"TRUNCATE TABLE bg_checks;\");", "TRUNCATE bg_checks")]
    [InlineData("migrationBuilder.UpdateData(table: \"boluses\", keyColumn: \"id\", keyValue: 1, column: \"insulin\", value: 2.0);", "UpdateData boluses")]
    [InlineData("migrationBuilder.InsertData(table: \"notes\", column: \"id\", value: 1);", "InsertData notes")]
    [InlineData("migrationBuilder.DeleteData(table: \"boluses\", keyColumn: \"id\", keyValue: 1);", "DeleteData boluses")]
    [InlineData("migrationBuilder.Sql(PagedTenantSql.ForTempBasals(\"SET x = 1\", 500));", "PagedTenantSql.ForTempBasals temp_basals")]
    [InlineData("migrationBuilder.Sql(PagedTenantSql.ForTable(\"boluses\", \"SET x = 1\", 500));", "PagedTenantSql.ForTable boluses")]
    [InlineData("migrationBuilder.Sql($\"UPDATE {table} SET x = NULL;\");", "UPDATE <table not resolvable to a literal name>")]
    [InlineData("migrationBuilder.Sql(PagedTenantSql.ForTable(table, \"SET x = 1\", 500));", "PagedTenantSql.ForTable <table not resolvable to a literal name>")]
    public void TheGuardSeesEachWayAMigrationWritesASendableTable(string up, string evidence)
    {
        var found = WriteBackWrites.InMigration(up);

        found.Writes.Should().BeTrue();
        found.Evidence.Should().Contain(evidence);
    }

    [Theory]
    [InlineData("WITH c AS (UPDATE tenants SET x = 1 RETURNING id) UPDATE boluses SET insulin = 0;", "UPDATE boluses")]
    [InlineData("WITH c AS (UPDATE notes SET x = 1 RETURNING id) UPDATE boluses SET insulin = 0;", "UPDATE boluses")]
    [InlineData("WITH c AS (UPDATE notes SET x = 1 RETURNING id) UPDATE boluses SET insulin = 0;", "UPDATE notes")]
    [InlineData("WITH c AS (UPDATE tenants SET x = 1 RETURNING id) INSERT INTO boluses (id) SELECT id FROM c;", "INSERT INTO boluses")]
    [InlineData("WITH c AS (UPDATE tenants SET x = 1 RETURNING id) DELETE FROM boluses USING c WHERE boluses.id = c.id;", "DELETE FROM boluses")]
    [InlineData("WITH c AS (UPDATE tenants SET x = 1 RETURNING id) MERGE INTO boluses b USING c ON b.id = c.id WHEN MATCHED THEN DELETE;", "MERGE INTO boluses")]
    [InlineData("WITH c AS (UPDATE tenants SET x = 1 RETURNING id) UPDATE tenants SET y = 1 WHERE EXISTS (UPDATE therapy_settings SET dia = 0 RETURNING id);", "UPDATE therapy_settings")]
    public void TheGuardSeesAWriteChainedAfterAnotherInOneStatement(string sql, string evidence)
    {
        var found = WriteBackWrites.InMigration($"migrationBuilder.Sql(\"{sql}\");");

        found.Writes.Should().BeTrue();
        found.Evidence.Should().Contain(evidence);
    }

    [Theory]
    [InlineData("WITH c AS (UPDATE tenants SET x = 1 RETURNING id) UPDATE boluses SET legacy_id = NULL;", true)]
    [InlineData("WITH c AS (UPDATE boluses SET insulin = 1 RETURNING id) UPDATE boluses SET legacy_id = NULL;", true)]
    [InlineData("WITH c AS (UPDATE boluses SET insulin = 1 RETURNING id) UPDATE tenants SET legacy_id = NULL;", false)]
    [InlineData("WITH c AS (UPDATE boluses SET insulin = 1 RETURNING legacy_id) UPDATE tenants SET x = 1;", false)]
    public void TheGuardReadsTheIdentityOfEachWriteChainedInOneStatement(string sql, bool identity)
    {
        WriteBackWrites.InMigration($"migrationBuilder.Sql(\"{sql}\");").Identity.Should().Be(identity);
    }

    [Theory]
    [InlineData("migrationBuilder.CreateTable(name: \"t\");\nmigrationBuilder.AddColumn<int>(name: \"x\", table: \"boluses\", nullable: true);")]
    [InlineData("migrationBuilder.Sql(\"CREATE INDEX ix ON boluses (x);\");")]
    [InlineData("migrationBuilder.Sql(\"UPDATE tenants SET slug = lower(slug);\");")]
    [InlineData("migrationBuilder.Sql(\"DELETE FROM job_ledger WHERE job = 'x';\");")]
    [InlineData("migrationBuilder.UpdateData(table: \"tenants\", keyColumn: \"id\", keyValue: 1, column: \"slug\", value: \"a\");")]
    [InlineData("migrationBuilder.Sql(PagedTenantSql.ForTable(\"entries\", \"SET x = 1\", 500));")]
    [InlineData("// UPDATE boluses SET insulin = 0;\nmigrationBuilder.Sql(\"SELECT 1;\");")]
    [InlineData("migrationBuilder.Sql(\"SELECT * FROM boluses WHERE insulin = 0;\");")]
    public void TheGuardPassesAMigrationThatWritesNoSendableTable(string up)
    {
        WriteBackWrites.InMigration(up).Writes.Should().BeFalse();
    }

    [Theory]
    [InlineData("migrationBuilder.Sql(\"UPDATE boluses SET legacy_id = lower(legacy_id) WHERE legacy_id <> lower(legacy_id);\");")]
    [InlineData("migrationBuilder.Sql(\"UPDATE notes SET x = 1, original_id = NULL;\");")]
    [InlineData("migrationBuilder.Sql(\"UPDATE bg_checks SET upstream_fingerprint = NULL;\");")]
    [InlineData("migrationBuilder.Sql(\"UPDATE bg_checks SET write_back_sent_fingerprint = NULL;\");")]
    [InlineData("migrationBuilder.UpdateData(table: \"boluses\", keyColumn: \"id\", keyValue: 1, column: \"legacy_id\", value: \"a\");")]
    [InlineData("migrationBuilder.Sql(\"UPDATE boluses SET insulin = (SELECT x FROM y WHERE y.id = boluses.id), legacy_id = lower(legacy_id);\");")]
    [InlineData("migrationBuilder.Sql(\"UPDATE boluses SET notes = '(', legacy_id = lower(legacy_id)\");")]
    [InlineData("migrationBuilder.Sql(\"UPDATE boluses SET note = 'see WHERE', legacy_id = lower(legacy_id)\");")]
    [InlineData("migrationBuilder.Sql(\"UPDATE boluses SET (legacy_id, notes) = (lower(legacy_id), 'x');\");")]
    [InlineData("migrationBuilder.Sql(\"UPDATE boluses SET notes = E'it\\\\'s', legacy_id = lower(legacy_id) WHERE data_source = 'x';\");")]
    [InlineData("migrationBuilder.Sql(\"UPDATE boluses SET notes = $$it's$$, legacy_id = lower(legacy_id) WHERE data_source = 'x';\");")]
    [InlineData("migrationBuilder.Sql(\"UPDATE boluses SET \\\"o'brien\\\" = 1, legacy_id = lower(legacy_id) WHERE data_source = 'x';\");")]
    [InlineData("migrationBuilder.Sql(\"UPDATE boluses SET \\\"legacy_id\\\" = lower(legacy_id);\");")]
    [InlineData("migrationBuilder.Sql(@\"UPDATE boluses SET \"\"legacy_id\"\" = lower(legacy_id);\");")]
    [InlineData("migrationBuilder.Sql(\"UPDATE boluses SET (\\\"legacy_id\\\", notes) = (lower(legacy_id), 'x');\");")]
    public void TheGuardSeesAWriteOfAnIdentityColumn(string up)
    {
        WriteBackWrites.InMigration(up).Identity.Should().BeTrue();
    }

    [Theory]
    [InlineData("migrationBuilder.Sql(\"UPDATE boluses SET insulin = 0 WHERE legacy_id IS NULL;\");")]
    [InlineData("migrationBuilder.Sql(\"UPDATE boluses SET insulin = b.insulin FROM other b WHERE b.original_id = boluses.original_id;\");")]
    [InlineData("migrationBuilder.Sql(\"DELETE FROM boluses WHERE legacy_id IS NULL;\");")]
    [InlineData("migrationBuilder.Sql(\"UPDATE tenants SET legacy_id = 'x';\");")]
    public void TheGuardDoesNotReadAnIdentityColumnItOnlyFilterOnAsAWrite(string up)
    {
        WriteBackWrites.InMigration(up).Identity.Should().BeFalse();
    }

    [Fact]
    public void TheGuardReadsTheSqlConstantsUpReads_AndNotThoseOnlyDownReads()
    {
        const string source = """"
            public partial class X : Migration
            {
                private const string Fix = "UPDATE boluses SET insulin = 0;";
                internal const string Restore = "UPDATE notes SET text = '';";
                protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(Fix);
                protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(Restore);
            }
            """";

        var found = WriteBackWrites.InMigration(MigrationSourceFiles.UpAndItsSql(source));

        found.Evidence.Should().Contain("UPDATE boluses").And.NotContain("UPDATE notes");
    }

    [Fact]
    public void TheGuardDoesNotReadAHelperOnlyDownCallsAsAWriteOfUp()
    {
        const string source = """"
            public partial class X : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("SELECT 1;");
                protected override void Down(MigrationBuilder migrationBuilder) => Restore(migrationBuilder);
                private static void Restore(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("UPDATE boluses SET insulin = 0;");
            }
            """";

        WriteBackWrites.InMigration(MigrationSourceFiles.UpAndItsSql(source)).Writes.Should().BeFalse();
    }

    [Theory]
    [InlineData("Restore(migrationBuilder)")]
    [InlineData("this.Restore(migrationBuilder)")]
    [InlineData("X.Restore(migrationBuilder)")]
    public void TheGuardReadsAHelperBothUpAndDownCall(string call)
    {
        var source = """"
            public partial class X : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder) => CALL;
                protected override void Down(MigrationBuilder migrationBuilder) => Restore(migrationBuilder);
                private static void Restore(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("UPDATE boluses SET insulin = 0;");
            }
            """".Replace("CALL", call);

        WriteBackWrites.InMigration(MigrationSourceFiles.UpAndItsSql(source)).Writes.Should().BeTrue();
    }

    [Fact]
    public void TheGuardReadsAHelperUpNamesOnlyInAnInterpolationHole()
    {
        const string source = """"
            public partial class X : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql($"SELECT {Restore()};");
                protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(Restore());
                private static string Restore() => "UPDATE boluses SET insulin = 0;";
            }
            """";

        WriteBackWrites.InMigration(MigrationSourceFiles.UpAndItsSql(source)).Writes.Should().BeTrue();
    }

    [Fact]
    public void NoMigrationDeclaresLosingAnIdentityItDoesNotWrite()
    {
        var offenders = Migrations.Keys
            .Where(id => string.CompareOrdinal(id, Baseline) > 0)
            .Where(id => Declaration(id) is { } declared
                && WriteBackWrites.RefusesLoss(declared.Effect, WriteBackWrites.InMigration(Read(id)).Identity))
            .ToList();

        offenders.Should().BeEmpty("LosesSentIdentity records a step that writes an identity column; see docs/postgres/write-back-effect.md");
    }

    [Fact]
    public void EveryLostIdentityCitesItsIssue()
    {
        var offenders = Migrations
            .Where(m => m.Value.GetCustomAttribute<WriteBackEffectAttribute>() is { Effect: WriteBackEffect.LosesSentIdentity } declared
                && !WriteBackWrites.CitesIssue(declared.Reason))
            .Select(m => m.Key)
            .ToList();

        offenders.Should().BeEmpty("a step that loses a sent identity names the open issue that tracks it, as #n");
    }

    [Theory]
    [InlineData(WriteBackEffect.LosesSentIdentity, true, false)]
    [InlineData(WriteBackEffect.LosesSentIdentity, false, true)]
    [InlineData(WriteBackEffect.TouchesNoSentRow, false, false)]
    [InlineData(WriteBackEffect.ChangesSentRowsLocally, false, false)]
    public void LosingAnIdentityIsAcceptedOnAnIdentityWriteAndRefusedWithout(WriteBackEffect effect, bool identity, bool refused)
    {
        WriteBackWrites.RefusesLoss(effect, identity).Should().Be(refused);
    }

    [Theory]
    [InlineData("Rewrites ids. Tracked in #6165.", true)]
    [InlineData("Rewrites ids.", false)]
    [InlineData("Rewrites ids, see #.", false)]
    public void AReasonCitesAnIssueWhenItHoldsAHashAndANumber(string reason, bool cites)
    {
        WriteBackWrites.CitesIssue(reason).Should().Be(cites);
    }

    [Theory]
    [InlineData(WriteBackEffect.LosesSentIdentity, true, false)]
    [InlineData(WriteBackEffect.TouchesNoSentRow, true, false)]
    [InlineData(WriteBackEffect.ChangesIdentityKeepingUpstreamResolvable, true, false)]
    [InlineData(WriteBackEffect.ChangesSentRowsLocally, true, true)]
    [InlineData(WriteBackEffect.ChangesSentDoseOrTimeLocally, true, true)]
    [InlineData(WriteBackEffect.ChangesSentRowsLocally, false, false)]
    [InlineData(WriteBackEffect.ChangesSentDoseOrTimeLocally, false, false)]
    public void AStepThatWritesAnIdentityColumnIsNeverALocalChange(WriteBackEffect effect, bool identity, bool refused)
    {
        WriteBackWrites.Refuses(effect, identity).Should().Be(refused);
    }

    /// <summary>Shipped migrations, so a pattern that stops matching real source cannot pass unseen.</summary>
    [Theory]
    [InlineData("20261113063941_KeyStateSpansOnLegacyId", true)]
    [InlineData("20261217231315_MergeTandemExerciseCopies", true)]
    [InlineData("20261216211034_ClearInventedDiaFromTherapySettings", true)]
    [InlineData("20261209155714_AddStateSpanTenantHistoryIndex", false)]
    [InlineData("20261209223859_AddNotificationBellMutes", false)]
    [InlineData("20261211111003_AddRemoteControlRegistrations", false)]
    public void TheGuardReadsShippedMigrations(string id, bool writes)
    {
        WriteBackWrites.InMigration(Read(id)).Writes.Should().Be(writes);
    }

    [Theory]
    [InlineData("var b = await db.Boluses.FirstAsync(); db.Boluses.Remove(b); await db.SaveChangesAsync();", "saves or removes through Boluses")]
    [InlineData("await context.TempBasals.Where(t => t.Id == id).ExecuteDeleteAsync();", "saves or removes through TempBasals")]
    [InlineData("var n = new NoteEntity(); db.Add(n); await db.SaveChangesAsync();", "saves or removes NoteEntity")]
    [InlineData("await db.Database.ExecuteSqlRawAsync(\"UPDATE state_spans SET x = 1\");", "UPDATE state_spans")]
    [InlineData("const string Sql = \"DELETE FROM carb_intakes WHERE x\";", "DELETE FROM carb_intakes")]
    public void TheGuardSeesEachWayASourceWritesASendableTable(string source, string evidence)
    {
        var found = WriteBackWrites.InSource(source, own: true);

        found.Writes.Should().BeTrue();
        found.Evidence.Should().Contain(evidence);
    }

    [Theory]
    [InlineData("var b = await db.Boluses.FirstAsync(); return b.Insulin;")]
    [InlineData("var t = new TenantEntity(); db.Tenants.Remove(t); await db.SaveChangesAsync();")]
    [InlineData("// db.Boluses.Remove(b); await db.SaveChangesAsync();")]
    [InlineData("var n = new NoteEntity(); await db.Alerts.AddRangeAsync(); ")]
    [InlineData("await db.Tenants.ExecuteUpdateAsync(s => s.SetProperty(t => t.Slug, \"a\"));")]
    public void TheGuardPassesASourceThatWritesNoSendableTable(string source)
    {
        WriteBackWrites.InSource(source, own: true).Writes.Should().BeFalse();
    }

    [Theory]
    [InlineData("await db.Boluses.ExecuteUpdateAsync(s => s.SetProperty(b => b.LegacyId, b => b.LegacyId.ToLower()));", true)]
    [InlineData("await db.Notes.ExecuteUpdateAsync(s => s.SetProperty(n => n.OriginalId, (string?)null));", true)]
    [InlineData("await db.Database.ExecuteSqlRawAsync(\"UPDATE boluses SET legacy_id = lower(legacy_id)\");", true)]
    [InlineData("await db.Boluses.ExecuteUpdateAsync(s => s.SetProperty(b => b.Insulin, 0.0));", false)]
    [InlineData("var b = await db.Boluses.FirstAsync(); b.LegacyId = id; await db.SaveChangesAsync();", true)]
    public void TheGuardSeesAWriteOfAnIdentityColumnInASource(string source, bool identity)
    {
        WriteBackWrites.InSource(source, own: true).Identity.Should().Be(identity);
    }

    [Theory]
    [InlineData("var b = new BolusEntity { }; b.LegacyId = model.LegacyId; await db.SaveChangesAsync();")]
    [InlineData("await db.Boluses.ExecuteUpdateAsync(s => s.SetProperty(b => b.LegacyId, x));")]
    [InlineData("await db.Database.ExecuteSqlRawAsync(\"UPDATE boluses SET legacy_id = lower(legacy_id)\");")]
    public void AFileTheStepOnlyCallsIntoReportsItsWritesAndNoIdentity(string source)
    {
        var called = WriteBackWrites.InSource(source, own: false);

        called.Writes.Should().BeTrue();
        called.Identity.Should().BeFalse();
        WriteBackWrites.InSource(source, own: true).Identity.Should().BeTrue();
    }

    [Fact]
    public void TheGuardReadsSqlHeldByAPropertyAndAHelperBeforeUp()
    {
        const string source = """"
            public partial class X : Migration
            {
                internal static string UpSql { get; } = PagedTenantSql.ForTempBasals("""
                    UPDATE temp_basals SET legacy_id = NULL WHERE x;
                    """, 500);
                private static string Cleanup() => "DELETE FROM boluses WHERE x";
                internal static string DownSql { get; } = "UPDATE notes SET text = ''";
                protected override void Up(MigrationBuilder migrationBuilder) { migrationBuilder.Sql(UpSql); migrationBuilder.Sql(Cleanup()); }
                protected override void Down(MigrationBuilder migrationBuilder)
                {
                    migrationBuilder.Sql(DownSql);
                    migrationBuilder.Sql("UPDATE carb_intakes SET x = 1");
                }
            }
            """";

        var found = WriteBackWrites.InMigration(MigrationSourceFiles.UpAndItsSql(source));

        found.Evidence.Should().Contain(["UPDATE temp_basals", "DELETE FROM boluses"])
            .And.NotContain(["UPDATE notes", "UPDATE carb_intakes"]);
        found.Identity.Should().BeTrue();
    }

    [Fact]
    public void TheGuardReadsAnExpressionBodiedDownAndAMemberDeclaredAfterUp()
    {
        const string source = """"
            public partial class X : Migration
            {
                protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(Later);
                protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("UPDATE notes SET x = 1");
                private const string Later = "UPDATE boluses SET x = 1";
            }
            """";

        WriteBackWrites.InMigration(MigrationSourceFiles.UpAndItsSql(source)).Evidence
            .Should().Contain("UPDATE boluses").And.NotContain("UPDATE notes");
    }

    [Fact]
    public void TheSendableTablesComeFromTheModel()
    {
        WriteBackWrites.Sendable.Tables.Should().Contain(["boluses", "state_spans", "temp_basals", "notes", "heart_rates"]);
        WriteBackWrites.Sendable.Tables.Should().NotContain(["tenants", "entries"]);
        WriteBackWrites.Sendable.Tables.Should().Contain(
            ["therapy_settings", "basal_schedules", "carb_ratio_schedules", "sensitivity_schedules", "target_range_schedules", "foods"],
            "write-back upserts the Nightscout profile and food documents these tables hold");
        WriteBackWrites.Sendable.IdentityColumns.Should().Contain(["legacy_id", "original_id"]);
    }

    private static WriteBackEffectAttribute? Declaration(string id) =>
        Migrations[id].GetCustomAttribute<WriteBackEffectAttribute>();

    private static IReadOnlyDictionary<string, TypeInfo> ReadMigrations()
    {
        using var context = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseNpgsql(npgsql => npgsql.UseNocturneMigrations())
            .Options);
        return context.GetService<IMigrationsAssembly>().Migrations;
    }

    /// <summary>A migration's source as the chain runs it (<see cref="MigrationSourceFiles.UpAndItsSql"/>).</summary>
    private static string Read(string id) =>
        MigrationSourceFiles.UpAndItsSql(MigrationSourceFiles.Source(
            MigrationSourceFiles.All().Single(f => MigrationSourceFiles.Name(f) == id)));
}
