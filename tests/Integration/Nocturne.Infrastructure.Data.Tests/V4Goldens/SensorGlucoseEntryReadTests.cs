using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Projections;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.V4Goldens;

[Trait("Category", "Integration")]
[Collection("V4 goldens")]
public class SensorGlucoseEntryReadTests(V4GoldenFixture fixture)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartialReadPreservesLegacyJsonCanonicalSelectionAndPaging(bool descending)
    {
        var tenant = Guid.NewGuid();
        using var scope = await fixture.BeginTenantScopeAsync(tenant);
        var repo = scope.ServiceProvider.GetRequiredService<ISensorGlucoseRepository>();
        var devices = scope.ServiceProvider.GetRequiredService<IPatientDeviceRepository>();
        var primary = await devices.CreateAsync(new PatientDevice
        {
            DeviceCategory = DeviceCategory.CGM,
            Manufacturer = "Dexcom",
            Model = "G7",
            Rank = 1,
        }, WriteOrigin.Backfill);
        var start = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        await repo.BulkCreateAsync(Enumerable.Range(0, 12).Select(i => new SensorGlucose
        {
            Timestamp = start.AddMinutes(i / 2 * 5),
            Mgdl = 100 + i * 10,
            PatientDeviceId = i % 2 == 0 ? primary.Id : null,
            Device = i % 2 == 0 ? "a" : "b",
            DataSource = "entry-projection-test",
            LegacyId = i % 3 == 0 ? $"legacy-{i}" : null,
            App = i % 2 == 0 ? "test-app" : null,
            UtcOffset = i % 2 == 0 ? 600 : null,
            Direction = i % 2 == 0 ? GlucoseDirection.SingleUp : null,
            TrendRate = i % 2 == 0 ? 1.5 : null,
            Noise = i % 2 == 0 ? 2 : null,
            Filtered = i % 2 == 0 ? 12345 : null,
            Unfiltered = i % 2 == 0 ? 23456 : null,
            Delta = i % 2 == 0 ? -1.5 : null,
            Rssi = i % 2 == 0 ? 100 : null,
            AdditionalProperties = new() { ["units"] = "mg/dl" },
            SmoothedMgdl = 101,
            UnsmoothedMgdl = 99,
        }), WriteOrigin.Backfill);

        var full = (await repo.GetAsync(start, start.AddMinutes(25), null, null, 100, descending: descending)).ToList();
        var slim = (await repo.GetForEntriesAsync(start, start.AddMinutes(25), null, null, 100, descending: descending)).ToList();
        slim.Should().HaveCount(12);
        LegacyJson(slim).Should().Be(LegacyJson(full));
        LegacyJson(CanonicalGlucoseStream.Select(slim, [primary])).Should()
            .Be(LegacyJson(CanonicalGlucoseStream.Select(full, [primary])));
        slim.Should().OnlyContain(r => r.SmoothedMgdl == null);
        slim.Select(r => r.AdditionalProperties?["units"]?.ToString()).Should().AllBe("mg/dl");

        // The stored stream decision reads back as the rule over the whole window.
        var canonical = await repo.GetForEntriesAsync(start, start.AddMinutes(25), null, null, 100,
            descending: descending, streams: GlucoseStreams.Canonical);
        LegacyJson(canonical).Should().Be(LegacyJson(CanonicalGlucoseStream.Select(full, [primary])));
        canonical.Should().HaveCount(6);

        var expected = await repo.GetAsync(start.AddMinutes(5), start.AddMinutes(20), "a", "entry-projection-test",
            2, 1, descending, patientDeviceId: primary.Id);
        var actual = await repo.GetForEntriesAsync(start.AddMinutes(5), start.AddMinutes(20), "a", "entry-projection-test",
            2, 1, descending, patientDeviceId: primary.Id);
        LegacyJson(actual).Should().Be(LegacyJson(expected));
        actual.Should().NotBeEmpty();
        actual.Should().Contain(r => r.LegacyId == "legacy-6");

        var cursor = full[3];
        expected = await repo.GetAsync(start, null, null, null, 3, 99, descending,
            afterTimestamp: cursor.Timestamp, afterId: cursor.Id);
        actual = await repo.GetForEntriesAsync(start, null, null, null, 3, 99, descending,
            afterTimestamp: cursor.Timestamp, afterId: cursor.Id);
        LegacyJson(actual).Should().Be(LegacyJson(expected));
    }

    [Theory]
    [InlineData(false, new[] { 60d, 60d, 90d })]
    [InlineData(true, new[] { 200d, 150d, 90d })]
    public async Task ReadByValue_PagesTheLowestOrHighestReadings_NotTheOldestOrNewest(
        bool descending, double[] expected)
    {
        using var scope = await fixture.BeginTenantScopeAsync(Guid.NewGuid());
        var repo = scope.ServiceProvider.GetRequiredService<ISensorGlucoseRepository>();
        var start = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        double[] values = [200, 90, 60, 150, 60];
        await repo.BulkCreateAsync(values.Select((mgdl, i) => new SensorGlucose
        {
            Timestamp = start.AddMinutes(i),
            Mgdl = mgdl,
            Device = "a",
            DataSource = "value-order-test",
        }), WriteOrigin.Backfill);

        var page = (await repo.GetForEntriesByValueAsync(null, null, null, 3, 0, descending)).ToList();

        page.Select(r => r.Mgdl).Should().Equal(expected);
        if (!descending)
            page[0].Timestamp.Should().BeBefore(page[1].Timestamp);
        var next = (await repo.GetForEntriesByValueAsync(null, null, null, 3, 3, descending)).ToList();
        page.Concat(next).Select(r => r.Id).Should().OnlyHaveUniqueItems().And.HaveCount(5);
    }

    [Fact]
    public async Task PartialReadKeepsDedupSoftDeleteAndTenantIsolation()
    {
        var otherTenant = Guid.NewGuid();
        using (var otherScope = await fixture.BeginTenantScopeAsync(otherTenant))
            await otherScope.ServiceProvider.GetRequiredService<ISensorGlucoseRepository>().CreateAsync(
                new SensorGlucose { Timestamp = DateTime.UtcNow, Mgdl = 99 }, WriteOrigin.Backfill);

        var tenant = Guid.NewGuid();
        using var scope = await fixture.BeginTenantScopeAsync(tenant);
        var repo = scope.ServiceProvider.GetRequiredService<ISensorGlucoseRepository>();
        var start = DateTime.UtcNow;
        await repo.BulkCreateAsync(new[]
        {
            new SensorGlucose { Timestamp = start, Mgdl = 120, DataSource = "dexcom" },
            new SensorGlucose { Timestamp = start.AddSeconds(10), Mgdl = 120.5, DataSource = "libre" },
            new SensorGlucose { Timestamp = start.AddMinutes(5), Mgdl = 180, LegacyId = "deleted" },
        }, WriteOrigin.Backfill);
        await repo.DeleteByLegacyIdAsync("deleted", WriteOrigin.Backfill);
        (await fixture.QueryAsync(tenant, ctx => ctx.LinkedRecords.CountAsync(r => !r.IsPrimary))).Should().Be(1);
        var full = await repo.GetAsync(null, null, null, null, 100);
        var slim = (await repo.GetForEntriesAsync(null, null, null, null, 100)).ToList();
        slim.Should().ContainSingle();
        LegacyJson(slim).Should().Be(LegacyJson(full));
    }

    /// <summary>
    /// The v3 history page is the canonical stream: a live reading another stream outranks is held
    /// back, and once deleted it is delivered as a delete.
    /// </summary>
    [Fact]
    public async Task CanonicalHistoryWithholdsALosingStream_AndDeliversItsDelete()
    {
        using var scope = await fixture.BeginTenantScopeAsync(Guid.NewGuid());
        var repo = scope.ServiceProvider.GetRequiredService<ISensorGlucoseRepository>();
        var at = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        var winner = new SensorGlucose { Id = Guid.CreateVersion7(), Timestamp = at, Mgdl = 110, DataSource = "a-cgm", Device = "sensor" };
        var loser = new SensorGlucose { Id = Guid.CreateVersion7(), Timestamp = at.AddMinutes(1), Mgdl = 180, DataSource = "b-cgm", Device = "sensor" };
        await repo.BulkCreateAsync([winner, loser], WriteOrigin.Live);
        await HistorySettle.UntilHorizonPassesAsync(scope.ServiceProvider);

        (await repo.GetCanonicalModifiedSinceAsync(0, 100))
            .Select(h => (h.Record.Id, h.Deleted)).Should().Equal((winner.Id, false));

        await repo.DeleteAsync(loser.Id, WriteOrigin.Live);
        await HistorySettle.UntilHorizonPassesAsync(scope.ServiceProvider);
        (await repo.GetCanonicalModifiedSinceAsync(0, 100))
            .Select(h => (h.Record.Id, h.Deleted)).Should().BeEquivalentTo(new[] { (winner.Id, false), (loser.Id, true) });
    }

    /// <summary>
    /// The web app sorts readings of one time by the text of their record ids. The same ids are in
    /// its window-list.test.ts.
    /// </summary>
    [Fact]
    public async Task TheTextOfAnIdSortsAsPostgresSortsTheId()
    {
        string[] newestFirst =
        [
            "ffffffff-0000-7000-8000-000000000000",
            "80000000-0000-7000-8000-000000000000",
            "7fffffff-ffff-7fff-bfff-ffffffffffff",
            "0198c2a4-ff00-7000-8000-000000000000",
            "0198c2a4-00ff-7fff-8000-000000000000",
            "0198c2a4-00ff-7001-8000-000000000000",
            "0198c2a4-00ff-7000-bf00-000000000000",
            "0198c2a4-00ff-7000-80ff-000000000000",
            "0198c2a4-00ff-7000-8000-a00000000000",
            "0198c2a4-00ff-7000-8000-900000000000",
            "0198c2a4-00ff-7000-8000-000000000001",
        ];
        var ids = newestFirst.Select(Guid.Parse).Reverse().ToArray();

        var stored = await fixture.QueryAsync(Guid.NewGuid(), db =>
            db.Database.SqlQuery<Guid>($"SELECT id AS \"Value\" FROM unnest({ids}) AS id ORDER BY id DESC").ToListAsync());

        stored.Select(id => id.ToString()).Should().Equal(newestFirst);
        ids.OrderDescending().Should().Equal(stored);
        newestFirst.OrderDescending(StringComparer.Ordinal).Should().Equal(newestFirst);
    }

    private static string LegacyJson(IEnumerable<SensorGlucose> readings) =>
        JsonSerializer.Serialize(readings.Select(EntryProjection.FromSensorGlucose));
}
