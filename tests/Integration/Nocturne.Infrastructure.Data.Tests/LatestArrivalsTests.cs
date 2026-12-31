using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>The last stored records of one source, against real Postgres: whose they are, their order and who may read them.</summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class LatestArrivalsTests(RlsCompletenessFixture fx)
{
    private const string Rig = "loop://iPhone";
    private const int Limit = 20;

    private static readonly ReadableRecords Everything = new(
        V4RecordTables.Arrivals.Select(t => t.Model).ToHashSet(), Enum.GetNames<StateSpanCategory>());

    private readonly DateTime _now = DateTime.UtcNow;

    [Fact]
    public async Task The_last_stored_record_is_first_however_old_its_own_time_is()
    {
        await using var site = await SiteAsync();
        var late = Glucose(null, null, Rig, _now.AddHours(-9));
        var onTime = Glucose(null, null, Rig, _now.AddMinutes(-20));
        var wrongYear = Glucose(null, null, Rig, _now.AddYears(-3));
        await site.StoreAsync((onTime, _now.AddMinutes(-19)), (late, _now.AddMinutes(-2)), (wrongYear, _now.AddMinutes(-1)));

        var records = await site.ReadOneTypeAsync(new RecordOrigin.Handle(Rig));

        records.Select(r => r.Id).Should().Equal(wrongYear.Id, late.Id, onTime.Id);
        records[1].EventTime.Should().BeCloseTo(late.Timestamp, TimeSpan.FromMilliseconds(1));
        records[1].ArrivedAt.Should().BeCloseTo(_now.AddMinutes(-2), TimeSpan.FromMilliseconds(1));
        records[1].Record.Should().BeOfType<SensorGlucose>().Which.Mgdl.Should().Be(100);
    }

    [Fact]
    public async Task Of_a_batch_stored_at_once_the_newest_records_are_the_last()
    {
        await using var site = await SiteAsync();
        var batch = Enumerable.Range(0, Limit + 10).Select(i => Glucose(null, null, Rig, _now.AddMinutes(-5 * i))).ToList();
        var weights = Enumerable.Range(0, Limit + 10).Select(i =>
            new BodyWeightEntity { Id = Guid.CreateVersion7(), Mills = _now.AddDays(-i).ToMills(), WeightKg = 70, Device = Rig }).ToList();
        await site.StoreAsync([.. batch.Select(g => ((object)g, _now)), .. weights.Select(w => ((object)w, _now))]);

        var types = await site.ReadAsync(new RecordOrigin.Handle(Rig));

        types.Single(t => t.Model == typeof(SensorGlucose)).Records.Select(r => r.Id)
            .Should().Equal(batch.Take(Limit).Select(g => g.Id));
        types.Single(t => t.Model == typeof(BodyWeight)).Records.Select(r => r.Id)
            .Should().Equal(weights.Take(Limit).Select(w => w.Id));
    }

    [Fact]
    public async Task Each_type_has_its_own_limit_so_a_rare_bolus_stays_in_view()
    {
        await using var site = await SiteAsync();
        var bolus = new BolusEntity { Id = Guid.CreateVersion7(), Timestamp = _now.AddDays(-9), Insulin = 1, Device = Rig };
        await site.StoreAsync(
        [
            (bolus, _now.AddDays(-9)),
            .. Enumerable.Range(0, Limit + 5).Select(i =>
                ((object)Glucose(null, null, Rig, _now.AddMinutes(-5 * i)), _now.AddMinutes(-5 * i))),
        ]);

        var types = await site.ReadAsync(new RecordOrigin.Handle(Rig));

        types.Single(t => t.Model == typeof(SensorGlucose)).Records.Should().HaveCount(Limit);
        types.Single(t => t.Model == typeof(Bolus)).Records.Should().ContainSingle().Which.Id.Should().Be(bolus.Id);
        types.Should().HaveCount(2, "a type with no record is left out");
    }

    [Fact]
    public async Task A_record_belongs_to_the_source_the_connections_list_counts_it_under()
    {
        await using var site = await SiteAsync();
        var token = await site.GrantAsync(OAuthGrantTypes.Direct);
        var app = await site.GrantAsync(OAuthGrantTypes.App);
        var guest = await site.GrantAsync(OAuthGrantTypes.Guest);
        var byToken = Glucose(token, null, Rig, _now.AddMinutes(-1));
        var byApp = Glucose(app, null, Rig, _now.AddMinutes(-2));
        var byGuest = Glucose(guest, null, Rig, _now.AddMinutes(-3));
        var byNobody = Glucose(null, null, Rig, _now.AddMinutes(-4));
        var byAnErasedGrant = Glucose(Guid.NewGuid(), null, Rig, _now.AddMinutes(-5));
        var ofAConnector = Glucose(null, "dexcom-connector", Rig, _now.AddMinutes(-6));
        await site.StoreAsync([.. new[] { byToken, byApp, byGuest, byNobody, byAnErasedGrant, ofAConnector }.Select(g => ((object)g, g.Timestamp))]);

        async Task<IEnumerable<Guid>> OfAsync(RecordOrigin origin) => (await site.ReadOneTypeAsync(origin)).Select(r => r.Id);

        (await OfAsync(new RecordOrigin.Credentials([token]))).Should().Equal(byToken.Id);
        (await OfAsync(new RecordOrigin.Credentials([token, app]))).Should().Equal(byToken.Id, byApp.Id);
        (await OfAsync(new RecordOrigin.Handle(Rig))).Should().Equal(byGuest.Id, byNobody.Id, byAnErasedGrant.Id);
        (await OfAsync(new RecordOrigin.Handle("dexcom-connector"))).Should().Equal(ofAConnector.Id);
    }

    [Fact]
    public async Task A_record_the_app_does_not_show_is_listed_with_the_reason()
    {
        await using var site = await SiteAsync();
        var shown = Glucose(null, null, Rig, _now.AddMinutes(-3));
        var copy = Glucose(null, null, Rig, _now.AddMinutes(-2));
        var otherStream = Glucose(null, null, Rig, _now.AddMinutes(-1));
        var deleted = Glucose(null, null, Rig, _now);
        await site.StoreAsync([.. new[] { shown, copy, otherStream, deleted }.Select(g => ((object)g, g.Timestamp))]);
        await site.RunAsync(db => db.Database.ExecuteSqlAsync($"UPDATE sensor_glucose SET is_duplicate = true WHERE id = {copy.Id}"));
        await site.RunAsync(db => db.Database.ExecuteSqlAsync($"UPDATE sensor_glucose SET is_secondary_stream = true WHERE id = {otherStream.Id}"));
        await site.RunAsync(db => db.Database.ExecuteSqlAsync($"UPDATE sensor_glucose SET deleted_at = now() WHERE id = {deleted.Id}"));

        var records = await site.ReadOneTypeAsync(new RecordOrigin.Handle(Rig));

        records.Select(r => (r.Id, r.HiddenBy)).Should().Equal(
            (otherStream.Id, RecordHiddenReason.OtherStreamUsed), (copy.Id, RecordHiddenReason.CopyOfAnother), (shown.Id, null));
    }

    [Fact]
    public async Task A_record_stored_before_the_window_is_not_listed_though_it_changed_since()
    {
        await using var site = await SiteAsync();
        var old = Glucose(null, null, Rig, _now.AddDays(-40));
        await site.StoreAsync((old, _now.AddDays(-40)));
        await site.RunAsync(db => db.Database.ExecuteSqlAsync($"UPDATE sensor_glucose SET sys_updated_at = now() WHERE id = {old.Id}"));

        (await site.ReadAsync(new RecordOrigin.Handle(Rig))).Should().BeEmpty();
    }

    [Fact]
    public async Task Only_the_types_and_span_categories_the_reader_may_see_are_read()
    {
        await using var site = await SiteAsync();
        await site.StoreAsync(
            (Glucose(null, null, Rig, _now), _now), (Span("Exercise", _now), _now), (Span("PumpMode", _now), _now));

        var types = await site.ReadAsync(
            new RecordOrigin.Handle(Rig), new ReadableRecords(new HashSet<Type> { typeof(StateSpan) }, ["PumpMode"]));

        types.Should().ContainSingle().Which.Records.Should().ContainSingle()
            .Which.Record.Should().BeOfType<StateSpan>().Which.Category.Should().Be(StateSpanCategory.PumpMode);
    }

    [Fact]
    public async Task A_member_limited_to_24_hours_reads_no_older_record_and_no_withheld_writer()
    {
        await using var site = await SiteAsync();
        var recent = Glucose(null, null, Rig, _now.AddHours(-2));
        var reopened = Span("PumpMode", _now.AddDays(-4));
        reopened.ReopenedIntoWindow = true;
        await site.StoreAsync((recent, _now), (Glucose(null, null, Rig, _now.AddHours(-30)), _now), (reopened, _now));

        (await site.ReadAsync(new RecordOrigin.Handle(Rig))).Sum(t => t.Records.Count).Should().Be(3);

        site.Clamp();
        (await site.ReadAsync(new RecordOrigin.Handle(Rig))).Should().ContainSingle()
            .Which.Records.Should().ContainSingle().Which.Id.Should().Be(recent.Id);
    }

    [Fact]
    public async Task A_member_limited_to_24_hours_reads_no_withheld_writer_of_a_profile_switch()
    {
        await using var site = await SiteAsync();
        var reopened = new ProfileActivationEntity
        {
            Id = Guid.CreateVersion7(), Timestamp = _now.AddDays(-4), DataSource = "app", Device = Rig, ReopenedIntoWindow = true,
            Phase = "Active", Origin = "User", BaseProfileName = "Default",
        };
        await site.StoreAsync((reopened, _now));

        (await site.ReadOneTypeAsync(new RecordOrigin.Handle("app"))).Should().ContainSingle();

        site.Clamp();
        (await site.ReadAsync(new RecordOrigin.Handle("app"))).Should().BeEmpty();
        (await site.ReadAsync(new RecordOrigin.Handle(Rig))).Should().BeEmpty("the device alone would name the withheld switch");
    }

    [Fact]
    public async Task A_status_without_a_snapshot_is_a_record_and_a_part_of_another_status_is_not()
    {
        await using var site = await SiteAsync();
        var alone = new DeviceStatusExtrasEntity
        {
            Id = Guid.CreateVersion7(), CorrelationId = Guid.NewGuid(), Timestamp = _now, Device = Rig, ExtrasJson = """{"cgm":1}""",
        };
        var part = new DeviceStatusExtrasEntity
        {
            Id = Guid.CreateVersion7(), CorrelationId = Guid.NewGuid(), Timestamp = _now, Device = Rig,
        };
        var pump = new PumpSnapshotEntity
        {
            Id = Guid.CreateVersion7(), CorrelationId = part.CorrelationId, Timestamp = _now, Device = Rig,
        };
        await site.StoreAsync((alone, _now), (part, _now), (pump, _now));

        var types = await site.ReadAsync(new RecordOrigin.Handle(Rig));

        types.Select(t => t.Model).Should().BeEquivalentTo([typeof(PumpSnapshot), typeof(DeviceStatusExtras)]);
        types.Single(t => t.Model == typeof(DeviceStatusExtras)).Records.Should().ContainSingle().Which.Id.Should().Be(alone.Id);
    }

    [Fact]
    public async Task Another_site_is_never_read()
    {
        await using var other = await SiteAsync();
        await other.StoreAsync((Glucose(null, null, Rig, _now), _now));
        await using var site = await SiteAsync();

        (await site.ReadAsync(new RecordOrigin.Handle(Rig))).Should().BeEmpty();
    }

    [Fact]
    public async Task Body_weights_are_timed_by_their_milliseconds()
    {
        await using var site = await SiteAsync();
        var mills = _now.AddHours(-3).ToMills();
        await site.StoreAsync((new BodyWeightEntity { Id = Guid.CreateVersion7(), Mills = mills, WeightKg = 70, Device = Rig }, _now));

        (await site.ReadOneTypeAsync(new RecordOrigin.Handle(Rig))).Should().ContainSingle()
            .Which.EventTime.ToMills().Should().Be(mills);
    }

    [Fact]
    public void Every_table_has_an_index_that_bounds_the_read_to_the_window()
    {
        using var scope = TenantReaderData.BuildProvider(fx.AppConnectionString).CreateScope();
        using var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<NocturneDbContext>>().CreateDbContext();

        V4RecordTables.Arrivals
            .Where(t => !db.Model.FindEntityType(t.Entity)!.GetIndexes().Any(i =>
                i.GetFilter() is null
                && i.Properties.Take(2).Select(p => p.Name).ToList() is ["TenantId", "SysUpdatedAt" or "SysCreatedAt"]))
            .Select(t => t.Name)
            .Should().BeEmpty();
    }

    private static SensorGlucoseEntity Glucose(Guid? writer, string? dataSource, string? device, DateTime at) =>
        new()
        {
            Id = Guid.CreateVersion7(),
            Timestamp = at,
            Mgdl = 100,
            DataSource = dataSource,
            Device = device,
            WriterGrantId = writer,
        };

    private static StateSpanEntity Span(string category, DateTime at) =>
        new() { Id = Guid.CreateVersion7(), Category = category, State = "Active", Source = Rig, StartTimestamp = at };

    private async Task<Site> SiteAsync()
    {
        var tenant = Guid.NewGuid();
        await using (var conn = await fx.OpenMigratorConnectionAsync())
            await conn.SeedTenantAsync(tenant, $"arrivals-{tenant:N}", "latest-arrivals-test");
        var provider = TenantReaderData.BuildProvider(fx.AppConnectionString);
        var scope = provider.CreateAsyncScope();
        TenantReaderData.Resolve(scope.ServiceProvider, tenant);
        return new Site(fx, tenant, provider, scope, _now);
    }

    private sealed class Site(RlsCompletenessFixture fx, Guid tenant, ServiceProvider provider, AsyncServiceScope scope, DateTime now)
        : IAsyncDisposable
    {
        private INocturneDbContextFactory Contexts => scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>();

        public void Clamp() => scope.ServiceProvider.GetRequiredService<ICategoryReadContext>().ClampMemberHistory();

        public async Task RunAsync(Func<NocturneDbContext, Task> work)
        {
            await using var db = await Contexts.CreateAsync();
            await work(db);
        }

        /// <summary>A save stamps the arrival with the clock, so it is moved to the given time afterwards.</summary>
        public Task StoreAsync(params (object Row, DateTime ArrivedAt)[] rows) => RunAsync(async db =>
        {
            db.AddRange(rows.Select(r => r.Row));
            await db.SaveChangesAsync();
            foreach (var (row, arrivedAt) in rows)
            {
                var table = db.Model.FindEntityType(row.GetType())!.GetTableName();
                await db.Database.ExecuteSqlRawAsync(
                    $"UPDATE {table} SET sys_created_at = {{0}}, sys_updated_at = {{0}} WHERE id = {{1}}", arrivedAt, ((IIdentified)row).Id);
            }
        });

        public async Task<Guid> GrantAsync(string type)
        {
            var (id, subject) = (Guid.NewGuid(), Guid.NewGuid());
            await using var conn = await fx.OpenMigratorConnectionAsync();
            await conn.PinTenantAsync(tenant);
            await conn.ExecuteAsync("INSERT INTO subjects (id, name) VALUES (@subject, 'Member')", ("subject", subject));
            await conn.ExecuteAsync(
                """
                INSERT INTO oauth_grants (id, tenant_id, subject_id, grant_type, scopes, created_at)
                VALUES (@id, @tenant, @subject, @type, ARRAY['*'], now())
                """,
                ("id", id), ("tenant", tenant), ("subject", subject), ("type", type));
            return id;
        }

        public Task<IReadOnlyList<ArrivedRecords>> ReadAsync(RecordOrigin origin, ReadableRecords? readable = null) =>
            new SourceOwnedDataRepository(Contexts, SystemAuditContext.ForService("test"), Mock.Of<IStatusOverrideKeeper>())
                .LatestArrivalsAsync(origin, readable ?? Everything, now.AddDays(-30), Limit, CancellationToken.None);

        public async Task<IReadOnlyList<ArrivedRecord>> ReadOneTypeAsync(RecordOrigin origin) =>
            (await ReadAsync(origin)).Should().ContainSingle().Subject.Records;

        public async ValueTask DisposeAsync()
        {
            await scope.DisposeAsync();
            await provider.DisposeAsync();
        }
    }
}
