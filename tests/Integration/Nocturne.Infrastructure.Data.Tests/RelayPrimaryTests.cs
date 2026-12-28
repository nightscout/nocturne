using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// A device's own record leads its duplicate group over a relay's copy, whichever arrived first: the
/// linker moves the group to it as it arrives, and the repick moves the groups linked before. Against
/// PostgreSQL under the runtime role and Row Level Security.
/// </summary>
[Trait("Category", "Integration")]
public class RelayPrimaryTests(RelayPrimaryTests.Database database) : IClassFixture<RelayPrimaryTests.Database>
{
    private const string Device = DataSources.DexcomConnector;
    private const string OtherDevice = DataSources.CareLinkConnector;
    private const string Relay = DataSources.GlookoConnector;

    public sealed class Database() : MigratedDatabase("relay_primary");

    private readonly DateTime _at = DateTime.UtcNow.AddHours(-1);

    [Theory]
    [InlineData(Relay, Device, Device)]
    [InlineData(Device, Relay, Device)]
    [InlineData(OtherDevice, Device, OtherDevice)]
    public async Task The_linker_leads_a_group_with_the_devices_own_record(string first, string second, string primary)
    {
        var tenant = await SeedTenantAsync();

        var firstBolus = await ArriveAsync(tenant, first, _at);
        var secondBolus = await ArriveAsync(tenant, second, _at.AddSeconds(5));

        await using var check = Context(tenant);
        var links = await check.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().ContainSingle("the two copies are one dose");
        links.Single(l => l.IsPrimary).DataSource.Should().Be(primary);
        (await check.Boluses.AsNoTracking().Where(b => !b.IsDuplicate).Select(b => b.Id).ToListAsync())
            .Should().Equal([(firstBolus.DataSource == primary ? firstBolus : secondBolus).Id]);
    }

    [Theory]
    [InlineData(DataSources.TwiistConnector, Device)]
    [InlineData(Device, DataSources.TwiistConnector)]
    public async Task The_linker_leads_a_glucose_group_with_the_cgms_own_reading_over_twiists(string first, string second)
    {
        var tenant = await SeedTenantAsync();

        await ArriveReadingAsync(tenant, first, _at);
        await ArriveReadingAsync(tenant, second, _at.AddSeconds(5));

        await using var check = Context(tenant);
        var links = await check.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().ContainSingle("the two copies are one reading");
        links.Single(l => l.IsPrimary).DataSource.Should().Be(Device);
    }

    [Theory]
    [InlineData(DataSources.TwiistConnector, Relay)]
    [InlineData(Relay, DataSources.TwiistConnector)]
    public async Task The_linker_leads_a_bolus_group_with_twiists_own_record_over_a_relays_copy(string first, string second)
    {
        var tenant = await SeedTenantAsync();

        await ArriveAsync(tenant, first, _at);
        await ArriveAsync(tenant, second, _at.AddSeconds(5));

        await using var check = Context(tenant);
        var links = await check.LinkedRecords.AsNoTracking().ToListAsync();
        links.Select(l => l.CanonicalId).Distinct().Should().ContainSingle("the two copies are one dose");
        links.Single(l => l.IsPrimary).DataSource.Should().Be(DataSources.TwiistConnector);
    }

