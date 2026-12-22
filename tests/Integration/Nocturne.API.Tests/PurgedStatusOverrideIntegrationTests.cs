using System.Net;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A purge of a source takes the override spans its device statuses opened, which are stored under the device's
/// name, and leaves every span that a person, a treatment or a status of another source gave.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class PurgedStatusOverrideIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Purged = "purged-relay";
    private const string Staying = "staying-relay";
    private const string Device = "loop://shared-phone";
    private const string Exercise = """{"active":true,"name":"Exercise","multiplier":0.6}""";
    private const string Sleep = """{"active":true,"name":"Sleep","multiplier":0.8}""";
    private const string FromStatus = """{"collection":"devicestatus","name":"Exercise","multiplier":0.6}""";
    private const string FromTreatment = """{"collection":"treatments","name":"Exercise","insulinNeedsScaleFactor":0.6}""";

    private static readonly DateTime Start = DateTimeOffset
        .FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-10).ToUnixTimeMilliseconds()).UtcDateTime;

    private static ApsSnapshotEntity Status(string source, DateTime at, string? key, string? overrideJson = Exercise) => new()
    {
        Id = Guid.CreateVersion7(),
        CorrelationId = Guid.CreateVersion7(),
        DataSource = source,
        Device = Device,
        LegacyId = key,
        AidAlgorithm = "Loop",
        Timestamp = at,
        OverrideJson = overrideJson,
    };

    private static StateSpanEntity Span(string key, DateTime from, DateTime? to, string? metadata = FromStatus) => new()
    {
        Id = Guid.CreateVersion7(),
        Category = nameof(StateSpanCategory.Override),
        State = nameof(OverrideState.Custom),
        Source = Device,
        LegacyId = key,
        StartTimestamp = from,
        EndTimestamp = to,
        MetadataJson = metadata,
    };

    private async Task StoreAsync(params object[] rows)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        db.AddRange(rows);
        await db.SaveChangesAsync();
    }

    private async Task<T> WithScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = Fixture.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(Tenant);
        return await action(scope.ServiceProvider);
    }

    private TenantContext Tenant =>
        new(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false);

    /// <summary>The stored override spans, deleted ones included, by row id.</summary>
    private async Task<Dictionary<Guid, StateSpanEntity>> SpansAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.StateSpans.IncludingDeleted().AsNoTracking()
            .Where(s => s.Category == nameof(StateSpanCategory.Override))
            .ToDictionaryAsync(s => s.Id);
    }

    /// <summary>Purges <see cref="Purged"/>, checking that the count shown before it is the count it deletes.</summary>
    private async Task<long> PurgeAsync()
    {
        var shown = await WithScopeAsync(sp =>
            sp.GetRequiredService<ISourceOwnedDataReader>().CountsBySourceAsync(Purged, CancellationToken.None));
        var result = await WithScopeAsync(sp =>
            sp.GetRequiredService<IDataSourceService>().DeleteDataSourceDataAsync(Purged));

        result.Success.Should().BeTrue(result.Error);
        result.DeletedCounts.Should().BeEquivalentTo(shown);
        return result.DeletedCounts.GetValueOrDefault(SourceDataTypes.StateSpans);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_purge_takes_the_override_its_status_opened(bool keyed)
    {
        var status = Status(Purged, Start, keyed ? MongoObjectId.NewObjectId() : null);
        var span = Span(status.LegacyId ?? MongoObjectId.FromGuid(status.Id), Start, null);
        await StoreAsync(status, span);

        (await PurgeAsync()).Should().Be(1);

        (await SpansAsync())[span.Id].DeletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task A_purge_leaves_the_override_of_a_treatment_a_person_and_another_source_of_the_same_device()
    {
        var purged = Status(Purged, Start, MongoObjectId.NewObjectId());
        var alsoTreatment = Status(Purged, Start.AddHours(2), MongoObjectId.NewObjectId());
        var staying = Status(Staying, Start.AddHours(6), MongoObjectId.NewObjectId());
        var own = Span(purged.LegacyId!, Start, Start.AddHours(1));
        var treatments = Span(alsoTreatment.LegacyId!, Start.AddHours(2), Start.AddHours(3), FromTreatment);
        var persons = Span(MongoObjectId.NewObjectId(), Start.AddHours(4), Start.AddHours(5), """{"name":"Exercise"}""");
        var others = Span(staying.LegacyId!, Start.AddHours(6), Start.AddHours(7));
        await StoreAsync(purged, alsoTreatment, staying, own, treatments, persons, others);

        (await PurgeAsync()).Should().Be(1);

        var stored = await SpansAsync();
        stored[own.Id].DeletedAt.Should().NotBeNull();
        foreach (var left in new[] { treatments, persons, others })
        {
            stored[left.Id].DeletedAt.Should().BeNull();
            stored[left.Id].LegacyId.Should().Be(left.LegacyId);
        }
    }

    /// <summary>The staying source relays the same device, at the same time or later within the span.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task A_purge_keeps_an_override_a_status_of_a_staying_source_carries_under_that_status(int minutesLater)
    {
        var purged = Status(Purged, Start, MongoObjectId.NewObjectId());
        var staying = Status(Staying, Start.AddMinutes(minutesLater), MongoObjectId.NewObjectId());
        var span = Span(purged.LegacyId!, Start, Start.AddHours(1));
        await StoreAsync(purged, staying, span);

        (await PurgeAsync()).Should().Be(0);

        var kept = (await SpansAsync())[span.Id];
        kept.DeletedAt.Should().BeNull();
        kept.LegacyId.Should().Be(staying.LegacyId);
        kept.StartTimestamp.Should().Be(staying.Timestamp);
        kept.EndTimestamp.Should().Be(span.EndTimestamp);
    }

    /// <summary>
    /// A staying status at the span's start that reports another override does not carry the span, and one at its
    /// end is not within it.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(60)]
    public async Task A_purge_takes_an_override_no_staying_status_carries(int minutesLater)
    {
        var purged = Status(Purged, Start, MongoObjectId.NewObjectId());
        var staying = Status(Staying, Start.AddMinutes(minutesLater), MongoObjectId.NewObjectId(), Sleep);
        var span = Span(purged.LegacyId!, Start, Start.AddHours(1));
        await StoreAsync(purged, staying, span);

        (await PurgeAsync()).Should().Be(1);

        (await SpansAsync())[span.Id].DeletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task A_purge_plans_more_spans_than_a_generic_plan_hashes_and_judges_each_alone()
    {
        var rows = new List<object>();
        var taken = new List<Guid>();
        var kept = new List<Guid>();
        for (var i = 0; i < 24; i++)
        {
            var at = Start.AddMinutes(i * 10);
            var status = Status(Purged, at, MongoObjectId.NewObjectId());
            var span = Span(status.LegacyId!, at, at.AddMinutes(5));
            rows.AddRange([status, span]);
            if (i % 3 == 0)
                rows.Add(Status(Staying, at, MongoObjectId.NewObjectId()));
            (i % 3 == 0 ? kept : taken).Add(span.Id);
        }

        await StoreAsync([.. rows]);

        (await PurgeAsync()).Should().Be(taken.Count);

        var stored = await SpansAsync();
        stored.Values.Where(s => s.DeletedAt is null).Select(s => s.Id).Should().BeEquivalentTo(kept);
        stored.Values.Where(s => s.DeletedAt is not null).Select(s => s.Id).Should().BeEquivalentTo(taken);
    }

    /// <summary>
    /// A person's purge holds the override against a re-upload with its status, and a purge that allows a
    /// re-import lets both come back.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_uploaded_override_comes_back_after_a_purge_only_when_the_re_import_is_allowed(bool allowReimport)
    {
        var id = MongoObjectId.NewObjectId();
        await UploadAsync(id);
        (await SpansAsync()).Values.Should().ContainSingle().Which.Source.Should().Be(Device);

        var purge = await AuthenticatedClient.DeleteAsync(
            $"/api/v4/services/data-sources/{Purged}?allowReimport={allowReimport}");
        purge.StatusCode.Should().Be(HttpStatusCode.OK, await purge.Content.ReadAsStringAsync());
        (await SpansAsync()).Values.Should().ContainSingle().Which.DeletedAt.Should().NotBeNull();

        await UploadAsync(id);

        (await SpansAsync()).Values.Count(s => s.DeletedAt is null).Should().Be(allowReimport ? 1 : 0);
    }

    private Task UploadAsync(string id) => WithScopeAsync(sp =>
        sp.GetRequiredService<IDeviceStatusService>().CreateDeviceStatusesAsync(
            [
                new DeviceStatus
                {
                    Id = id,
                    Device = Device,
                    CreatedAt = Start.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                    Mills = new DateTimeOffset(Start).ToUnixTimeMilliseconds(),
                    OpenAps = new OpenApsStatus { Iob = new OpenApsIobData { Iob = 1.5 } },
                    Override = new OverrideStatus { Active = true, Name = "Exercise", Multiplier = 0.6 },
                },
            ],
            Purged));

    /// <summary>
    /// The purge of the demo data removes the override rows of the demo statuses, by the scope's purge and by the
    /// one a platform admin calls, and leaves what others gave.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_demo_purge_takes_the_override_its_status_opened_and_leaves_the_others(bool byPlatformAdmin)
    {
        var demo = Status(DataSources.DemoService, Start, MongoObjectId.NewObjectId());
        var relayed = Status(DataSources.DemoService, Start.AddHours(2), MongoObjectId.NewObjectId());
        var staying = Status(Staying, Start.AddHours(2), MongoObjectId.NewObjectId());
        var alsoTreatment = Status(DataSources.DemoService, Start.AddHours(4), MongoObjectId.NewObjectId());
        var own = Span(demo.LegacyId!, Start, Start.AddHours(1));
        var carried = Span(relayed.LegacyId!, Start.AddHours(2), Start.AddHours(3));
        var treatments = Span(alsoTreatment.LegacyId!, Start.AddHours(4), Start.AddHours(5), FromTreatment);
        await StoreAsync(demo, relayed, staying, alsoTreatment, own, carried, treatments);

        if (byPlatformAdmin)
        {
            await using var scope = Fixture.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IDemoDataPurge>()
                .PurgeTreatmentsAsync(Tenant, CancellationToken.None);
        }
        else
        {
            await WithScopeAsync(sp => sp.GetRequiredService<IDemoDataPurge>().PurgeAsync(CancellationToken.None));
        }

        var stored = await SpansAsync();
        stored.Keys.Should().BeEquivalentTo([carried.Id, treatments.Id]);
        stored[carried.Id].DeletedAt.Should().BeNull();
        stored[carried.Id].LegacyId.Should().Be(staying.LegacyId);
        stored[treatments.Id].LegacyId.Should().Be(treatments.LegacyId);
    }
}
