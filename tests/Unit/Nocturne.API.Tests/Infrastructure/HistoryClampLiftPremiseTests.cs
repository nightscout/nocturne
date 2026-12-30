using System.ComponentModel.DataAnnotations.Schema;
using System.Reflection;
using System.Text.RegularExpressions;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using RegexMatch = System.Text.RegularExpressions.Match;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// Keeps true what makes a lifted insert safe (see <see cref="HistoryClampLiftAllowlistTests"/>): an
/// insert by a clamped reader returns only the row it wrote and reads no other. An upsert, a trigger
/// or a default that reads a table would let it reach rows the clamp hides, and only the two files
/// that own the setting may write <c>app.history_clamped</c>.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class HistoryClampLiftPremiseTests
{
    private static readonly IReadOnlyList<(string File, string Text)> Sources = ReadSources();

    private static readonly string[] SettingWriters =
    [
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/HistoryClampLiftExtensions.cs",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Interceptors/TenantConnectionInterceptor.cs",
    ];

    /// <summary>
    /// Literals with an optional cast, numbers, booleans and the clock: none reads a row.
    /// </summary>
    private static readonly Regex SafeDefault = new(
        @"^\s*(CURRENT_TIMESTAMP|now\(\)|'[^']*'(::[a-z\[\]]+)?|-?\d+(\.\d+)?|true|false|NULL)\s*$",
        RegexOptions.IgnoreCase);

    /// <summary>
    /// Raw SQL upserts that never run lifted: they go through neither <c>SaveChangesAsync</c> nor
    /// <c>WriteWithHistoryClampLiftedAsync</c>, so they read under the caller's clamp.
    /// </summary>
    private static readonly string[] UnliftedUpserts =
    [
        // rejected_uploads is unclamped, and its upsert runs as a plain query.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/RejectedUploadRepository.cs",
        // connector_unread_records is unclamped, and its upsert runs as a plain command.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/UnreadRecordRepository.cs",
        // owner_notices and instance_key_check are platform tables no policy covers, and their
        // inserts do nothing on conflict.
        "src/API/Nocturne.API/Services/Notifications/OwnerNoticeLedger.cs",
        // external_notifications is a platform table no policy covers, and its insert does nothing on
        // conflict.
        "src/API/Nocturne.API/Services/Notifications/External/ExternalNotificationLedger.cs",
        "src/API/Nocturne.API/Services/Platform/InstanceKey/InstanceKeyCheck.cs",
        // The peer tables are platform tables no policy covers.
        "src/API/Nocturne.API/Services/Peers/PeerAddressRules.cs",
        "src/API/Nocturne.API/Services/Peers/PeerDirectory.cs",
        "src/API/Nocturne.API/Services/Peers/PeerKeyBlocks.cs",
        "src/API/Nocturne.API/Services/Peers/PeerRequestNonces.cs",
        "src/API/Nocturne.API/Services/Peers/PeerSigningKeyStore.cs",
        // platform_policy is a platform table no policy covers, and its insert does nothing on conflict.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/TenantCreationInviteRepository.cs",
        // spent_passkey_challenges is a platform table no policy covers, and its insert does nothing on
        // conflict as a plain command.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/SpentPasskeyChallengeRepository.cs",
        // dedup_reconcile_state has no recency column, so no clamp reads it, and its insert does nothing
        // on conflict as a plain command.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Services/Deduplication/DuplicateReconciler.cs",
        // page_view_counts is a platform table no policy covers, and its upsert runs as a plain command.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/PageViewCountRepository.cs",
        // usage_report_state is a platform table no policy covers, and its insert does nothing on conflict.
        "src/API/Nocturne.API/Services/Telemetry/UsageReportStore.cs",
        // job_ledger is a platform table no policy covers, and its upserts run as plain commands.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/JobLedgerRepository.cs",
        // recreation_blocks is unclamped, and its inserts do nothing on conflict as plain commands.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/RecreationBlockStore.cs",
        // alert_evaluated_readings is unclamped, and its upsert runs as a plain command in a job scope.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/AlertEvaluatedReadingRepository.cs",
        // relay_link_proofs is a platform table no policy covers, and its upsert runs as a plain command.
        "src/API/Nocturne.API/Services/Relay/RelayDiscordStore.cs",
        // google_health_work has no recency column, so no clamp reads it, and its upserts run as plain
        // commands.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/GoogleHealthWorkRepository.cs",
        // A migration runs as the migrator, outside any reader's clamp, and upserts job_ledger rows.
        "src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/Migrations/20261102093846_AddSecondaryStreamFlagToSensorGlucose.cs",
        // A migration runs as the migrator, outside any reader's clamp, and inserts google_health_work rows.
        "src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/Migrations/20261124103542_MoveGoogleHealthStateToSlots.cs",
        // A migration runs as the migrator, outside any reader's clamp, and upserts job_ledger rows.
        "src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/Migrations/20261124222813_RetireInvalidUploadedTreatmentRows.cs",
        // A migration runs as the migrator, outside any reader's clamp, and inserts the tenant's moved settings.
        "src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/Migrations/20261203004118_MoveNocturneSettingsOutOfV3Settings.cs",
        // A migration runs as the migrator, outside any reader's clamp, and upserts job_ledger rows.
        "src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/Migrations/20261208235233_RepairBatchWideCorrelationIds.cs",
        // A migration runs as the migrator, outside any reader's clamp, and inserts recreation_blocks rows, doing
        // nothing on conflict.
        "src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/Migrations/20261219000913_RekeyMirroredStateSpans.cs",
        // A migration runs as the migrator, and tenant_roles is a platform table no policy covers; the insert does
        // nothing on conflict.
        "src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/Migrations/20261230114940_AddFollowerRole.cs",
        // A migration runs as the migrator, outside any reader's clamp, and inserts the tenant's moved settings.
        "src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/Migrations/20261223181750_MoveGlucoseProcessingSettingsOutOfV3Settings.cs",
        // A migration runs as the migrator, outside any reader's clamp, and upserts job_ledger rows.
        "src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/Migrations/20261225033014_RecomputeRatesUnderShiftedSwitches.cs",
    ];

    /// <summary>
    /// The migrations that add a trigger and its function, with every table the trigger sits on or its body reads.
    /// None is a table a clamp covers (<see cref="TheAllowedTriggersTouchOnlyUnclampedTables"/>), so a lifted insert
    /// reaches nothing through them that the clamp hides, and each migration's SQL names no other
    /// (<see cref="TheAllowedTriggersNameOnlyTheirDeclaredTables"/>).
    /// </summary>
    private static readonly (string File, string[] Tables)[] UnclampedTriggers =
    [
        // in_one_team on team_group_staff reads team_groups and team_members, platform tables no policy clamps.
        ("src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/Migrations/20261211212642_KeepStaffPlacesInTheirTeam.cs",
            ["team_group_staff", "team_groups", "team_members"]),
        // owner_fixed on each of these platform tables, which no policy clamps, reads no row.
        ("src/Infrastructure/Nocturne.Infrastructure.Data.Migrations/Migrations/20261211212651_RefuseTeamRowOwnerChanges.cs",
            ["team_groups", "team_group_people", "team_group_staff", "flag_rules"]),
    ];

    [Fact]
    public void NoSqlUpsertsButTheUnliftedOnes()
    {
        Matching(new Regex(@"\bON\s+CONFLICT\b", RegexOptions.IgnoreCase))
            .Should().BeEquivalentTo(UnliftedUpserts,
                "an INSERT … ON CONFLICT DO UPDATE run lifted would write and return an existing row the clamp hides");
    }

    [Fact]
    public void NoTriggersButOnUnclampedTables()
    {
        Matching(new Regex(@"\bCREATE\s+(OR\s+REPLACE\s+)?(CONSTRAINT\s+)?TRIGGER\b", RegexOptions.IgnoreCase))
            .Should().BeEquivalentTo(UnclampedTriggers.Select(t => t.File), "a trigger runs with the inserting statement's clamp lifted");
    }

    [Fact]
    public void OnlySessionTemporaryFunctionsButTheUnclampedTriggers()
    {
        Matching(new Regex(@"\bCREATE\s+(OR\s+REPLACE\s+)?FUNCTION\s+(?!pg_temp\.)", RegexOptions.IgnoreCase))
            .Should().BeEquivalentTo(UnclampedTriggers.Select(t => t.File),
                "a stored function could serve as a column default or a trigger body that reads other rows");
    }

    [Fact]
    public void TheAllowedTriggersTouchOnlyUnclampedTables()
    {
        var entities = typeof(ITenantScoped).Assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<TableAttribute>() is not null)
            .ToLookup(t => t.GetCustomAttribute<TableAttribute>()!.Name, StringComparer.Ordinal);
        var clamped = ShareDataCategories.GovernedTables.Values.SelectMany(tables => tables)
            .Concat(ShareDataCategories.RecencyColumns.Keys)
            .Concat(ShareDataCategories.ClampedHiddenTables)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var table in UnclampedTriggers.SelectMany(t => t.Tables).Distinct())
        {
            entities[table].Should().NotBeEmpty($"{table} is an entity's table");
            entities[table].Should().NotContain(t => typeof(ITenantScoped).IsAssignableFrom(t), $"{table} is tenant-scoped, so a clamp can cover it");
            clamped.Should().NotContain(table);
        }
    }

    [Fact]
    public void TheAllowedTriggersNameOnlyTheirDeclaredTables()
    {
        foreach (var (file, tables) in UnclampedTriggers)
        {
            var named = TablesNamedIn(Sources.Single(s => s.File == file).Text);
            named.Should().NotBeEmpty($"{file} names its tables in its SQL");
            named.Should().BeSubsetOf(tables, $"{file} declares every table its SQL names, and names each literally");
        }
    }

    [Theory]
    [InlineData("Sql(\"\"\"\nDELETE FROM a s USING b g WHERE g.id = s.b_id;\n\"\"\");", "a,b")]
    [InlineData("Sql(\"\"\"\nselect x from h join i on i.id = h.id\n\"\"\");", "h,i")]
    [InlineData("Sql(\"\"\"\nSELECT 1 FROM j, k AS kk, public.l WHERE j.id = kk.id\n\"\"\");", "j,k,l")]
    [InlineData("Sql(\"\"\"\ndelete from m using n, o x where m.id = x.id\n\"\"\");", "m,n,o")]
    [InlineData("Sql(\"\"\"\nIF NEW.a IS DISTINCT FROM OLD.a THEN RAISE EXCEPTION 'x' USING ERRCODE = 'check_violation';\n\"\"\");", "")]
    [InlineData("Sql(\"\"\"\nCREATE TRIGGER t AFTER INSERT OR UPDATE ON c FOR EACH ROW\n\"\"\");", "c")]
    [InlineData("Sql(\"\"\"\nIF x IS DISTINCT FROM (SELECT g.id FROM public.d g JOIN e USING (id))\n\"\"\");", "d,e")]
    [InlineData("Sql(\"\"\"\nINSERT INTO f VALUES (1); UPDATE g SET x = 1\n\"\"\");", "f,g")]
    [InlineData("Sql($\"\"\"\nDROP TRIGGER t ON {table};\n\"\"\");", "{")]
    [InlineData("/// Refuses an UPDATE that changes FROM here\nSql(\"\"\"\nSELECT 1\n\"\"\");", "")]
    public void TablesNamedInReadsTheSqlOfRawStringsOnly(string source, string tables)
    {
        TablesNamedIn(source).Should().Equal(tables.Split(',', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void ColumnDefaultsReadNoRows()
    {
        var defaults = new Regex(
            @"(?:HasDefaultValueSql|defaultValueSql:)\s*\(?\s*""((?:[^""\\]|\\.)*)""", RegexOptions.IgnoreCase);
        var rawDefaults = new Regex(@"\bDEFAULT\s+(?!PRIVILEGES\b|VALUES\b)([^,;""\r\n)]+(\([^)]*\))?)");

        var found = Sources
            .SelectMany(s => defaults.Matches(s.Text).Select(m => (s.File, Value: Regex.Unescape(m.Groups[1].Value)))
                .Concat(rawDefaults.Matches(s.Text).Select(m => (s.File, Value: m.Groups[1].Value))))
            .ToList();
        found.Should().Contain(d => d.Value == "CURRENT_TIMESTAMP", "the scan must see the model's defaults");

        var unsafeDefaults = found
            .Where(d => !SafeDefault.IsMatch(d.Value))
            .Select(d => $"{d.File}: {d.Value}")
            .Distinct()
            .ToList();

        unsafeDefaults.Should().BeEmpty("a default that calls a function or reads a table could return another row");
    }

    [Fact]
    public void OnlyTheOwnersWriteTheHistoryClampSetting()
    {
        var writes = new Regex(@"set_config|\bSET\s+(LOCAL\s+|SESSION\s+)?app\.history_clamped", RegexOptions.IgnoreCase);

        var writers = Sources
            .Where(s => s.Text.Contains("history_clamped", StringComparison.Ordinal) && writes.IsMatch(s.Text))
            .Select(s => s.File)
            .ToList();

        writers.Should().BeEquivalentTo(SettingWriters, "lifting the clamp goes through HistoryClampLiftExtensions");
    }

    [Theory]
    [InlineData("INSERT INTO x VALUES (1) ON CONFLICT (id) DO NOTHING", true)]
    [InlineData("the validation conflicts", false)]
    public void UpsertPatternMatchesSqlOnly(string text, bool matches)
    {
        new Regex(@"\bON\s+CONFLICT\b", RegexOptions.IgnoreCase).IsMatch(text).Should().Be(matches);
    }

    [Theory]
    [InlineData("CURRENT_TIMESTAMP", true)]
    [InlineData("now()", true)]
    [InlineData("'{}'::text[]", true)]
    [InlineData("'[]'::jsonb", true)]
    [InlineData("nextval('x')", false)]
    [InlineData("(SELECT max(id) FROM t)", false)]
    [InlineData("my_function()", false)]
    public void SafeDefaultsAreLiteralsOrTheClock(string value, bool safe)
    {
        SafeDefault.IsMatch(value).Should().Be(safe);
    }

    private static readonly Regex TableKeyword = new(@"\b(?:ON|FROM|JOIN|INTO|UPDATE|USING)\s+(?:ONLY\s+)?", RegexOptions.IgnoreCase);

    /// <summary>
    /// One item of a table list: a name, an optional alias that is not the next clause's keyword, and the comma that
    /// introduces another item.
    /// </summary>
    private static readonly Regex TableItem = new(
        @"\G(?<name>\{|(?:(?<qualifier>[a-z_]\w*)\.)?(?<table>[a-z_]\w*))"
        + @"(?:\s+(?:AS\s+)?(?!(?:WHERE|USING|JOIN|INNER|LEFT|RIGHT|FULL|CROSS|NATURAL|ON|SET|FOR|RETURNING|GROUP|ORDER|LIMIT|UNION|VALUES|SELECT|WHEN|DEFAULT)\b)[a-z_]\w*)?"
        + @"(?<comma>\s*,\s*)?",
        RegexOptions.IgnoreCase);

    /// <summary>Words that follow a table keyword without naming a table, as in <c>UPDATE ON</c> or <c>USING ERRCODE</c>.</summary>
    private static readonly HashSet<string> NotTables =
        new(["on", "only", "conflict", "errcode", "select", "lateral", "each", "set", "values", "of"], StringComparer.Ordinal);

    /// <summary>
    /// The tables named after ON, FROM, JOIN, INTO, UPDATE or USING in the raw string literals of
    /// <paramref name="source"/>, in any case, every table of a comma-separated list, without a <c>public</c> qualifier,
    /// with an interpolated name read as <c>{</c>. A name with another qualifier is a column, such as <c>NEW.team_id</c>.
    /// </summary>
    private static List<string> TablesNamedIn(string source)
    {
        var tables = new List<string>();
        foreach (RegexMatch sql in Regex.Matches(source, "\"\"\"(.*?)\"\"\"", RegexOptions.Singleline))
        {
            var text = sql.Groups[1].Value;
            foreach (RegexMatch keyword in TableKeyword.Matches(text))
            {
                RegexMatch item;
                for (var at = keyword.Index + keyword.Length; (item = TableItem.Match(text, at)).Success; at = item.Index + item.Length)
                {
                    var qualifier = item.Groups["qualifier"];
                    var table = item.Groups["name"].Value == "{" ? "{" : item.Groups["table"].Value.ToLowerInvariant();
                    if ((!qualifier.Success || qualifier.Value.Equals("public", StringComparison.OrdinalIgnoreCase)) && !NotTables.Contains(table))
                        tables.Add(table);
                    if (!item.Groups["comma"].Success)
                        break;
                }
            }
        }

        return tables.Distinct().ToList();
    }

    private static List<string> Matching(Regex pattern) =>
        Sources.Where(s => pattern.IsMatch(s.Text)).Select(s => s.File).ToList();

    /// <remarks>
    /// Migration Designer files are skipped: they record each migration's model and run no SQL, and
    /// the model snapshot carries the current defaults.
    /// </remarks>
    private static List<(string File, string Text)> ReadSources()
    {
        var root = RepoTree.Root;
        return RepoTree.EnumerateFiles(Path.Combine(root, "src"), "*.cs")
            .Where(path => !path.EndsWith(".Designer.cs", StringComparison.Ordinal))
            .Select(path => (Path.GetRelativePath(root, path).Replace('\\', '/'), File.ReadAllText(path)))
            .ToList();
    }
}
