using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Tests.Services.BackgroundServices;

/// <summary>
/// Pins the set of tables <see cref="SoftDeleteCleanupJob"/> purges, and the tables behind the
/// Nightscout v3 collections it never purges (<see cref="V3CollectionTables"/>).
/// </summary>
[Trait("Category", "Unit")]
public class SoftDeleteCleanupTablesTests
{
    private static readonly string[] Purged =
    [
        "basal_injections", "body_weights", "devices", "fluid_intakes", "goals", "heart_rates", "lab_hba1c_results",
        "patient_devices", "patient_insulins", "patient_records", "report_specs", "sensor_state_reports",
        "site_placements", "sleep_sessions", "step_counts", "system_events",
    ];

    private static readonly string[] KeptForV3 =
    [
        "aps_snapshots", "basal_schedules", "bg_checks", "bolus_calculations", "boluses", "calibrations",
        "carb_intakes", "carb_ratio_schedules", "device_events", "device_status_extras", "foods",
        "meter_glucose", "notes", "profile_activations", "pump_snapshots", "sensitivity_schedules",
        "sensor_glucose", "settings", "state_spans", "target_range_schedules", "temp_basals",
        "therapy_settings", "uploader_snapshots",
    ];

    private static NocturneDbContext Context() =>
        new(new DbContextOptionsBuilder<NocturneDbContext>().UseSqlite("DataSource=:memory:").Options);

    [Fact]
    public void SoftDeletableTables_AreEveryTenantScopedSoftDeletableTableOutsideTheV3Collections()
    {
        using var context = Context();

        SoftDeleteCleanupJob.SoftDeletableTables(context.Model).Select(t => t.Table).Should().Equal(Purged);
    }

    [Fact]
    public void SoftDeletableTables_KeepSystemDeletesOfEveryPatientRecordTable()
    {
        using var context = Context();

        SoftDeleteCleanupJob.SoftDeletableTables(context.Model).Where(t => !t.UserDeletesOnly).Select(t => t.Table)
            .Should().Equal("goals", "report_specs");
    }

    [Fact]
    public void V3CollectionTables_AreTheTablesBehindTheV3Collections()
    {
        using var context = Context();

        V3CollectionTables.TableNames(context.Model).Order(StringComparer.Ordinal).Should().Equal(KeptForV3);
    }

    [Fact]
    public void SoftDeletableTables_NamesEachTablesEntity()
    {
        using var context = Context();

        SoftDeleteCleanupJob.SoftDeletableTables(context.Model)
            .Should().OnlyContain(t => t.Entity.GetTableName() == t.Table);
    }
}
