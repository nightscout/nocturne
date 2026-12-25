using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary><see cref="DeletedTreatmentsReader"/> on PostgreSQL under the runtime role.</summary>
[Trait("Category", "Integration")]
public class DeletedTreatmentsReaderPostgresTests(DeletedTreatmentsReaderPostgresTests.Database database)
    : IClassFixture<DeletedTreatmentsReaderPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("deleted_treatments");

    private static readonly DateTime Day = new(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TreatmentRecordKind[] Every = Enum.GetValues<TreatmentRecordKind>();

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private Task<IReadOnlyList<DeletedTreatment>> LatestAsync(
        Guid tenant, int limit = 100, params TreatmentRecordKind[] kinds) =>
        new DeletedTreatmentsReader(new SuppliedContextFactory(() => Context(tenant)))
            .GetLatestAsync(kinds.Length > 0 ? kinds : Every, limit);

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"deleted-{tenant:N}", "deleted-treatments-test");
        return tenant;
    }

    private async Task<Guid> StoreAsync<TEntity>(Guid tenant, TEntity row, DateTime? deletedAt, bool byUser = true)
        where TEntity : class, ISoftDeletable
    {
        await using var db = Context(tenant);
        var entry = db.Add(row);
        var id = Guid.CreateVersion7();
        entry.Property("Id").CurrentValue = id;
        entry.Property("TenantId").CurrentValue = tenant;
        row.DeletedAt = deletedAt;
        entry.Property(NocturneDbContext.DeletedByUserProperty).CurrentValue = deletedAt is not null && byUser;
        await db.SaveChangesAsync();
        return id;
    }

    private async Task AuditAsync(
        Guid tenant, string type, Guid id, DateTime at, AuthType auth, string? actor, Guid? subject, Guid? token = null)
    {
        await using var db = Context(tenant);
        db.Add(new MutationAuditLogEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            EntityType = type,
            EntityId = id,
            Action = "delete",
            ActorName = actor,
            ActorSubjectId = subject,
            AuthType = auth.ToString(),
            TokenId = token,
            CreatedAt = at,
        });
        await db.SaveChangesAsync();
    }

    private static StateSpanEntity Span(StateSpanCategory category, string state) =>
        new() { Category = category.ToString(), State = state, StartTimestamp = Day, Source = "test" };

    [Fact]
    public async Task Lists_every_kind_latest_delete_first_with_its_record()
    {
        var tenant = await SeedTenantAsync();
        var bolus = await StoreAsync(tenant, new BolusEntity { Timestamp = Day, Insulin = 4 }, Day.AddHours(1));
        var carbs = await StoreAsync(tenant, new CarbIntakeEntity { Timestamp = Day, Carbs = 45 }, Day.AddHours(9));
        var check = await StoreAsync(tenant, new BGCheckEntity { Timestamp = Day }, Day.AddHours(3));
        var note = await StoreAsync(tenant, new NoteEntity { Timestamp = Day, Text = "walk" }, Day.AddHours(4));
        var device = await StoreAsync(tenant, new DeviceEventEntity { Timestamp = Day, EventType = "SiteChange" }, Day.AddHours(5));
        var injection = await StoreAsync(tenant, new BasalInjectionEntity { Timestamp = Day, Units = 12 }, Day.AddHours(6));
        var temp = await StoreAsync(tenant, new TempBasalEntity { Timestamp = Day, Rate = 0.5, Origin = "Algorithm" }, Day.AddHours(7));
        var span = await StoreAsync(tenant, Span(StateSpanCategory.Override, "Custom"), Day.AddHours(8));
        var target = await StoreAsync(tenant, Span(StateSpanCategory.TemporaryTarget, "Active"), Day.AddHours(2));

        var latest = await LatestAsync(tenant);

        latest.Select(r => (r.Kind, r.Id)).Should().Equal(
            (TreatmentRecordKind.Carbs, carbs), (TreatmentRecordKind.Override, span), (TreatmentRecordKind.TempBasal, temp),
            (TreatmentRecordKind.BasalInjection, injection), (TreatmentRecordKind.DeviceEvent, device),
            (TreatmentRecordKind.Note, note), (TreatmentRecordKind.BgCheck, check),
            (TreatmentRecordKind.TemporaryTarget, target), (TreatmentRecordKind.Bolus, bolus));
        latest[0].Carbs!.Carbs.Should().Be(45);
        latest[0].DeletedAt.Should().Be(Day.AddHours(9));
        latest[1].Span!.State.Should().Be("Custom");
        latest[2].TempBasal!.Rate.Should().Be(0.5);
        latest[3].BasalInjection!.Units.Should().Be(12);
        latest[4].DeviceEvent.Should().NotBeNull();
        latest[5].Note!.Text.Should().Be("walk");
        latest[6].BgCheck.Should().NotBeNull();
        latest[7].Span.Should().NotBeNull();
        latest[8].Bolus!.Insulin.Should().Be(4);
    }

    [Fact]
    public async Task Leaves_out_live_rows_system_deletes_hidden_copies_cancels_and_other_tenants()
    {
        var tenant = await SeedTenantAsync();
        var other = await SeedTenantAsync();
        await StoreAsync(tenant, new BolusEntity { Timestamp = Day, Insulin = 1 }, deletedAt: null);
        await StoreAsync(tenant, new BolusEntity { Timestamp = Day, Insulin = 2 }, Day, byUser: false);
        var copy = await StoreAsync(tenant, new BolusEntity { Timestamp = Day, Insulin = 3 }, Day);
        await using (var db = Context(tenant))
            await db.Database.ExecuteSqlAsync($"UPDATE boluses SET is_duplicate = true WHERE id = {copy}");
        await StoreAsync(tenant, Span(StateSpanCategory.TemporaryTarget, "Cancelled"), Day);
        await StoreAsync(tenant, Span(StateSpanCategory.PumpMode, "Automatic"), Day);
        await StoreAsync(other, new BolusEntity { Timestamp = Day, Insulin = 5 }, Day);

        (await LatestAsync(tenant)).Should().BeEmpty();
    }

    [Fact]
    public async Task The_limit_counts_all_kinds_together_and_a_kind_left_out_is_not_read()
    {
        var tenant = await SeedTenantAsync();
        for (var i = 0; i < 3; i++)
        {
            await StoreAsync(tenant, new BolusEntity { Timestamp = Day, Insulin = i }, Day.AddMinutes(2 * i));
            await StoreAsync(tenant, new NoteEntity { Timestamp = Day, Text = $"{i}" }, Day.AddMinutes((2 * i) + 1));
        }

        var latest = await LatestAsync(tenant, 3);
        latest.Select(r => r.DeletedAt).Should().Equal(Day.AddMinutes(5), Day.AddMinutes(4), Day.AddMinutes(3));

        (await LatestAsync(tenant, 100, TreatmentRecordKind.Note)).Should().HaveCount(3)
            .And.OnlyContain(r => r.Kind == TreatmentRecordKind.Note);
    }

    [Fact]
    public async Task Says_who_deleted_a_record_as_far_as_the_audit_log_tells()
    {
        var tenant = await SeedTenantAsync();
        var subject = Guid.CreateVersion7();
        var grant = Guid.CreateVersion7();
        await using (var db = Context(tenant))
        {
            db.Add(new SubjectEntity { Id = subject, Name = "Owner" });
            await db.SaveChangesAsync();
            db.Add(new OAuthGrantEntity { Id = grant, TenantId = tenant, SubjectId = subject, Label = "Loop phone" });
            await db.SaveChangesAsync();
        }

        async Task<Guid> Deleted(double insulin) =>
            await StoreAsync(tenant, new BolusEntity { Timestamp = Day, Insulin = insulin }, Day);

        var byPerson = await Deleted(1);
        var byApp = await Deleted(2);
        var byRemovedApp = await Deleted(3);
        var unnamed = await Deleted(4);
        var deletedBefore = await Deleted(5);
        var ofAnotherType = await Deleted(6);
        await AuditAsync(tenant, "Bolus", byPerson, Day, AuthType.SessionCookie, "Owner", subject);
        await AuditAsync(tenant, "Bolus", byApp, Day.AddSeconds(1), AuthType.DirectGrant, "Owner", subject, grant);
        await AuditAsync(tenant, "Bolus", byRemovedApp, Day, AuthType.OAuthAccessToken, "Owner", subject, Guid.NewGuid());
        await AuditAsync(tenant, "Bolus", deletedBefore, Day.AddDays(-1), AuthType.SessionCookie, "Owner", subject);
        await AuditAsync(tenant, "Note", ofAnotherType, Day, AuthType.SessionCookie, "Owner", subject);

        var latest = (await LatestAsync(tenant)).ToDictionary(r => r.Id, r => (r.DeletedBy, r.DeletedByName));

        latest[byPerson].Should().Be((TreatmentDeleter.Person, "Owner"));
        latest[byApp].Should().Be((TreatmentDeleter.App, "Loop phone"));
        latest[byRemovedApp].Should().Be((TreatmentDeleter.App, null));
        latest[unnamed].Should().Be((TreatmentDeleter.Unknown, null));
        latest[deletedBefore].Should().Be((TreatmentDeleter.Unknown, null));
        latest[ofAnotherType].Should().Be((TreatmentDeleter.Unknown, null));
    }
}