    [Fact]
    public async Task The_repick_moves_a_twiist_led_glucose_group_onto_the_cgm_and_leaves_a_twiist_led_bolus_group()
    {
        var tenant = await SeedTenantAsync();
        await using (var seed = Context(tenant))
        {
            var twiistReading = Reading(tenant, DataSources.TwiistConnector, _at);
            var cgmReading = Reading(tenant, Device, _at.AddSeconds(5));
            seed.SensorGlucose.AddRange(twiistReading, cgmReading);
            var canonical = Guid.CreateVersion7();
            seed.LinkedRecords.AddRange(
                ReadingLink(tenant, canonical, twiistReading, isPrimary: true),
                ReadingLink(tenant, canonical, cgmReading, isPrimary: false));

            var twiistBolus = Bolus(tenant, DataSources.TwiistConnector, _at);
            var relayBolus = Bolus(tenant, Relay, _at.AddSeconds(5));
            seed.Boluses.AddRange(twiistBolus, relayBolus);
            await LinkAsync(seed, twiistBolus, relayBolus);
            await seed.SaveChangesAsync();
        }

        await using var before = Context(tenant);
        await before.SensorGlucose.Where(e => e.DataSource == Device)
            .ExecuteUpdateAsync(set => set.SetProperty(e => e.IsSecondaryStream, true));
        var readingStamps = await before.SensorGlucose.AsNoTracking().OrderBy(e => e.Id).Select(e => e.SysUpdatedAt).ToListAsync();
        (await before.SensorGlucose.AsNoTracking().Where(e => e.DataSource == Device).Select(e => e.IsSecondaryStream).SingleAsync())
            .Should().BeTrue("the reading starts hidden behind the other stream's");

        (await RepickToEndAsync(tenant, Mock.Of<IRecordChangePublisher>())).Should().Equal(
            [typeof(Nocturne.Core.Models.V4.SensorGlucose)]);

        await using var check = Context(tenant);
        (await check.SensorGlucose.AsNoTracking().Where(e => e.DataSource == Device).Select(e => e.IsSecondaryStream).SingleAsync())
            .Should().BeFalse("the reading the repick shows is the bucket's only reading, so it is canonical");
        (await check.SensorGlucose.AsNoTracking().OrderBy(e => e.Id).Select(e => e.SysUpdatedAt).ToListAsync())
            .Should().Equal(readingStamps, "a repair writes the flag only, so no follower is sent the reading it makes canonical");
        var primaries = await check.LinkedRecords.AsNoTracking().Where(l => l.IsPrimary).ToListAsync();
        primaries.Should().HaveCount(2);
        primaries.Single(l => l.RecordType == RecordTypeKeys.Key(RecordType.SensorGlucose)).DataSource.Should().Be(Device);
        primaries.Single(l => l.RecordType == RecordTypeKeys.Key(RecordType.Bolus)).DataSource.Should().Be(DataSources.TwiistConnector);
    }

    [Fact]
    public async Task The_repick_moves_a_relay_led_group_silently_once_and_records_it()
    {
        var tenant = await SeedTenantAsync();
        var (relay, device) = await SeedRelayLedGroupAsync(tenant);
        var stamps = await StampsAsync(tenant);
        var changes = new Mock<IRecordChangePublisher>(MockBehavior.Strict);

        (await RepickToEndAsync(tenant, changes.Object)).Should().Equal(
            [typeof(Nocturne.Core.Models.V4.Bolus)], "the job drops the cached reads of what moved");

        await using (var check = Context(tenant))
        {
            (await check.LinkedRecords.AsNoTracking().SingleAsync(l => l.IsPrimary)).RecordId.Should().Be(device.Id);
            (await check.Boluses.AsNoTracking().Where(b => !b.IsDuplicate).Select(b => b.Id).ToListAsync())
                .Should().Equal([device.Id]);
            (await check.MutationAuditLog.AsNoTracking().Where(a => a.Action == RelayPrimaryRepick.AuditAction).ToListAsync())
                .Should().ContainSingle().Which.ChangesJson.Should().NotBeNull()
                .And.Subject.Should().Match<string>(json =>
                    System.Text.Json.JsonDocument.Parse(json, default).RootElement.GetProperty("counts").GetProperty("bolus").GetInt32() == 1);
        }

        (await StampsAsync(tenant)).Should().Equal(stamps, "no client is sent the move");
        (await RecomputeRequestsAsync(tenant)).Should().Be(1, "the glucose streams rank a relay last too");

        (await RepickToEndAsync(tenant, changes.Object)).Should().BeEmpty();

        await using var again = Context(tenant);
        (await again.LinkedRecords.AsNoTracking().SingleAsync(l => l.IsPrimary)).RecordId.Should().Be(device.Id);
        (await again.MutationAuditLog.AsNoTracking().CountAsync(a => a.Action == RelayPrimaryRepick.AuditAction))
            .Should().Be(1, "a second run moves nothing");
        relay.Id.Should().NotBe(device.Id);
    }

