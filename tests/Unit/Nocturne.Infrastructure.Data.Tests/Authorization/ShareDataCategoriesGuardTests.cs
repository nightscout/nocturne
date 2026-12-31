using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Security;

namespace Nocturne.Infrastructure.Data.Tests.Authorization;

/// <summary>
/// Forces every tenant-scoped table to be classified for public-share visibility and for the
/// member 24-hour clamp. A new <see cref="ITenantScoped"/> entity fails the build until its table is
/// put in <see cref="ShareDataCategories.GovernedTables"/> (shareable), given a clamp in
/// <see cref="ShareDataCategories"/> (hidden, clamped), or listed in <see cref="UnclampedHiddenTables"/>
/// (hidden, deliberately unclamped), so a PHI table can never reach a share, or a history-limited
/// member, by being forgotten.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ShareDataCategoriesGuardTests
{
    /// <summary>
    /// Tenant-scoped tables hidden from public shares whose rows a history-clamped member reads in
    /// full. None is governed by a publicly-shareable read scope.
    /// </summary>
    private static readonly IReadOnlySet<string> UnclampedHiddenTables = new HashSet<string>(StringComparer.Ordinal)
    {
        // Configuration that applies to all of history rather than to rows of it: therapy and
        // profile schedules, alert and tracker setup, devices and connector settings.
        "alert_condition_not_true", "alert_condition_timers", "alert_custom_sounds", "alert_rule_channels", "alert_tracker_state",
        "basal_schedules", "carb_ratio_schedules", "client_devices", "clock_faces", "coach_mark_states", "app_push_tokens",
        "connector_configurations", "data_source_metadata", "devices", "external_notice_mutes", "notification_bell_mutes", "patient_devices",
        "patient_insulins", "patient_records", "sensitivity_schedules", "settings", "target_range_schedules",
        "tenant_alert_settings", "tenant_data_retention_config", "therapy_settings", "timezone_timeline",
        "tracker_definitions", "tracker_notification_thresholds", "tracker_presets", "translation_drafts",
        "user_food_favorites", "ui_settings", "myfitnesspal_matching_settings", "glucose_processing_settings",

        // The uploader's push token and remote-command settings: a description of the device, which the profile
        // document serves whole, no readings.
        "remote_control_registrations",

        // Which fallback channels were told that Nocturne Relay stopped: no readings, and a clamped reader that
        // missed an old outage would tell nobody that it is over.
        "relay_notice_deliveries",

        // When those registrations last changed: a timestamp, no readings.
        "remote_control_changes",

        // Where the sample-data simulation stands, which the live feed reads to continue it.
        "sample_data_timelines",

        // Saved custom report specs: a definition that names datasets and ranges, no readings.
        "report_specs",

        // Which temporary target and override presets Loop Analysis counts as exercise: a definition
        // over all of history, no readings.
        "exercise_adjustment_settings",

        // Which kinds of site a tenant records and how long a zone rests: no readings.
        "site_rotation_settings",

        // Goals and their records: a fact, a value and who agreed to it, no readings. A history-clamped member reads
        // the goal without its progress, and without its reached entries (GoalViews.Of), so the goal stays theirs to see.
        "goals", "goal_events",

        // Access control and audit, read under their own permissions.
        "alert_invites", "login_codes", "member_invites", "membership_requests", "mutation_audit_log",
        "oauth_authorization_codes", "oauth_clients", "oauth_device_codes", "oauth_grants", "oauth_refresh_tokens",
        "read_access_log",

        // Internal bookkeeping. The evaluated reading's key is the newest reading's, which the
        // evaluation that wrote it read in full, so it is not history.
        "alert_evaluated_readings", "dedup_reconcile_state", "google_health_work",

        // Which records a connector could not read: their keys and times and the names of basal programs, no doses
        // or readings. The sync that ends a note runs
        // as the tenant, and connector status shows every reader of it the same.
        "connector_unread_records",

        // The identities an erased record leaves to stop its re-creation: keys and provenance, no readings.
        "recreation_blocks",

        // The owner's onboarding state.
        "setup_hub_additions", "setup_hub_items",

        // Dedup links. Linking runs in the writer's own context, so clamped, a history-limited member's
        // upload of older data would miss its group and start a duplicate one. A row holds only link
        // metadata (record type, source, time), no values.
        "linked_records",

        // Owner/tenant.settings-only endpoint; history-clamped callers are refused.
        "rejected_uploads",
    };

    private static readonly Lazy<IReadOnlySet<string>> TenantScopedTables = new(() =>
    {
        using var context = OfflineDbContext.Create();
        return ShareRlsPolicy.TenantScopedTableNames(context.Model).ToHashSet(StringComparer.Ordinal);
    });

    private static bool IsClampedHidden(string table) => ShareDataCategories.ClampedHiddenTables.Contains(table);

    [Fact]
    public void EveryTenantScopedTable_IsClassifiedShareableClampedOrUnclamped()
    {
        var unclassified = TenantScopedTables.Value
            .Where(t => ShareDataCategories.GoverningScopeFor(t) is null
                && !IsClampedHidden(t)
                && !UnclampedHiddenTables.Contains(t))
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToList();

        unclassified.Should().BeEmpty(
            "every ITenantScoped table must be shareable (ShareDataCategories.GovernedTables), hidden and "
            + "clamped for history-limited members (HiddenRecencyColumns, HiddenSpanEndColumns, "
            + "HiddenParentRecency), or hidden and deliberately unclamped (UnclampedHiddenTables)");
    }

    [Fact]
    public void GovernedTables_OnlyReferenceRealTenantScopedTables()
    {
        var real = TenantScopedTables.Value;

        ShareDataCategories.GovernedTables.Values.SelectMany(t => t)
            .Where(t => !real.Contains(t))
            .Should().BeEmpty("GovernedTables must not reference a non-ITenantScoped table");
    }

    [Fact]
    public void PartlySharedTables_OnlyReferenceRealTenantScopedTables()
    {
        var real = TenantScopedTables.Value;

        ShareDataCategories.PartlySharedTables.Keys
            .Where(t => !real.Contains(t))
            .Should().BeEmpty("a table a share reads part of must not be a stale, non-ITenantScoped one");
    }

    [Fact]
    public void EveryPartlySharedTable_IsHiddenFromAShareByTheDataOverview()
    {
        using var context = OfflineDbContext.Create();
        var hidden = V4RecordTables.All
            .Where(t => t.PartlyShared)
            .Select(t => context.Model.FindEntityType(t.Entity)?.GetTableName())
            .ToHashSet(StringComparer.Ordinal);

        ShareDataCategories.PartlySharedTables.Keys
            .Where(t => !hidden.Contains(t))
            .Should().BeEmpty("a table a share reads part of must be one the overview and last change tell it nothing of");
    }

    [Fact]
    public void ClampedHiddenTables_AreAllStillTenantScoped()
    {
        var real = TenantScopedTables.Value;

        ShareDataCategories.ClampedHiddenTables
            .Where(t => !real.Contains(t))
            .Should().BeEmpty("a clamp must not name a stale, non-ITenantScoped table");
    }

    [Fact]
    public void UnclampedHiddenTables_AreNotAlsoClamped()
    {
        UnclampedHiddenTables.Where(IsClampedHidden)
            .Should().BeEmpty("a clamped table listed as unclamped would mislead whoever reads the list");
    }

    [Fact]
    public void UnclampedHiddenTables_AreAllStillTenantScopedAndUngoverned()
    {
        var real = TenantScopedTables.Value;

        UnclampedHiddenTables.Where(t => !real.Contains(t) || ShareDataCategories.GoverningScopeFor(t) is not null)
            .Should().BeEmpty("UnclampedHiddenTables must list only hidden, ITenantScoped tables");
    }
}
