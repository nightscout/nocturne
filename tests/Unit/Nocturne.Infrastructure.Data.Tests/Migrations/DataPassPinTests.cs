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
        ("20261222234658_ReadShareSettingsOncePerQuery", """
            share policy alert_condition_not_true: 9e10e94fe74be5ea
            share policy alert_condition_timers: ea9b5c6540737e49
            share policy alert_custom_sounds: 5d3bffc4a16bb615
            share policy alert_deliveries: 05ae0ac81d2dd6a9
            share policy alert_evaluated_readings: a9917130fc6c82fa
            share policy alert_excursion_events: f1474b702f425644
            share policy alert_excursion_mutes: fed2c69722486be7
            share policy alert_excursion_receipts: 69c583184e75f9ab
            share policy alert_excursions: d6359c51ec88d743
            share policy alert_instances: b547938955153768
            share policy alert_invites: 9a7661308e2b3f26
            share policy alert_rule_channels: dd54ad32b291d41c
            share policy alert_rules: c07b4d43096b9f94
            share policy alert_tracker_state: 726f7fc8a55cb5ca
            share policy app_build_links: bca45ed0cae23d1a
            share policy aps_snapshots: cdf04f967db7f8c7
            share policy basal_injections: f8dd8e0285ed8bbc
            share policy basal_schedules: 1eba4583cfbae254
            share policy bg_checks: 811df05c738a3faf
            share policy body_weights: 4840b17e828906d0
            share policy bolus_calculations: a985bfd58c608ac2
            share policy boluses: b8848074ddba5ab1
            share policy calibrations: 723aad0f83c7d977
            share policy carb_intakes: 7c50a66942fd4e8b
            share policy carb_ratio_schedules: 78e1c3e29d18c10a
            share policy client_devices: 32860435259cef34
            share policy clock_faces: 5726ccebe5f63eae
            share policy coach_mark_states: bf94beb0e71272e8
            share policy compression_low_suggestions: fbfca76f6e63e040
            share policy connector_configurations: fc800b84a4f25c28
            share policy connector_food_entries: 7905bd01aa54459b
            share policy data_source_metadata: 37eb8aaae3a468ce
            share policy dedup_reconcile_state: 1e78eb1787294f63
            share policy device_clock_observations: 4bf7e04fcec1712a
            share policy device_events: d595ed1375bf8faf
            share policy device_status_extras: 96f928a301608b1b
            share policy devices: f2a9852f1348f194
            share policy discrepancy_analyses: bb308bfda56322ed
            share policy discrepancy_details: acca8e156032fb2a
            share policy dnd_windows: d697200b7646a906
            share policy exercise_adjustment_settings: da6fb229af292672
            share policy fluid_intakes: 808331cf655e24b2
            share policy foods: 2a1143b40d5f8e0b
            share policy goal_events: 449412c08f012c15
            share policy goals: 0a0aaa13ff3880a9
            share policy google_health_work: c58cbcee5ec69756
            share policy heart_rates: 254fff521a763382
            share policy in_app_notifications: 5dc7cac8664358ce
            share policy lab_hba1c_results: cb6e8d3e089c2355
            share policy linked_records: a11c156241c49664
            share policy login_codes: 555822a7225a4957
            share policy member_invites: 9d7e5c3192b4e3a6
            share policy membership_requests: 1830a8cf117f7929
            share policy meter_glucose: 486781232abe3349
            share policy mutation_audit_log: 2622b668011ebea1
            share policy myfitnesspal_matching_settings: 3b1d4d4a15cfba29
            share policy notes: b7370acb114f4ea0
            share policy notification_bell_mutes: 9ba8f696aee17a0d
            share policy oauth_authorization_codes: f052732e10e7d1ef
            share policy oauth_clients: 17418852f0351d35
            share policy oauth_device_codes: 729efda79c253813
            share policy oauth_grants: 9c106245bcf52e6f
            share policy oauth_refresh_tokens: be56e9cc677bd7b9
            share policy patient_devices: 1fc27b0ea295eb9f
            share policy patient_insulins: 4b823e33f52d2eb7
            share policy patient_records: ddec3f21e6fe257d
            share policy profile_activations: 057adf818ec3053a
            share policy pump_snapshots: 9524fe39df9b9afd
            share policy read_access_log: 417cfff2bac730c8
            share policy recreation_blocks: 34e5f535853c5f42
            share policy rejected_uploads: 3ff64f15ef90f5ae
            share policy remote_control_changes: fe064d5c11d803aa
            share policy remote_control_registrations: 0007aef43bd14e26
            share policy report_specs: 7e636f6c4ecee7bc
            share policy sample_data_timelines: a90264ddd773fe2f
            share policy sensitivity_schedules: 15a6fe8edfcdc561
            share policy sensor_glucose: a9123a07a37c86d7
            share policy sensor_state_reports: ec342115af896c66
            share policy settings: 65d96d4390d50029
            share policy setup_hub_additions: 7750c141da686bb9
            share policy setup_hub_items: 745e9eb5ca3f2e93
            share policy site_placements: 278e421a30835aeb
            share policy sleep_biometric_samples: e1a5ce88f5737b50
            share policy sleep_sessions: 5f52d879e192d088
            share policy sleep_stages: c92c1526df6a551d
            share policy state_spans: bd98efd4b7741392
            share policy step_counts: 887b7cb5473ade82
            share policy system_events: 3bec15ec2d9ce687
            share policy target_range_schedules: 4f16c2eecfd1f522
            share policy temp_basals: e16223de6d9341a3
            share policy tenant_alert_settings: cf5d424a35a5a4d9
            share policy tenant_data_retention_config: c03544a067223170
            share policy therapy_settings: 10e0a10a243e9505
            share policy timezone_timeline: 00fe61f1f0004fe8
            share policy tracker_definitions: 7585dc4487e38255
            share policy tracker_instances: bed00d3cd27b32fa
            share policy tracker_notification_thresholds: cdfc3f92ce077da9
            share policy tracker_presets: fa288a22efb4d039
            share policy translation_drafts: 32a0086649a124c8
            share policy treatment_foods: 39347eb66b9acb21
            share policy ui_settings: 407abc5d5e7d1db4
            share policy uploader_snapshots: 680f46dbfd7d6d30
            share policy user_food_favorites: c2d029f8640d1d2a
            share policy wrapped_link_images: b08354ecc6279a27
            share policy wrapped_links: 57f15bdbf8fa9409
            """),
        ("20261223031831_DropAppBuildLinks", """
            share policy app_build_links: removed
            """),
        ("20261224080000_StopMappingDiscrepancyTables", """
            share policy discrepancy_analyses: removed
            share policy discrepancy_details: removed
            """),
        ("20261229032435_KeyTheMigrationSourceDigests", """
            migration source digests: 081c0126c0b60182
            """),
    ];

    /// <summary>
    /// The share policy of each tenant table when it was first pinned, one line per table in order.
    /// A new table adds its line here and needs no migration; a later change to its policy is a
    /// <see cref="History"/> entry.
    /// </summary>
    private const string SharePoliciesWhenAdded = """
        aid_configurations: a8bc6fb1702f9920
        alert_condition_not_true: f73f7decb3807323
        alert_condition_timers: 4040f2ce6519620e
        alert_custom_sounds: 302494ed57e38569
        alert_deliveries: 68061f43e8512586
        alert_evaluated_readings: b52d3a6d3ef81c50
        alert_excursion_events: 0d26a2a88c9f9941
        alert_excursion_mutes: e83d6d8979232463
        alert_excursion_receipts: 7629fa8d5dfe72d5
        alert_excursions: 4e4ee1537c6ea2a7
        alert_hold_backs: 0c853133cc55c05e
        alert_instances: 67f76ba27be99718
        alert_invites: ce7d4453deb519f6
        alert_rule_channels: 08c6f497793c72cf
        alert_rules: b067a188dadb0734
        alert_tracker_state: e9125ea36bddd82e
        app_build_links: e075d8828c3b0fb3
        app_push_tokens: b3be5d74697d7955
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
        connector_unread_records: 42e24d38ee59621c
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
        external_notice_mutes: a8f45a4dc37f9bc5
        fluid_intakes: 27c248f1eb883197
        foods: 708577cb71efc241
        glucose_processing_settings: fe9db2382ec17ac9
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
        relay_notice_deliveries: 34f13ff12d5a77f5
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
        site_rotation_settings: 6400ceec0ebfe3ac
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
            + $"OverlapSafeAttribute:\n{string.Join("\n", changed.Concat(removed))}");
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