    /// <summary>
    /// More groups than one batch moves and one page of links holds, walked in slices that each stop after a page, and in
    /// one slice.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_repick_moves_and_records_every_group_of_a_type_however_often_it_stops(bool stopsAfterEachPage)
    {
        const int groups = RelayPrimaryRepick.LinksPerPage / 2 + 1;
        var tenant = await SeedTenantAsync();
        await using (var seed = Context(tenant))
        {
            var copies = new Guid[groups];
            for (var i = 0; i < groups; i++)
            {
                var relay = Bolus(tenant, Relay, _at.AddMinutes(-i));
                var device = Bolus(tenant, Device, _at.AddMinutes(-i).AddSeconds(5));
                var canonical = Guid.CreateVersion7();
                seed.Boluses.AddRange(relay, device);
                seed.LinkedRecords.AddRange(
                    Link(tenant, canonical, relay, isPrimary: true), Link(tenant, canonical, device, isPrimary: false));
                copies[i] = device.Id;
            }

            await DuplicateGroups.FlagAsync(seed, RecordType.Bolus, copies);
        }

        await RepickToEndAsync(tenant, Mock.Of<IRecordChangePublisher>(), stopsAfterEachPage ? TimeSpan.Zero : null);

        await using var check = Context(tenant);
        (await check.LinkedRecords.AsNoTracking().CountAsync(l => l.IsPrimary && l.DataSource == Device))
            .Should().Be(groups, "no dose is still shown as the relay's copy");
        (await check.MutationAuditLog.AsNoTracking()
                .Where(a => a.Action == RelayPrimaryRepick.AuditAction).Select(a => a.ChangesJson!).ToListAsync())
            .Sum(json => System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("counts").GetProperty("bolus").GetInt32())
            .Should().Be(groups, "the audit rows count every group moved");
    }

    [Fact]
    public async Task The_repick_moves_a_bolus_group_older_than_the_glucose_groups_it_walked_first()
    {
        var tenant = await SeedTenantAsync();
        await SeedRelayLedGroupAsync(tenant);
        await using (var seed = Context(tenant))
        {
            var relay = Reading(tenant, Relay, _at);
            var device = Reading(tenant, Device, _at.AddSeconds(5));
            var newer = Guid.CreateVersion7(DateTimeOffset.UtcNow.AddMinutes(1));
            seed.SensorGlucose.AddRange(relay, device);
            seed.LinkedRecords.AddRange(
                ReadingLink(tenant, newer, relay, isPrimary: true), ReadingLink(tenant, newer, device, isPrimary: false));
            await DuplicateGroups.FlagAsync(seed, RecordType.SensorGlucose, device.Id);
        }

        await RepickToEndAsync(tenant, Mock.Of<IRecordChangePublisher>());

        await using var check = Context(tenant);
        (await check.LinkedRecords.AsNoTracking().Where(l => l.IsPrimary).ToListAsync())
            .Should().HaveCount(2).And.OnlyContain(l => l.DataSource == Device);
    }

    /// <summary>A relay's copy whose link names its source in another case still ranks as a relay's.</summary>
    [Fact]
    public async Task The_repick_moves_a_group_whose_relay_link_names_its_source_in_another_case()
    {
        var tenant = await SeedTenantAsync();
        await using (var seed = Context(tenant))
        {
            var relay = Bolus(tenant, Relay.ToUpperInvariant(), _at);
            var device = Bolus(tenant, Device, _at.AddSeconds(5));
            seed.Boluses.AddRange(relay, device);
            await LinkAsync(seed, relay, device);
        }

        await RepickToEndAsync(tenant, Mock.Of<IRecordChangePublisher>(MockBehavior.Strict));

        await using var check = Context(tenant);
        (await check.LinkedRecords.AsNoTracking().SingleAsync(l => l.IsPrimary)).DataSource.Should().Be(Device);
    }

