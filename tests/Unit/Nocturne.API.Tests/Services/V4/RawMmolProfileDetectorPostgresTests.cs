using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Profiles;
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
        string? source = null, string document = "doc", DateTime? at = null)
    {
        var store = new Store(Guid.CreateVersion7(), Guid.CreateVersion7());
        var legacyId = $"{document}:{profile}";
        var timestamp = at ?? Uploaded;
        await using var db = await factory.CreateAsync();
        db.TherapySettings.Add(new TherapySettingsEntity
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, Timestamp = timestamp, LegacyId = legacyId,
            ProfileName = profile, Units = units, DataSource = source,
        });
        db.TargetRangeSchedules.Add(new TargetRangeScheduleEntity
        {
            Id = store.TargetId, TenantId = tenant, Timestamp = timestamp, LegacyId = legacyId,
            ProfileName = profile, EntriesJson = targets, DataSource = source,
        });
        db.SensitivitySchedules.Add(new SensitivityScheduleEntity
        {
            Id = store.SensitivityId, TenantId = tenant, Timestamp = timestamp, LegacyId = legacyId,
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

    private static async Task CorrectAsync<TEntity>(INocturneDbContextFactory factory, Guid id, Action<TEntity> correct)
        where TEntity : class
    {
        await using var db = await factory.CreateAsync();
        var row = (await db.FindAsync<TEntity>(id))!;
        correct(row);
        db.Entry(row).Property("AdditionalPropertiesJson").CurrentValue = $$"""{"{{ProfileOrigins.CorrectedHereKey}}":true}""";
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task ASensitivity_StaysListedAfterItsTargetIsCorrected_UntilItIsCorrectedToo()
    {
        var (factory, tenant) = await TenantAsync();
        var store = await SeedAsync(factory, tenant, "Pump", "mg/dL", MmolTargets, MmolIsf, DataSources.GlookoConnector);
        var detector = new RawMmolProfileDetector(factory);

        await CorrectAsync<TargetRangeScheduleEntity>(
            factory, store.TargetId, row => row.EntriesJson = """[{"Time":"00:00","Low":108,"High":108}]""");

        (await detector.DetectAsync()).Select(i => (i.Id, i.CanDismiss)).Should().Equal((store.SensitivityId, true));

        await CorrectAsync<SensitivityScheduleEntity>(
            factory, store.SensitivityId, row => row.EntriesJson = """[{"Time":"00:00","Value":14}]""");

        (await detector.DetectAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ASensitivityThatAnEditOfACopyCarriedOn_IsListed_AndCanBeDismissed()
    {
        var (factory, tenant) = await TenantAsync();
        var old = await SeedAsync(factory, tenant, "Copy", "mg/dL", MmolTargets, MmolIsf, DataSources.ManualEntry);
        var edited = await SeedAsync(
            factory, tenant, "Copy", "mg/dL", """[{"Time":"00:00","Low":108,"High":108}]""", MmolIsf, DataSources.ManualEntry,
            "edited", Uploaded.AddDays(1));
        await SeedAsync(
            factory, tenant, "Other", "mg/dL", """[{"Time":"00:00","Low":108,"High":108}]""", MmolIsf, DataSources.ManualEntry, "other");
        var detector = new RawMmolProfileDetector(factory);

        (await detector.DetectAsync()).Select(i => (i.Id, i.CanDismiss)).Should().Equal(
            (edited.SensitivityId, true), (old.TargetId, false), (old.SensitivityId, false));

        await detector.DismissIsfAsync(edited.SensitivityId);
        (await detector.DetectAsync()).Select(i => i.Id).Should().Equal(old.TargetId, old.SensitivityId);
    }

    /// <summary>An app that writes the records one by one can store a sensitivity with no source beside such a target.</summary>
    [Fact]
    public async Task ASensitivityWithNoSourceBesideAMislabelledTarget_DoesNotStopTheList()
    {
        var (factory, tenant) = await TenantAsync();
        var store = await SeedAsync(factory, tenant, "Mixed", "mmol", MmolTargets, MmolIsf, DataSources.ManualEntry);
        await using (var db = await factory.CreateAsync())
        {
            (await db.SensitivitySchedules.SingleAsync(s => s.Id == store.SensitivityId)).DataSource = null;
            await db.SaveChangesAsync();
        }

        (await new RawMmolProfileDetector(factory).DetectAsync()).Select(i => (i.Id, i.CanDismiss, i.CorrectedBySync))
            .Should().Equal((store.TargetId, false, false), (store.SensitivityId, true, false));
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
