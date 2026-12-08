using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// The credit of a duplicate group led by a relay to its first linked copy that is not one, against real
/// Postgres: the joins over <c>linked_records</c> and the order copies were linked in are the SQL under test.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class DuplicateCreditsTests(RlsCompletenessFixture fx)
{
    private const string Glooko = DataSources.GlookoConnector;
    private const string Nightscout = DataSources.NightscoutConnector;
    private const string Dexcom = DataSources.DexcomConnector;
    private const string Xdrip = "xdrip";

    private static readonly string[] Relays = [StreamKey.Of(Glooko, null), StreamKey.Of(Nightscout, null), StreamKey.Of(null, Glooko), StreamKey.Of(Glooko, "")];

    private readonly DateTime _now = DateTime.UtcNow;

    private DateTime From => _now.AddDays(-30);

    private DateTime Last24Hours => _now.AddHours(-24);

    [Fact]
    public async Task A_relay_primary_is_credited_to_its_first_linked_copy_that_is_not_a_relay()
    {
        var (tenant, contexts) = await TenantAsync();
        var seed = new Seed(tenant, contexts);
        await seed.GlucoseGroupAsync(_now.AddDays(-1), new M(Glooko, 0), new M(Dexcom, 1));
        await seed.GlucoseGroupAsync(_now.AddDays(-2), new M(Glooko, 0), new M(Xdrip, 1), new M(Dexcom, 2));
        await seed.GlucoseGroupAsync(_now.AddDays(-3), new M(Glooko, 0), new M(Dexcom, 2), new M(Xdrip, 1));
        await seed.GlucoseGroupAsync(_now.AddDays(-4), new M(Glooko, 0), new M(Nightscout, 1), new M(Dexcom, 2));
        await seed.GlucoseGroupAsync(_now.AddHours(-2), new M(Nightscout, 0), new M(Dexcom, 1));

        var credits = await ReadAsync(contexts);

        credits.Should().BeEquivalentTo(
        [
            Credit(SourceDataTypes.Glucose, Glooko, Dexcom, 2, 0),
            Credit(SourceDataTypes.Glucose, Glooko, Xdrip, 2, 0),
            Credit(SourceDataTypes.Glucose, Nightscout, Dexcom, 1, 1),
        ]);
    }

    [Fact]
    public async Task Copies_linked_at_the_same_instant_are_told_apart_by_the_link_id()
    {
        var (tenant, contexts) = await TenantAsync();
        var lower = Guid.Parse("00000000-0000-7000-8000-000000000001");
        var higher = Guid.Parse("00000000-0000-7000-8000-000000000002");
        await new Seed(tenant, contexts).GlucoseGroupAsync(
            _now.AddDays(-1), new M(Glooko, 0), new M(Dexcom, 1, LinkId: higher), new M(Xdrip, 1, LinkId: lower));

        (await ReadAsync(contexts)).Should().BeEquivalentTo([Credit(SourceDataTypes.Glucose, Glooko, Xdrip, 1, 0)]);
    }

    [Fact]
    public async Task What_is_credited_comes_off_the_relay_so_a_reading_is_counted_once()
    {
        var (tenant, contexts) = await TenantAsync();
        var seed = new Seed(tenant, contexts);
        await seed.GlucoseGroupAsync(_now.AddDays(-1), new M(Glooko, 0), new M(Dexcom, 1));
        await seed.GlucoseGroupAsync(_now.AddDays(-2), new M(Glooko, 0), new M(Dexcom, 1));
        await seed.GlucoseGroupAsync(_now.AddDays(-3), new M(Glooko, 0));
        var repository = new SourceOwnedDataRepository(contexts, SystemAuditContext.ForService("test"));

        var counted = await repository.WriterBucketsAsync(From, Last24Hours, shownOnly: true, default);
        var credits = await ReadAsync(contexts);

        counted.Should().ContainSingle().Which.Should().BeEquivalentTo(new { DataSource = Glooko, Count = 3L });
        credits.Should().ContainSingle().Which.Count.Should().Be(2, "the third reading has no copy to give it to");
    }

    [Fact]
    public async Task A_deleted_relay_primary_is_not_credited()
    {
        var (tenant, contexts) = await TenantAsync();
        await new Seed(tenant, contexts).GlucoseGroupAsync(_now.AddDays(-1), new M(Glooko, 0, Deleted: true), new M(Dexcom, 1));

        (await ReadAsync(contexts)).Should().BeEmpty("a deleted primary is not a row the lineup counted");
    }

    [Fact]
    public async Task A_relay_primary_of_a_secondary_stream_is_not_credited()
    {
        var (tenant, contexts) = await TenantAsync();
        var seed = new Seed(tenant, contexts);
        await seed.GlucoseGroupAsync(_now.AddDays(-1), new M(Glooko, 0, Secondary: true), new M(Xdrip, 1));
        await seed.GlucoseGroupAsync(_now.AddDays(-2), new M(Glooko, 0), new M(Dexcom, 1));

        (await ReadAsync(contexts)).Should().BeEquivalentTo(
            [Credit(SourceDataTypes.Glucose, Glooko, Dexcom, 1, 0)],
            "a primary the canonical read drops is not a row the lineup counted, so it has no count to move");
    }

    [Fact]
    public async Task A_relay_with_an_empty_device_is_credited_as_its_own_stream()
    {
        var (tenant, contexts) = await TenantAsync();
        var seed = new Seed(tenant, contexts);
        await seed.GlucoseGroupAsync(_now.AddDays(-1), new M(Glooko, 0, Device: ""), new M(Dexcom, 1));
        await seed.GlucoseGroupAsync(_now.AddDays(-2), new M(Glooko, 0, Device: "pump-1"), new M(Dexcom, 1));

        (await ReadAsync(contexts)).Should().BeEquivalentTo(
            [new DuplicateCredit(SourceDataTypes.Glucose, Glooko, "", Dexcom, null, 1, 0)],
            "a key whose device is present and empty matches only that stream, not a missing device or another one");
    }

    [Fact]
    public async Task A_group_of_relays_alone_is_not_credited()
    {
        var (tenant, contexts) = await TenantAsync();
        var seed = new Seed(tenant, contexts);
        await seed.GlucoseGroupAsync(_now.AddDays(-1), new M(Glooko, 0), new M(Nightscout, 1));
        await seed.GlucoseGroupAsync(_now.AddDays(-2), new M(Nightscout, 0), new M(Glooko, 1));

        (await ReadAsync(contexts)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_group_led_by_a_device_is_not_credited()
    {
        var (tenant, contexts) = await TenantAsync();
        var seed = new Seed(tenant, contexts);
        await seed.GlucoseGroupAsync(_now.AddDays(-1), new M(Dexcom, 0), new M(Glooko, 1));
        await seed.GlucoseGroupAsync(_now.AddDays(-2), new M(Dexcom, 0), new M(Xdrip, 1));

        (await ReadAsync(contexts)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_deleted_copy_and_a_primary_before_the_window_are_not_credited()
    {
        var (tenant, contexts) = await TenantAsync();
        var seed = new Seed(tenant, contexts);
        await seed.GlucoseGroupAsync(_now.AddDays(-1), new M(Glooko, 0), new M(Dexcom, 1, Deleted: true));
        await seed.GlucoseGroupAsync(_now.AddDays(-2), new M(Glooko, 0), new M(Xdrip, 1, Deleted: true), new M(Dexcom, 2));
        await seed.GlucoseGroupAsync(_now.AddDays(-45), new M(Glooko, 0), new M(Dexcom, 1));

        (await ReadAsync(contexts)).Should().BeEquivalentTo(
            [Credit(SourceDataTypes.Glucose, Glooko, Dexcom, 1, 0)],
            "a deleted copy is passed over for the next one, and a group is in the window by its primary");
    }

    [Fact]
    public async Task Every_kind_of_record_deduplication_links_is_credited()
    {
        var (tenant, contexts) = await TenantAsync();
        var seed = new Seed(tenant, contexts);
        await seed.BolusGroupAsync(_now.AddDays(-1), new M(Glooko, 0), new M(Dexcom, 1));
        await seed.StateSpanGroupAsync(_now.AddDays(-1), new M(Glooko, 0), new M(Xdrip, 1));

        (await ReadAsync(contexts)).Should().BeEquivalentTo(
        [
            Credit(SourceDataTypes.Boluses, Glooko, Dexcom, 1, 0),
            new DuplicateCredit(SourceDataTypes.StateSpans, null, Glooko, null, Xdrip, 1, 0),
        ]);
    }

    [Fact]
    public async Task No_relay_means_no_credit()
    {
        var (tenant, contexts) = await TenantAsync();
        await new Seed(tenant, contexts).GlucoseGroupAsync(_now.AddDays(-1), new M(Glooko, 0), new M(Dexcom, 1));
        var repository = new SourceOwnedDataRepository(contexts, SystemAuditContext.ForService("test"));

        (await repository.DuplicateCreditsAsync(From, Last24Hours, [], default)).Should().BeEmpty();
    }

    private Task<IReadOnlyList<DuplicateCredit>> ReadAsync(INocturneDbContextFactory contexts) =>
        new SourceOwnedDataRepository(contexts, SystemAuditContext.ForService("test"))
            .DuplicateCreditsAsync(From, Last24Hours, Relays, default);

    private static DuplicateCredit Credit(string type, string from, string to, long count, int last24Hours) =>
        new(type, from, null, to, null, count, last24Hours);

    private async Task<(Guid Tenant, INocturneDbContextFactory Contexts)> TenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using (var conn = await fx.OpenMigratorConnectionAsync())
            await conn.SeedTenantAsync(tenant, $"credit-{tenant:N}", "duplicate-credits-test");

        var provider = TenantReaderData.BuildProvider(fx.AppConnectionString);
        var scope = provider.CreateAsyncScope();
        TenantReaderData.Resolve(scope.ServiceProvider, tenant);
        return (tenant, scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>());
    }

    private sealed record M(string Source, int Order, bool Deleted = false, Guid? LinkId = null, string? Device = null, bool Secondary = false);

    private sealed class Seed(Guid tenant, INocturneDbContextFactory contexts)
    {
        private int _linkOrder;

        public Task GlucoseGroupAsync(DateTime at, params M[] members) =>
            GroupAsync(at, RecordType.SensorGlucose, members, (db, source, device, id, when, deleted) =>
                db.SensorGlucose.Add(new SensorGlucoseEntity
                {
                    Id = id,
                    Timestamp = when,
                    Mgdl = 100,
                    DataSource = source,
                    Device = device,
                    DeletedAt = deleted ? DateTime.UtcNow : null,
                }));

        public Task BolusGroupAsync(DateTime at, params M[] members) =>
            GroupAsync(at, RecordType.Bolus, members, (db, source, device, id, when, deleted) =>
                db.Boluses.Add(new BolusEntity
                {
                    Id = id,
                    Timestamp = when,
                    Insulin = 1,
                    DataSource = source,
                    DeletedAt = deleted ? DateTime.UtcNow : null,
                }));

        public Task StateSpanGroupAsync(DateTime at, params M[] members) =>
            GroupAsync(at, RecordType.StateSpan, members, (db, source, device, id, when, deleted) =>
                db.StateSpans.Add(new StateSpanEntity
                {
                    Id = id,
                    Category = "Illness",
                    State = "Active",
                    Source = source,
                    StartTimestamp = when,
                    DeletedAt = deleted ? DateTime.UtcNow : null,
                }));

        private async Task GroupAsync(
            DateTime at, RecordType type, M[] members,
            Action<NocturneDbContext, string, string?, Guid, DateTime, bool> add)
        {
            var canonical = Guid.CreateVersion7();
            var copies = new List<Guid>();
            var secondary = new List<Guid>();
            var links = new List<(Guid Id, DateTime LinkedAt)>();
            var linkedAt = DateTime.UtcNow.AddMinutes(_linkOrder++);
            await using var db = await contexts.CreateAsync();
            foreach (var (source, order, deleted, linkId, device, isSecondary) in members)
            {
                var id = Guid.CreateVersion7();
                add(db, source, device, id, at, deleted);
                if (isSecondary)
                    secondary.Add(id);
                if (order != 0)
                    copies.Add(id);
                var link = linkId ?? Guid.CreateVersion7();
                links.Add((link, linkedAt.AddSeconds(order)));
                db.LinkedRecords.Add(new LinkedRecordEntity
                {
                    Id = link,
                    TenantId = tenant,
                    CanonicalId = canonical,
                    RecordType = RecordTypeKeys.Key(type),
                    RecordId = id,
                    SourceTimestamp = at.ToMills(),
                    DataSource = source,
                    IsPrimary = order == 0,
                });
            }

            await db.SaveChangesAsync();
            foreach (var (link, linkedTime) in links)
                await db.Database.ExecuteSqlAsync($"UPDATE linked_records SET sys_created_at = {linkedTime} WHERE id = {link}");
            foreach (var id in secondary)
                await db.Database.ExecuteSqlAsync($"UPDATE sensor_glucose SET is_secondary_stream = true WHERE id = {id}");
            foreach (var id in copies)
            {
                _ = type switch
                {
                    RecordType.SensorGlucose => await db.Database.ExecuteSqlAsync($"UPDATE sensor_glucose SET is_duplicate = true WHERE id = {id}"),
                    RecordType.Bolus => await db.Database.ExecuteSqlAsync($"UPDATE boluses SET is_duplicate = true WHERE id = {id}"),
                    _ => await db.Database.ExecuteSqlAsync($"UPDATE state_spans SET is_duplicate = true WHERE id = {id}"),
                };
            }
        }
    }
}