    [Fact]
    public async Task The_repick_leaves_a_group_of_relay_copies_alone()
    {
        var tenant = await SeedTenantAsync();
        await using (var seed = Context(tenant))
        {
            var glooko = Bolus(tenant, Relay, _at);
            var nightscout = Bolus(tenant, DataSources.NightscoutConnector, _at.AddSeconds(5));
            seed.Boluses.AddRange(glooko, nightscout);
            await LinkAsync(seed, glooko, nightscout);
        }

        await RepickToEndAsync(tenant, Mock.Of<IRecordChangePublisher>(MockBehavior.Strict));

        await using var check = Context(tenant);
        (await check.MutationAuditLog.AsNoTracking().AnyAsync(a => a.Action == RelayPrimaryRepick.AuditAction))
            .Should().BeFalse();
    }

    /// <summary>
    /// A relay that sent the device's readings before the device did no longer takes them from the
    /// device in the lineup of what each source wrote, which counts only the rows reads show.
    /// </summary>
    [Fact]
    public async Task Readings_a_relay_sent_first_are_counted_as_the_devices()
    {
        var tenant = await SeedTenantAsync();
        for (var i = 0; i < 3; i++)
        {
            await ArriveReadingAsync(tenant, Relay, _at.AddMinutes(5 * i));
            await ArriveReadingAsync(tenant, Device, _at.AddMinutes(5 * i).AddSeconds(10));
        }

        await using var ctx = Context(tenant);
        var shown = await new SourceOwnedDataRepository(ctx.AsFactory(), SystemAuditContext.ForService("test"), Mock.Of<IStatusOverrideKeeper>())
            .WriterBucketsAsync(_at.AddDays(-1), _at.AddDays(-1), shownOnly: true, default);

        shown.Where(b => b.DataType == SourceDataTypes.Glucose).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { DataSource = Device, Count = 3L });
    }

    private async Task ArriveReadingAsync(Guid tenant, string source, DateTime at)
    {
        await using var ctx = Context(tenant);
        var reading = new SensorGlucoseEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            Timestamp = at,
            Mgdl = 100,
            DataSource = source,
        };
        ctx.SensorGlucose.Add(reading);
        await ctx.SaveChangesAsync();
        await DeduplicationModules.Linker(ctx.AsFactory())
            .DeduplicateBatchAsync(RecordType.SensorGlucose, LinkedRecordTypes.InputsOf(RecordType.SensorGlucose, [reading]));
    }

    /// <summary>A bolus from <paramref name="source"/> written and linked on its own, as a write links it.</summary>
    private async Task<BolusEntity> ArriveAsync(Guid tenant, string source, DateTime at)
    {
        await using var ctx = Context(tenant);
        var bolus = Bolus(tenant, source, at);
        ctx.Boluses.Add(bolus);
        await ctx.SaveChangesAsync();
        await DeduplicationModules.Linker(ctx.AsFactory())
            .DeduplicateBatchAsync(RecordType.Bolus, LinkedRecordTypes.InputsOf(RecordType.Bolus, [bolus]));
        return bolus;
    }

    /// <summary>A group linked before the rank put a relay's copy last: the relay's copy primary.</summary>
    private async Task<(BolusEntity Relay, BolusEntity Device)> SeedRelayLedGroupAsync(Guid tenant)
    {
        await using var seed = Context(tenant);
        var relay = Bolus(tenant, Relay, _at);
        var device = Bolus(tenant, Device, _at.AddSeconds(5));
        seed.Boluses.AddRange(relay, device);
        await LinkAsync(seed, relay, device);
        return (relay, device);
    }

    /// <summary>Links <paramref name="primary"/> and <paramref name="copy"/> as one group under their own sources.</summary>
    private static async Task LinkAsync(NocturneDbContext seed, BolusEntity primary, BolusEntity copy)
    {
        var canonical = Guid.CreateVersion7();
        seed.LinkedRecords.AddRange(Link(seed.TenantId, canonical, primary, isPrimary: true), Link(seed.TenantId, canonical, copy, isPrimary: false));
        await DuplicateGroups.FlagAsync(seed, RecordType.Bolus, copy.Id);
    }

    private static LinkedRecordEntity Link(Guid tenant, Guid canonical, BolusEntity bolus, bool isPrimary) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        CanonicalId = canonical,
        RecordType = RecordTypeKeys.Key(RecordType.Bolus),
        RecordId = bolus.Id,
        SourceTimestamp = new DateTimeOffset(bolus.Timestamp).ToUnixTimeMilliseconds(),
        DataSource = bolus.DataSource!,
        IsPrimary = isPrimary,
    };

    /// <returns>The model types the slices moved, each once.</returns>
    private async Task<IReadOnlyList<Type>> RepickToEndAsync(Guid tenant, IRecordChangePublisher changes, TimeSpan? sliceLength = null)
    {
        await using var ctx = Context(tenant);
        var reconciler = sliceLength is { } length
            ? new DuplicateReconciler(ctx.AsFactory(), DeduplicationModules.Linker(ctx.AsFactory()), NullLogger<DuplicateReconciler>.Instance, changes) { RepickSliceLength = length }
            : DeduplicationModules.Reconciler(ctx.AsFactory(), changes: changes);
        var slice = await reconciler.RepickRelayPrimariesAsync(null);
        List<Type> moved = [.. slice.MovedModels];
        while (slice.Next is { } next)
        {
            slice = await reconciler.RepickRelayPrimariesAsync(next);
            moved.AddRange(slice.MovedModels);
        }

        return [.. moved.Distinct()];
    }

    private async Task<List<DateTime>> StampsAsync(Guid tenant)
    {
        await using var ctx = Context(tenant);
        return await ctx.Boluses.AsNoTracking().OrderBy(b => b.Id).Select(b => b.SysUpdatedAt).ToListAsync();
    }

    private async Task<long> RecomputeRequestsAsync(Guid tenant)
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM job_ledger WHERE job = @job AND tenant_id = @tenant", conn);
        command.Parameters.AddWithValue("job", ISensorGlucoseRepository.RecomputeStreamsRepairJob);
        command.Parameters.AddWithValue("tenant", tenant);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static SensorGlucoseEntity Reading(Guid tenant, string source, DateTime at) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        Timestamp = at,
        Mgdl = 100,
        DataSource = source,
    };

    private static LinkedRecordEntity ReadingLink(Guid tenant, Guid canonical, SensorGlucoseEntity reading, bool isPrimary) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        CanonicalId = canonical,
        RecordType = RecordTypeKeys.Key(RecordType.SensorGlucose),
        RecordId = reading.Id,
        SourceTimestamp = new DateTimeOffset(reading.Timestamp).ToUnixTimeMilliseconds(),
        DataSource = reading.DataSource!,
        IsPrimary = isPrimary,
    };

    private static BolusEntity Bolus(Guid tenant, string source, DateTime at) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        Timestamp = at,
        LegacyId = $"{source}_{Guid.NewGuid():N}",
        DataSource = source,
        Insulin = 2.0,
    };

    private NocturneDbContext Context(Guid tenant) =>
        TestContexts.Context(database.AppConnectionString, tenant, npgsql: TestContexts.Retrying);

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"relay-primary-{tenant:N}", "relay-primary-test");
        return tenant;
    }
}
