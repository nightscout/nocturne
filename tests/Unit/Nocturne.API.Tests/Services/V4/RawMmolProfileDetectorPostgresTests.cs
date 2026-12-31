using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.V4;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// <see cref="RawMmolProfileDetector"/> on PostgreSQL under the runtime role, over stores written
/// directly. The stores the raw mmol repair leaves run in the API integration project.
/// </summary>
[Trait("Category", "Integration")]
public class RawMmolProfileDetectorPostgresTests(RawMmolProfileDetectorPostgresTests.Database database)
    : IClassFixture<RawMmolProfileDetectorPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("raw_mmol_detector");

    private sealed record Store(Guid TargetId, Guid SensitivityId);

    private static readonly DateTime Uploaded = new(2026, 5, 1, 8, 0, 0, DateTimeKind.Utc);

    private async Task<(INocturneDbContextFactory Factory, Guid Tenant)> TenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"raw-mmol-{tenant:N}", "raw-mmol-detector-test");
        }

        return (TestDbContextFactory.ForOptions(TestContexts.Options(database.AppConnectionString), tenant), tenant);
    }

    private static async Task<Store> SeedAsync(
        INocturneDbContextFactory factory, Guid tenant, string profile, string units, string targets, string isf,
        string? source = null)
    {
        var store = new Store(Guid.CreateVersion7(), Guid.CreateVersion7());
        var legacyId = $"doc:{profile}";
        await using var db = await factory.CreateAsync();
        db.TherapySettings.Add(new TherapySettingsEntity
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, Timestamp = Uploaded, LegacyId = legacyId,
            ProfileName = profile, Units = units, DataSource = source,
        });
        db.TargetRangeSchedules.Add(new TargetRangeScheduleEntity
        {
            Id = store.TargetId, TenantId = tenant, Timestamp = Uploaded, LegacyId = legacyId,
            ProfileName = profile, EntriesJson = targets, DataSource = source,
        });
        db.SensitivitySchedules.Add(new SensitivityScheduleEntity
        {
            Id = store.SensitivityId, TenantId = tenant, Timestamp = Uploaded, LegacyId = legacyId,
            ProfileName = profile, EntriesJson = isf, DataSource = source,
        });
        await db.SaveChangesAsync();
        return store;
    }

    private static Task<Store> MmolStoreAsync(INocturneDbContextFactory factory, Guid tenant) =>
        SeedAsync(factory, tenant, "Mmol", "mmol",
            """[{"Time":"00:00","Low":5.0,"High":7.5},{"Time":"06:00","Low":"x","High":8}]""",
            """[{"Time":"00:00","Value":3.0},{"Value":2.5},"not an entry"]""");

    [Fact]
    public async Task AMmolStoreWithRawValues_ListsItsTargetsAndItsIsf()
    {
        var (factory, tenant) = await TenantAsync();
        var store = await MmolStoreAsync(factory, tenant);

        var listed = await new RawMmolProfileDetector(factory).DetectAsync();

        var target = listed.Should().ContainSingle(i => i.Id == store.TargetId).Subject;
        target.Kind.Should().Be(RawMmolScheduleKind.TargetRange);
        target.Reason.Should().Be(RawMmolReason.TargetInMmolBand);
        target.CanDismiss.Should().BeFalse();
        target.LegacyId.Should().Be("doc:Mmol");
        target.Entries.Select(e => (e.Time, e.Low, e.High))
            .Should().Equal(new (string?, double?, double?)[] { ("00:00", 5.0, 7.5), ("06:00", null, 8.0) });

        var isf = listed.Should().ContainSingle(i => i.Id == store.SensitivityId).Subject;
        isf.Kind.Should().Be(RawMmolScheduleKind.Sensitivity);
        isf.Reason.Should().Be(RawMmolReason.IsfMayBeMmol);
        isf.CanDismiss.Should().BeTrue();
        isf.Entries.Select(e => (e.Time, e.Value))
            .Should().Equal(new (string?, double?)[] { ("00:00", 3.0), (null, 2.5) });
    }

    [Fact]
    public async Task AMgdlStore_IsNotListed()
    {
        var (factory, tenant) = await TenantAsync();
        await SeedAsync(factory, tenant, "Mgdl", "mg/dl",
            """[{"Time":"00:00","Low":90,"High":140}]""", """[{"Time":"00:00","Value":40}]""");

        var listed = await new RawMmolProfileDetector(factory).DetectAsync();

        listed.Should().BeEmpty();
    }

    private const string MmolTargets = """[{"Time":"00:00","Low":6,"High":6}]""";
    private const string MmolIsf = """[{"Time":"00:00","Value":3.5}]""";

    /// <summary>What the Glooko import stored for an account in mmol/L, and a copy a person made of it.</summary>
    [Theory]
    [InlineData(DataSources.GlookoConnector)]
    [InlineData(DataSources.ManualEntry)]
    public async Task MmolValuesOfGlookoLabelledMgdl_AreListedAndCannotBeDismissed(string source)
    {
        var (factory, tenant) = await TenantAsync();
        var store = await SeedAsync(factory, tenant, "Pump", "mg/dL", MmolTargets, MmolIsf, source);
        var detector = new RawMmolProfileDetector(factory);

        var listed = await detector.DetectAsync();

        listed.Select(i => (i.Id, i.CanDismiss)).Should().BeEquivalentTo([(store.TargetId, false), (store.SensitivityId, false)]);
        await detector.DismissIsfAsync(store.SensitivityId);
        (await detector.DetectAsync()).Should().HaveCount(2, "the target proves the unit of the sensitivity");
    }

    [Theory]
    [InlineData("mg/dL", """[{"Time":"00:00","Low":100,"High":100}]""", """[{"Time":"00:00","Value":15}]""", DataSources.GlookoConnector)]
    [InlineData("mg/dL", """[{"Time":"00:00","Low":0,"High":0}]""", """[{"Time":"00:00","Value":15}]""", DataSources.GlookoConnector)]
    [InlineData("mg/dL", "[]", """[{"Time":"00:00","Value":15}]""", DataSources.GlookoConnector)]
    [InlineData("mmol/L", """[{"Time":"00:00","Low":108,"High":108}]""", """[{"Time":"00:00","Value":63}]""", DataSources.GlookoConnector)]
    [InlineData("mg/dL", MmolTargets, MmolIsf, DataSources.NightscoutConnector)]
    [InlineData("mg/dL", MmolTargets, MmolIsf, null)]
    public async Task OtherValuesLabelledMgdl_AreNotListed(string units, string targets, string isf, string? source)
    {
        var (factory, tenant) = await TenantAsync();
        await SeedAsync(factory, tenant, "Pump", units, targets, isf, source);

        (await new RawMmolProfileDetector(factory).DetectAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ARightStoreBesideAWrongOne_IsNotListed()
    {
        var (factory, tenant) = await TenantAsync();
        await SeedAsync(factory, tenant, "Right", "mg/dL",
            """[{"Time":"00:00","Low":100,"High":100}]""", """[{"Time":"00:00","Value":15}]""", DataSources.GlookoConnector);
        var wrong = await SeedAsync(factory, tenant, "Wrong", "mg/dL", MmolTargets, MmolIsf, DataSources.GlookoConnector);

        (await new RawMmolProfileDetector(factory).DetectAsync()).Select(i => i.Id)
            .Should().BeEquivalentTo([wrong.TargetId, wrong.SensitivityId]);
    }

    [Fact]
    public async Task DismissingAnIsf_UnlistsItAndLeavesItsTargets()
    {
        var (factory, tenant) = await TenantAsync();
        var store = await MmolStoreAsync(factory, tenant);
        var detector = new RawMmolProfileDetector(factory);

        (await detector.DismissIsfAsync(store.SensitivityId)).Should().BeTrue();

        var listed = await detector.DetectAsync();
        listed.Should().NotContain(i => i.Id == store.SensitivityId);
        listed.Should().ContainSingle(i => i.Id == store.TargetId);
    }

    [Fact]
    public async Task DismissingAnUnknownIsf_ReturnsFalse()
    {
        var (factory, _) = await TenantAsync();

        (await new RawMmolProfileDetector(factory).DismissIsfAsync(Guid.CreateVersion7())).Should().BeFalse();
    }

    [Fact]
    public async Task DismissingAnIsfWithNoTherapySettings_ReturnsFalse()
    {
        var (factory, tenant) = await TenantAsync();
        var isfId = Guid.CreateVersion7();
        await using (var db = await factory.CreateAsync())
        {
            db.SensitivitySchedules.Add(new SensitivityScheduleEntity
            {
                Id = isfId, TenantId = tenant, Timestamp = Uploaded, LegacyId = "doc:Orphan",
                ProfileName = "Orphan", EntriesJson = """[{"Time":"00:00","Value":3.0}]""",
            });
            await db.SaveChangesAsync();
        }

        (await new RawMmolProfileDetector(factory).DismissIsfAsync(isfId)).Should().BeFalse();
    }
}
