using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions.Execution;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Configuration;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// The work <c>migrate</c> does besides the migrations (the share policies and the storage parameters
/// derived from code, and the passes that rewrite rows) has no declaration of its own, and
/// <c>migration-plan</c> sees only migrations. A change to it ships with a migration, declared like any
/// other, so the plan shows it to the operator, and so a version that does not know that migration
/// leaves the new work alone (<c>DatabaseStartup</c>). These pins hold what the work is; changing it
/// fails here until a migration newer than the last pin is named with the new values.
/// </summary>
/// <remarks>
/// A pass is pinned by its source, comments and whitespace aside, and by the condition schema version,
/// which stands for the native engine's rewrite. The share policies are pinned one table at a time: a
/// new table needs no migration, since no older version reads it, so only a change to a pinned table's
/// policy, or its removal, does. The membership reasons reconciler is not pinned: it aligns rows with
/// their reasons by the rules every version shares, and changes no format.
/// <para>
/// The migration a pin names must be new in the pull request that changes the pin. One that already
/// shipped is applied on every instance that ran that release, so its declaration reaches no operator
/// who updates from there. The test sees only that it is newer than the pin before it; review checks
/// that it is new.
/// </para>
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class DataPassPinTests
{
    private const string SharePolicy = "share policy ";
    private const string Removed = "removed";

    /// <summary>
    /// Each change to the pinned work, oldest first: the migration that ships with it, and the pins it
    /// changed. The first entry is where pinning began, and its migration predates the rule. A changed
    /// share policy is a line <c>share policy &lt;table&gt;: &lt;hash&gt;</c>, a dropped table's is
    /// <c>share policy &lt;table&gt;: removed</c>.
    /// </summary>
    private static readonly (string Migration, string Pins)[] History =
    [
        ("20261210105018_AddUISettingsSensorDetectionStepPending", """
            condition schema: 2
            alert condition rewrite: 803cb3aa04b88baf
            credentials at rest: bcd0c429d681623f
            storage parameters: 7df19af30bcf6e19
            """),
        ("20261212052757_CopyMemberUsernamesFromSubjects", """
            member usernames: da5c50d01de49537
            """),
        ("20261212080937_EncryptTheStoredKeyRing", """
            key ring protection: fa7f016e59ba20f2
            """),
        ("20261217182118_ShowMarkedPeriodsToShares", """
            share policy state_spans: 85632e4834800e43
            """),
        ("20261218130250_KeyTheMigrationSourceDigests", """
            migration source digests: caf29af7869823a9
            """),
    ];

    /// <summary>
    /// The share policy of each tenant table when it was first pinned, one line per table in order.
    /// A new table adds its line here and needs no migration; a later change to its policy is a
    /// <see cref="History"/> entry.
    /// </summary>
    private const string SharePoliciesWhenAdded = """
        alert_condition_not_true: f73f7decb3807323
        alert_condition_timers: 4040f2ce6519620e
        alert_custom_sounds: 302494ed57e38569
        alert_deliveries: 68061f43e8512586
        alert_evaluated_readings: b52d3a6d3ef81c50
        alert_excursion_events: 0d26a2a88c9f9941
        alert_excursion_mutes: e83d6d8979232463
        alert_excursion_receipts: 7629fa8d5dfe72d5
        alert_excursions: 4e4ee1537c6ea2a7
        alert_instances: 67f76ba27be99718
        alert_invites: ce7d4453deb519f6
        alert_rule_channels: 08c6f497793c72cf
        alert_rules: b067a188dadb0734
        alert_tracker_state: e9125ea36bddd82e
        app_build_links: e075d8828c3b0fb3
        aps_snapshots: 653dd9d3d3a8467d
        basal_injections: f2cb7c15a692f01a
        basal_schedules: 6480b0b2fdf17c9a
        bg_checks: fb30fa65f0b9a680
        body_weights: 740610d8b3da1fca
        bolus_calculations: 45c4e9690415eb2d
        boluses: a40cb2e881c869ef
        calibrations: 1d53cb563004ad73
        carb_intakes: 7245c392f6dcbc43
        carb_ratio_schedules: 17ef8f618120544d
        client_devices: fd87f7da6735173a
        clock_faces: 20d768bfc48c7756
        coach_mark_states: df4cbdf7944277cd
        compression_low_suggestions: 125fc8da34725ccf
        connector_configurations: 6c72035b79ebfe6b
        connector_food_entries: bd3ae9621307ff72
        data_source_metadata: c3f0f973ee2f8b22
        dedup_reconcile_state: 612cca15d5bd24a2
        device_clock_observations: 13d67443d11d9486
        device_events: e54bc6cd6ed73cb8
        device_status_extras: 9ab655677dd6ad44
        devices: 0591d21509305d13
        discrepancy_analyses: 0e613ff1476496ca
        discrepancy_details: c839543e8502bb44
        dnd_windows: 37a3021c2233a7f5
        exercise_adjustment_settings: 15ccb14a3b8b3d3c
        fluid_intakes: 27c248f1eb883197
        foods: 708577cb71efc241
        goal_events: 5c409dde2f8f5382
        goals: cb9de038495d2732
        google_health_work: 2ba1ae64a059f32e
        heart_rates: bed2de643032af1d
        in_app_notifications: 3cee914ce4a4708b
        lab_hba1c_results: 0a858bca298ef924
        linked_records: 0b2be3cfbaac07d4
        login_codes: e5514bb4f80e9f5c
        member_invites: 29236426c420be75
        membership_requests: d25a20b7b22fb38e
        meter_glucose: 72165671cedae828
        mutation_audit_log: e9c349bb29394ff7
        myfitnesspal_matching_settings: ed9103103fd814a5
        notes: 3585f6b43950cdf3
        notification_bell_mutes: 565778f9d4dcef6a
        oauth_authorization_codes: 4f8070f231e920bb
        oauth_clients: 76fadc23fde03530
        oauth_device_codes: 14906d4eb78be214
        oauth_grants: 2784a62ad63a8145
        oauth_refresh_tokens: 3f371e9603da617b
        patient_devices: fd987dca7a097f1b
        patient_insulins: 76c3a435d9e52098
        patient_records: 0d1843b91bb9f3a1
        profile_activations: d68ab116d749dee8
        pump_snapshots: 1e841e157d5cc463
        read_access_log: 3641495cac463e3a
        recreation_blocks: 4111c899b65461df
        rejected_uploads: 7e284f436176a884
        remote_control_changes: 6fceb48623000531
        remote_control_registrations: 1ac8e44818137b03
        report_specs: 61e7630dd42ce687
        sample_data_timelines: fb6334b9e46f1b11
        sensitivity_schedules: 90bf35b5c76167a7
        sensor_glucose: 2871122d44a31892
        sensor_state_reports: ff1838f928837d34
        settings: f716fbb6a9095f9e
        setup_hub_additions: be668e088afb937f
        setup_hub_items: 52a044da4a0fcbca
        site_placements: 28c90932e3239da8
        sleep_biometric_samples: acd82201f45e6186
        sleep_sessions: 71d2dc6fe3e6f1c3
        sleep_stages: 148392504cac26d8
        state_spans: 16f4d68272a49869
        step_counts: 38ef9c697185a0cf
        system_events: 335613d1437dc2a1
        target_range_schedules: 27d50103172cd0a4
        temp_basals: 540a3613e2a45c81
        tenant_alert_settings: ef3ca5e1c757b8af
        tenant_data_retention_config: 25b36b6c4adc33c0
        therapy_settings: dcf92cf3f42185c8
        timezone_timeline: 629533ed31d5a763
        tracker_definitions: 5f34b5faacdb8871
        tracker_instances: f7854c9f7120bbed
        tracker_notification_thresholds: 3fee5cec6b2e93dc
        tracker_presets: 6ea1520387f58612
        translation_drafts: 975d4957c062c8ee
        treatment_foods: 4c13a4cdbf52603f
        ui_settings: 1330418e244ef595
        uploader_snapshots: c0c3028f849fff0a
        user_food_favorites: 91b67ff23df33119
        wrapped_link_images: 4c70d39b6e249e4a
        wrapped_links: a74e0f71d84c4e98
        """;

    private static readonly IReadOnlyDictionary<string, TypeInfo> Migrations = ReadMigrations();

    [Fact]
    public void ThePinnedWorkIsWhatThePinsSay()
    {
        var (added, changed, removed) = Differences(Pinned(), Current());

        using var scope = new AssertionScope();
        added.Should().BeEmpty(
            "a tenant table was added. Add these lines to SharePoliciesWhenAdded, in order; a new table needs "
            + $"no migration:\n{string.Join("\n", added)}");
        changed.Concat(removed).Should().BeEmpty(
            "the work migrate does besides the migrations changed. Add a migration (`dotnet ef migrations add`, "
            + "empty when the model did not change), declare it [NotOverlapSafe(\"…\")], or [OverlapSafe(\"why "
            + "an older version is unaffected\")], and append its id with these lines to History; see "
            + $"docs/postgres/overlap-safe-migrations.md:\n{string.Join("\n", changed.Concat(removed))}");
    }

    [Fact]
    public void EachPinNamesANewerMigrationThatSaysWhatTheChangeDoes()
    {
        History.Select(h => h.Migration).Should().BeInAscendingOrder(StringComparer.Ordinal)
            .And.OnlyHaveUniqueItems("each change ships with a migration of its own");

        foreach (var (migration, _) in History)
            Migrations.Keys.Should().Contain(migration);

        foreach (var (migration, _) in History.Skip(1))
        {
            var type = Migrations[migration];
            var reason = type.GetCustomAttribute<NotOverlapSafeAttribute>()?.Reason
                ?? type.GetCustomAttribute<OverlapSafeAttribute>()?.Reason;
            reason.Should().NotBeNullOrWhiteSpace(
                $"{migration} ships a change to the work migrate does besides the migrations, so its declaration says what that change does to an older version");
        }
    }

    [Fact]
    public void TheTablesPinnedWhenAddedAreInOrder()
    {
        var tables = Lines(SharePoliciesWhenAdded).Select(line => line.Key).ToList();

        tables.Should().BeInAscendingOrder(StringComparer.Ordinal, "two pull requests that each add a table then change different lines")
            .And.OnlyHaveUniqueItems();
    }

    [Fact]
    public void ANewTableNeedsOnlyItsLine_AndAChangedOrDroppedOneNeedsAMigration()
    {
        Dictionary<string, string> pinned = new()
        {
            ["condition schema"] = "2",
            [$"{SharePolicy}entries"] = "aaaa",
            [$"{SharePolicy}treatments"] = "bbbb",
            [$"{SharePolicy}retired"] = Removed,
        };
        Dictionary<string, string> current = new()
        {
            ["condition schema"] = "2",
            [$"{SharePolicy}entries"] = "aaaa",
            [$"{SharePolicy}treatments"] = "cccc",
            [$"{SharePolicy}bell_mutes"] = "dddd",
        };

        var (added, changed, removed) = Differences(pinned, current);
        added.Should().Equal("bell_mutes: dddd");
        changed.Should().Equal($"{SharePolicy}treatments: cccc");
        removed.Should().BeEmpty("a table pinned as removed stays removed");

        current.Remove($"{SharePolicy}entries");
        Differences(pinned, current).Removed.Should().Equal($"{SharePolicy}entries: {Removed}");
    }

    /// <summary>
    /// What differs between the pins and the work: a table with no pin, which needs a line in
    /// <see cref="SharePoliciesWhenAdded"/>; a changed pin and a dropped table, which need a migration.
    /// </summary>
    private static (List<string> Added, List<string> Changed, List<string> Removed) Differences(
        IReadOnlyDictionary<string, string> pinned, IReadOnlyDictionary<string, string> current)
    {
        var added = current.Keys.Where(key => !pinned.ContainsKey(key))
            .Order(StringComparer.Ordinal)
            .Select(key => key.StartsWith(SharePolicy, StringComparison.Ordinal)
                ? $"{key[SharePolicy.Length..]}: {current[key]}"
                : $"{key}: {current[key]}")
            .ToList();
        var changed = current.Where(entry => pinned.TryGetValue(entry.Key, out var pin) && pin != entry.Value)
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => $"{entry.Key}: {entry.Value}")
            .ToList();
        var removed = pinned.Where(entry => entry.Value != Removed && !current.ContainsKey(entry.Key))
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => $"{entry.Key}: {Removed}")
            .ToList();
        return (added, changed, removed);
    }

    /// <summary>The share policies as first pinned, then each <see cref="History"/> entry over them.</summary>
    private static Dictionary<string, string> Pinned()
    {
        var pinned = Lines(SharePoliciesWhenAdded)
            .ToDictionary(line => SharePolicy + line.Key, line => line.Value, StringComparer.Ordinal);
        foreach (var (_, pins) in History)
            foreach (var (key, value) in Lines(pins))
                pinned[key] = value;
        return pinned;
    }

    private static Dictionary<string, string> Current()
    {
        using var context = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseNpgsql("Host=localhost")
            .Options);

        var current = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["condition schema"] = ConditionSchema.Version.ToString(),
            ["alert condition rewrite"] = SourceHash("src/API/Nocturne.API/Services/Alerts/ConditionSchemaMigration.cs"),
            ["member usernames"] = SourceHash("src/API/Nocturne.API/Services/Auth/MemberUsernameBackfill.cs"),
            ["credentials at rest"] = SourceHash(
                "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/CredentialAtRestInitializationExtensions.cs",
                "src/API/Nocturne.API/Services/Auth/CredentialAtRestStartupTask.cs"),
            ["key ring protection"] = SourceHash(
                "src/Infrastructure/Nocturne.Infrastructure.Data/Security/KeyRingProtection.cs",
                "src/Infrastructure/Nocturne.Infrastructure.Data/Security/KeyRingXmlEncryption.cs"),
            ["migration source digests"] = SourceHash(
                "src/API/Nocturne.API/Services/Migration/MigrationSourceHashRewrite.cs",
                "src/Connectors/Nocturne.Connectors.Core/Utilities/HashUtils.cs"),
            ["storage parameters"] = Hash(string.Join("\n", TenantTableStorageParameters.All.Select(p => $"{p.Name}={p.Ceiling}"))),
        };
        foreach (var table in ShareRlsPolicy.TenantScopedTableNames(context.Model))
            current[SharePolicy + table] = Hash(DatabaseInitializationExtensions.SharePolicySqlFor(table));
        return current;
    }

    private static IEnumerable<(string Key, string Value)> Lines(string pins) =>
        pins.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(": ", 2))
            .Select(parts => (parts[0], parts[1]));

    private static readonly Regex Comment = new(@"//[^\n]*|/\*[\s\S]*?\*/", RegexOptions.Compiled);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    /// <summary>The files' code, with comments and whitespace left out so that rewording a comment needs no migration.</summary>
    private static string SourceHash(params string[] paths) =>
        Hash(string.Concat(paths.Select(path =>
            Whitespace.Replace(Comment.Replace(File.ReadAllText(Path.Combine(RepoTree.Root, path)), string.Empty), string.Empty))));

    private static string Hash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];

    private static IReadOnlyDictionary<string, TypeInfo> ReadMigrations()
    {
        using var context = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseNpgsql(npgsql => npgsql.UseNocturneMigrations())
            .Options);
        return context.GetService<IMigrationsAssembly>().Migrations;
    }
}
