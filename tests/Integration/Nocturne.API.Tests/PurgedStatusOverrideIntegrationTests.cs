using System.Net;
using System.Reflection;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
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

    private static ApsSnapshotEntity Status(string source, DateTime at, string? key, string? overrideJson = Exercise, Guid? writer = null) => new()
    {
        Id = Guid.CreateVersion7(),
        CorrelationId = Guid.CreateVersion7(),
        DataSource = source,
        Device = Device,
        LegacyId = key,
        AidAlgorithm = "Loop",
        Timestamp = at,
        OverrideJson = overrideJson,
        WriterGrantId = writer,
    };

    private static StateSpanEntity Span(string key, DateTime from, DateTime? to, string? metadata = FromStatus, Guid? writer = null) => new()
    {
        Id = Guid.CreateVersion7(),
        Category = nameof(StateSpanCategory.Override),
        State = nameof(OverrideState.Custom),
        Source = Device,
        LegacyId = key,
        StartTimestamp = from,
        EndTimestamp = to,
        MetadataJson = metadata,
        WriterGrantId = writer,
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

    /// <summary>Purges <paramref name="source"/>, checking that the count shown before it is the count it deletes.</summary>
    private async Task<long> PurgeAsync(string source = Purged)
    {
        var shown = await WithScopeAsync(sp =>
            sp.GetRequiredService<ISourceOwnedDataReader>().CountsBySourceAsync(source, CancellationToken.None));
        var result = await WithScopeAsync(sp =>
            sp.GetRequiredService<IDataSourceService>().DeleteDataSourceDataAsync(source));

        result.Success.Should().BeTrue(result.Error);
        result.DeletedCounts.Should().BeEquivalentTo(shown);
        return result.DeletedCounts.GetValueOrDefault(SourceDataTypes.StateSpans);
    }

    /// <summary>The span is the source's own by its cut name, and the one its status opened.</summary>
    [Fact]
    public async Task A_purge_of_a_device_with_a_long_name_counts_its_override_once()
    {
        var device = Device.PadRight(80, 'x');
        var status = Status(device, Start, MongoObjectId.NewObjectId());
        status.Device = device;
        var span = Span(status.LegacyId!, Start, Start.AddHours(1));
        span.Source = StateSpan.StoredSource(device);
        await StoreAsync(status, span);

        (await PurgeAsync(device)).Should().Be(1);

        (await SpansAsync())[span.Id].DeletedAt.Should().NotBeNull();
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

    /// <summary>The span holds the device's name cut, and the staying status is there or not.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(5)]
    public async Task A_purge_judges_the_override_of_a_device_with_a_long_name_as_any_other(int? minutesLater)
    {
        var device = Device.PadRight(80, 'x');
        var purged = Status(Purged, Start, MongoObjectId.NewObjectId());
        purged.Device = device;
        var span = Span(purged.LegacyId!, Start, Start.AddHours(1));
        span.Source = StateSpan.StoredSource(device);
        await StoreAsync(purged, span);
        var staying = Status(Staying, Start.AddMinutes(minutesLater ?? 0), MongoObjectId.NewObjectId());
        staying.Device = device;
        if (minutesLater is not null)
            await StoreAsync(staying);

        (await PurgeAsync()).Should().Be(minutesLater is null ? 1 : 0);

        var stored = (await SpansAsync())[span.Id];
        (stored.DeletedAt is null).Should().Be(minutesLater is not null);
        if (minutesLater is not null)
            stored.LegacyId.Should().Be(staying.LegacyId);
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

    /// <summary>
    /// A connection's purge names the spans its credential wrote. One that a status of another connection carries is
    /// kept, and one that nothing carries goes.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task A_purge_of_a_connection_keeps_an_override_another_connections_status_carries(int minutesLater)
    {
        var (writer, other) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var purged = Status(Purged, Start, MongoObjectId.NewObjectId(), writer: writer);
        var staying = Status(Purged, Start.AddMinutes(minutesLater), MongoObjectId.NewObjectId(), writer: other);
        var alone = Status(Purged, Start.AddHours(2), MongoObjectId.NewObjectId(), writer: writer);
        var carried = Span(purged.LegacyId!, Start, Start.AddHours(1), writer: writer);
        var uncarried = Span(alone.LegacyId!, Start.AddHours(2), Start.AddHours(3), writer: writer);
        var treatments = Span(MongoObjectId.NewObjectId(), Start.AddHours(4), Start.AddHours(5), FromTreatment, writer);
        await StoreAsync(purged, staying, alone, carried, uncarried, treatments);

        (await PurgeWriterAsync(writer)).Should().Be(2);

        var stored = await SpansAsync();
        stored[carried.Id].DeletedAt.Should().BeNull();
        stored[carried.Id].LegacyId.Should().Be(staying.LegacyId);
        stored[carried.Id].StartTimestamp.Should().Be(staying.Timestamp);
        stored[uncarried.Id].DeletedAt.Should().NotBeNull();
        stored[treatments.Id].DeletedAt.Should().NotBeNull();
    }

    /// <summary>The span keeps the credential that first wrote it when the purge of a source moves it to another status.</summary>
    [Fact]
    public async Task A_purge_of_a_connection_keeps_an_override_an_earlier_purge_moved_to_another_connections_status()
    {
        var (writer, other) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var purged = Status(Purged, Start, MongoObjectId.NewObjectId(), writer: writer);
        var staying = Status(Staying, Start.AddMinutes(5), MongoObjectId.NewObjectId(), writer: other);
        var span = Span(purged.LegacyId!, Start, Start.AddHours(1), writer: writer);
        await StoreAsync(purged, staying, span);

        await PurgeAsync();
        (await PurgeWriterAsync(writer)).Should().Be(0);

        var kept = (await SpansAsync())[span.Id];
        kept.WriterGrantId.Should().Be(writer);
        kept.DeletedAt.Should().BeNull();
        kept.LegacyId.Should().Be(staying.LegacyId);

        (await PurgeWriterAsync(other)).Should().Be(1);
        (await SpansAsync())[span.Id].DeletedAt.Should().NotBeNull();
    }

    private async Task<long> PurgeWriterAsync(Guid writer)
    {
        var result = await WithScopeAsync(sp => sp.GetRequiredService<IDataSourceService>().DeleteWrittenDataAsync([writer]));
        result.Success.Should().BeTrue(result.Error);
        return result.DeletedCounts.GetValueOrDefault(SourceDataTypes.StateSpans);
    }

    [Fact]
    public async Task A_purge_keeps_an_open_override_a_later_status_carries_open()
    {
        var purged = Status(Purged, Start, MongoObjectId.NewObjectId());
        var staying = Status(Staying, Start.AddHours(3), MongoObjectId.NewObjectId());
        var span = Span(purged.LegacyId!, Start, null);
        await StoreAsync(purged, staying, span);

        (await PurgeAsync()).Should().Be(0);

        var kept = (await SpansAsync())[span.Id];
        kept.DeletedAt.Should().BeNull();
        kept.StartTimestamp.Should().Be(staying.Timestamp);
        kept.EndTimestamp.Should().BeNull();
    }

    /// <summary>A pump snapshot states no override, so its status does not hold one it did not open.</summary>
    [Fact]
    public async Task A_purge_takes_an_override_when_the_staying_status_of_its_time_has_only_a_pump_snapshot()
    {
        var purged = Status(Purged, Start, MongoObjectId.NewObjectId());
        var span = Span(purged.LegacyId!, Start, Start.AddHours(1));
        await StoreAsync(purged, span, new PumpSnapshotEntity
        {
            Id = Guid.CreateVersion7(),
            CorrelationId = Guid.CreateVersion7(),
            DataSource = Staying,
            Device = Device,
            LegacyId = MongoObjectId.NewObjectId(),
            Timestamp = Start,
        });

        (await PurgeAsync()).Should().Be(1);

        (await SpansAsync())[span.Id].DeletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task A_purge_takes_the_override_of_a_status_that_was_already_deleted()
    {
        var deleted = Status(Purged, Start, MongoObjectId.NewObjectId());
        deleted.DeletedAt = Start.AddHours(1);
        var live = Status(Purged, Start.AddHours(2), MongoObjectId.NewObjectId(), overrideJson: null);
        var span = Span(deleted.LegacyId!, Start, Start.AddHours(1));
        await StoreAsync(deleted, live, span);

        (await PurgeAsync()).Should().Be(1);

        (await SpansAsync())[span.Id].DeletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task A_purge_keeps_the_name_a_person_gave_an_override_another_status_carries()
    {
        var purged = Status(Purged, Start, MongoObjectId.NewObjectId());
        var staying = Status(Staying, Start, MongoObjectId.NewObjectId());
        var span = Span(purged.LegacyId!, Start, Start.AddHours(1), """{"collection":"devicestatus","name":"Run","multiplier":0.6}""");
        await StoreAsync(purged, staying, span);

        (await PurgeAsync()).Should().Be(0);

        var kept = (await SpansAsync())[span.Id];
        kept.DeletedAt.Should().BeNull();
        kept.LegacyId.Should().Be(staying.LegacyId);
        kept.MetadataJson.Should().Contain("Run");
    }

    /// <summary>
    /// Started later than the span that hides it, a copy would end that one, so it goes, although a later status
    /// carries it on.
    /// </summary>
    [Fact]
    public async Task A_purge_takes_a_hidden_override_and_leaves_the_one_shown()
    {
        var purged = Status(Purged, Start, MongoObjectId.NewObjectId());
        var staying = Status(Staying, Start.AddMinutes(5), MongoObjectId.NewObjectId());
        var hidden = Span(purged.LegacyId!, Start, null);
        var shown = Span(MongoObjectId.NewObjectId(), Start, null, """{"name":"Exercise","multiplier":0.6}""");
        shown.Source = "relay-of-another-source";
        await StoreAsync(purged, staying, hidden);
        await LinkAsync(shown, hidden);

        (await PurgeAsync()).Should().Be(1);

        var stored = await SpansAsync();
        stored[hidden.Id].DeletedAt.Should().NotBeNull();
        stored[shown.Id].DeletedAt.Should().BeNull();
        stored[shown.Id].EndTimestamp.Should().BeNull();
        stored[shown.Id].IsDuplicate.Should().BeFalse();
    }

    /// <summary>
    /// The treatment's copy of the override is of the purged side too and hides the status's. The override before
    /// ends where they start, and hides neither.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_purge_that_takes_the_treatment_copy_keeps_the_hidden_override_a_later_status_carries(
        bool byConnection, bool followsAnother)
    {
        var writer = Guid.CreateVersion7();
        var purged = Status(Purged, Start, MongoObjectId.NewObjectId(), writer: writer);
        var staying = Status(Staying, Start.AddMinutes(5), MongoObjectId.NewObjectId(), writer: Guid.CreateVersion7());
        var hidden = Span(purged.LegacyId!, Start, Start.AddHours(1), writer: writer);
        var treatments = Span(MongoObjectId.NewObjectId(), Start, Start.AddHours(1), FromTreatment, writer);
        treatments.Source = Purged;
        await StoreAsync(purged, staying, hidden);
        if (followsAnother)
        {
            var before = Span(MongoObjectId.NewObjectId(), Start.AddHours(-1), Start, """{"name":"Sleep"}""");
            before.Source = "person";
            await StoreAsync(before);
        }

        await LinkAsync(treatments, hidden);

        (byConnection ? await PurgeWriterAsync(writer) : await PurgeAsync()).Should().Be(1);

        var stored = await SpansAsync();
        stored[treatments.Id].DeletedAt.Should().NotBeNull();
        stored[hidden.Id].DeletedAt.Should().BeNull();
        stored[hidden.Id].IsDuplicate.Should().BeFalse();
        stored[hidden.Id].LegacyId.Should().Be(staying.LegacyId);
    }

    [Fact]
    public async Task A_purge_that_takes_the_treatment_copy_keeps_one_of_two_hidden_overrides()
    {
        const string secondDevice = "loop://second-phone";
        var first = Status(Purged, Start, MongoObjectId.NewObjectId());
        var second = Status(Purged, Start, MongoObjectId.NewObjectId());
        var firstStaying = Status(Staying, Start.AddMinutes(5), MongoObjectId.NewObjectId());
        var secondStaying = Status(Staying, Start.AddMinutes(5), MongoObjectId.NewObjectId());
        var firstSpan = Span(first.LegacyId!, Start, Start.AddHours(1));
        var secondSpan = Span(second.LegacyId!, Start, Start.AddHours(1));
        var treatments = Span(MongoObjectId.NewObjectId(), Start, Start.AddHours(1), FromTreatment);
        (second.Device, secondStaying.Device, secondSpan.Source) = (secondDevice, secondDevice, secondDevice);
        treatments.Source = Purged;
        await StoreAsync(first, second, firstStaying, secondStaying, firstSpan, secondSpan);
        await LinkAsync(treatments, firstSpan, secondSpan);

        (await PurgeAsync()).Should().Be(2);

        var stored = await SpansAsync();
        stored[treatments.Id].DeletedAt.Should().NotBeNull();
        new[] { stored[firstSpan.Id], stored[secondSpan.Id] }.Should().ContainSingle(s => s.DeletedAt == null)
            .Which.LegacyId.Should().BeOneOf(firstStaying.LegacyId, secondStaying.LegacyId);
    }

    private async Task LinkAsync(StateSpanEntity shown, params StateSpanEntity[] hidden)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        db.StateSpans.Add(shown);
        await DuplicateGroups.LinkAsync(db, RecordType.StateSpan, shown.Id, [.. hidden.Select(s => s.Id)]);
    }

    /// <summary>
    /// A person extended the first override over the second, which still runs. The staying status after both is within
    /// the second, so that one goes on and the first goes, although another staying status follows them.
    /// </summary>
    [Fact]
    public async Task A_purge_does_not_let_an_extended_override_end_the_one_that_runs()
    {
        var purged = Status(Purged, Start, MongoObjectId.NewObjectId());
        var purgedSecond = Status(Purged, Start.AddHours(1), MongoObjectId.NewObjectId(), Sleep);
        var staying = Status(Staying, Start.AddMinutes(125), MongoObjectId.NewObjectId(), Sleep);
        var stayingLater = Status(Staying, Start.AddMinutes(270), MongoObjectId.NewObjectId(), Sleep);
        var extended = Span(purged.LegacyId!, Start, Start.AddHours(4));
        var running = Span(
            purgedSecond.LegacyId!, purgedSecond.Timestamp, null, """{"collection":"devicestatus","name":"Sleep","multiplier":0.8}""");
        await StoreAsync(purged, purgedSecond, staying, stayingLater, extended, running);

        (await PurgeAsync()).Should().Be(1);

        var stored = await SpansAsync();
        stored[extended.Id].DeletedAt.Should().NotBeNull();
        stored[running.Id].DeletedAt.Should().BeNull();
        stored[running.Id].LegacyId.Should().Be(staying.LegacyId);
        stored[running.Id].StartTimestamp.Should().Be(staying.Timestamp);
        stored[running.Id].EndTimestamp.Should().BeNull();
    }

    /// <summary>The override a person started later has no status, so only its time shows that it covers one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_purge_does_not_move_an_override_into_the_time_of_one_a_person_started(bool ends)
    {
        var purged = Status(Purged, Start, MongoObjectId.NewObjectId());
        var covered = Status(Staying, Start.AddHours(2), MongoObjectId.NewObjectId());
        var after = Status(Staying, Start.AddMinutes(190), MongoObjectId.NewObjectId());
        var extended = Span(purged.LegacyId!, Start, Start.AddHours(4));
        var persons = Span(
            MongoObjectId.NewObjectId(), Start.AddHours(1), ends ? Start.AddHours(3) : null, """{"name":"Run"}""");
        persons.Source = "person";
        await StoreAsync(purged, covered, after, extended, persons);

        (await PurgeAsync()).Should().Be(ends ? 0 : 1);

        var stored = await SpansAsync();
        stored[persons.Id].DeletedAt.Should().BeNull();
        stored[persons.Id].EndTimestamp.Should().Be(persons.EndTimestamp);
        (stored[extended.Id].DeletedAt is null).Should().Be(ends);
        if (ends)
        {
            stored[extended.Id].LegacyId.Should().Be(after.LegacyId);
            stored[extended.Id].StartTimestamp.Should().Be(after.Timestamp);
        }
    }

    /// <summary>
    /// The purge takes the shown copy of the later override, and two hidden copies of it stay. One of them is shown
    /// after the purge, so the override still covers its time.
    /// </summary>
    [Fact]
    public async Task A_purge_does_not_let_an_extended_override_end_one_whose_shown_copy_it_takes()
    {
        var laterStart = Start.AddHours(1);
        var purged = Status(Purged, Start, MongoObjectId.NewObjectId());
        var opener = Status(Staying, laterStart, MongoObjectId.NewObjectId(), Sleep);
        var next = Status(Staying, laterStart.AddMinutes(5), MongoObjectId.NewObjectId(), Sleep);
        var extended = Span(purged.LegacyId!, Start, Start.AddHours(4));
        var running = Span(opener.LegacyId!, laterStart, null);
        var otherRelays = Span(MongoObjectId.NewObjectId(), laterStart, null);
        otherRelays.Source = "relay-of-another-source";
        var treatments = Span(MongoObjectId.NewObjectId(), laterStart, null, FromTreatment);
        treatments.Source = Purged;
        await StoreAsync(purged, opener, next, extended, running, otherRelays);
        await LinkAsync(treatments, running, otherRelays);

        (await PurgeAsync()).Should().Be(2);

        var stored = await SpansAsync();
        stored[treatments.Id].DeletedAt.Should().NotBeNull();
        stored[extended.Id].DeletedAt.Should().NotBeNull();
        stored[running.Id].DeletedAt.Should().BeNull();
        stored[running.Id].LegacyId.Should().Be(opener.LegacyId);
        stored[running.Id].EndTimestamp.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_purge_keeps_the_open_one_of_two_overrides_that_start_together(bool closedHasLowerId)
    {
        var closedStatus = Status(Purged, Start, MongoObjectId.NewObjectId());
        var openStatus = Status(Purged, Start, MongoObjectId.NewObjectId(), Sleep);
        var next = Status(Staying, Start.AddMinutes(5), MongoObjectId.NewObjectId(), Sleep);
        var afterClosed = Status(Staying, Start.AddMinutes(65), MongoObjectId.NewObjectId(), Sleep);
        var closed = Span(closedStatus.LegacyId!, Start, Start.AddHours(1));
        var open = Span(openStatus.LegacyId!, Start, null);
        Guid[] ids = [.. new[] { closed.Id, open.Id }.Order()];
        (closed.Id, open.Id) = closedHasLowerId ? (ids[0], ids[1]) : (ids[1], ids[0]);
        await StoreAsync(closedStatus, openStatus, next, afterClosed, closed, open);

        (await PurgeAsync()).Should().Be(1);

        var stored = await SpansAsync();
        stored[closed.Id].DeletedAt.Should().NotBeNull();
        stored[open.Id].DeletedAt.Should().BeNull();
        stored[open.Id].LegacyId.Should().Be(next.LegacyId);
        stored[open.Id].EndTimestamp.Should().BeNull();
    }

    /// <summary>
    /// A person extended the purged source's override over a staying status that has a span of its own. The extended
    /// span cannot take that status's key. It goes on from the first staying status that the other span does not
    /// cover, or goes when there is none, and the spans after it are judged as well.
    /// </summary>
    [Theory]
    [InlineData(40, 45, 45)]
    [InlineData(40, 40, 40)]
    [InlineData(40, null, null)]
    [InlineData(null, 45, null)]
    public async Task A_purge_does_not_give_an_override_the_key_of_a_status_with_a_span_of_its_own(
        int? ownEndsAt, int? laterStatusAt, int? expectedStart)
    {
        var purged = Status(Purged, Start, MongoObjectId.NewObjectId());
        var staying = Status(Staying, Start.AddMinutes(20), MongoObjectId.NewObjectId(), Sleep);
        var extended = Span(purged.LegacyId!, Start, Start.AddHours(1));
        var own = Span(
            staying.LegacyId!, staying.Timestamp, ownEndsAt is { } end ? Start.AddMinutes(end) : null,
            """{"collection":"devicestatus","name":"Sleep","multiplier":0.8}""");
        // A span that starts later would end an open one, so it is stored before that.
        var secondAt = Start.AddHours(ownEndsAt is null ? -3 : 3);
        var purgedSecond = Status(Purged, secondAt, MongoObjectId.NewObjectId());
        var stayingSecond = Status(Staying, secondAt.AddMinutes(5), MongoObjectId.NewObjectId());
        var second = Span(purgedSecond.LegacyId!, purgedSecond.Timestamp, purgedSecond.Timestamp.AddHours(1));
        await StoreAsync(purged, staying, extended, own, purgedSecond, stayingSecond, second);
        ApsSnapshotEntity? later = null;
        if (laterStatusAt is { } at)
        {
            later = Status(Staying, Start.AddMinutes(at), MongoObjectId.NewObjectId());
            await StoreAsync(later);
        }

        (await PurgeAsync()).Should().Be(expectedStart is null ? 1 : 0);

        var stored = await SpansAsync();
        stored[own.Id].DeletedAt.Should().BeNull();
        stored[own.Id].LegacyId.Should().Be(staying.LegacyId);
        stored[own.Id].EndTimestamp.Should().Be(own.EndTimestamp);
        stored[second.Id].DeletedAt.Should().BeNull();
        stored[second.Id].LegacyId.Should().Be(stayingSecond.LegacyId);
        (stored[extended.Id].DeletedAt is null).Should().Be(expectedStart is not null);
        if (expectedStart is { } start)
        {
            stored[extended.Id].LegacyId.Should().Be(later!.LegacyId);
            stored[extended.Id].StartTimestamp.Should().Be(Start.AddMinutes(start));
            stored[extended.Id].EndTimestamp.Should().Be(extended.EndTimestamp);
        }
    }

    /// <summary>
    /// A purge that fails while it moves the spans leaves the statuses, so the same purge run again ends as one that
    /// did not fail.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_purge_that_fails_partway_can_be_run_again(bool demo)
    {
        var source = demo ? DataSources.DemoService : Purged;
        var rows = new List<object>();
        var carried = new List<(StateSpanEntity Span, string? Key)>();
        for (var i = 0; i < 3; i++)
        {
            var at = Start.AddHours(i);
            var status = Status(source, at, MongoObjectId.NewObjectId());
            var staying = Status(Staying, at.AddMinutes(5), MongoObjectId.NewObjectId());
            var span = Span(status.LegacyId!, at, at.AddMinutes(30));
            rows.AddRange([status, staying, span]);
            carried.Add((span, staying.LegacyId));
        }

        // The staying status reports another override at the span's start, so the span is judged and goes.
        var contested = Status(source, Start.AddHours(4), MongoObjectId.NewObjectId());
        var uncarried = Span(contested.LegacyId!, contested.Timestamp, contested.Timestamp.AddMinutes(30));
        rows.AddRange([contested, Status(Staying, contested.Timestamp, MongoObjectId.NewObjectId(), Sleep), uncarried]);
        await StoreAsync([.. rows]);

        var failed = () => WithScopeAsync(async sp =>
        {
            var moves = 0;
            var keeper = KeeperOver(sp, sp.GetRequiredService<IStateSpanService>(), method =>
            {
                if (method == nameof(IStateSpanService.UpdateStateSpanAsync) && ++moves == 2)
                    throw new InvalidOperationException("injected failure");
            });
            if (demo)
                await ActivatorUtilities.CreateInstance<DemoDataPurgeRepository>(sp, keeper).PurgeAsync(CancellationToken.None);
            else
                await ActivatorUtilities.CreateInstance<SourceOwnedDataRepository>(sp, keeper)
                    .SoftDeleteAsync(RecordSelector.ForSource(source), CancellationToken.None);
            return true;
        });
        await failed.Should().ThrowAsync<InvalidOperationException>().WithMessage("injected failure");

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.ApsSnapshots.CountAsync(a => a.DataSource == source)).Should().Be(4, "the statuses still name the spans");

        if (demo)
            await WithScopeAsync(sp => sp.GetRequiredService<IDemoDataPurge>().PurgeAsync(CancellationToken.None));
        else
            (await PurgeAsync()).Should().Be(1);

        var stored = await SpansAsync();
        foreach (var (span, key) in carried)
        {
            stored[span.Id].DeletedAt.Should().BeNull();
            stored[span.Id].LegacyId.Should().Be(key);
        }

        (stored.TryGetValue(uncarried.Id, out var left) && left.DeletedAt is null).Should().BeFalse();
    }

    /// <summary>
    /// The number of reads does not grow with the purged statuses inside an override, whether the staying status
    /// carries it or stands at its end.
    /// </summary>
    [Theory]
    [InlineData(299, 0)]
    [InlineData(300, 1)]
    public async Task The_count_before_a_purge_reads_past_the_purged_statuses_of_a_long_override_at_once(
        int stayingAtMinute, int expected)
    {
        var rows = new List<object>();
        for (var i = 0; i < 300; i++)
            rows.Add(Status(Purged, Start.AddMinutes(i), MongoObjectId.NewObjectId()));
        var span = Span(((ApsSnapshotEntity)rows[0]).LegacyId!, Start, Start.AddMinutes(300));
        rows.AddRange([Status(Staying, Start.AddMinutes(stayingAtMinute), MongoObjectId.NewObjectId()), span]);
        await StoreAsync([.. rows]);

        var reads = 0;
        var counts = await WithScopeAsync(sp =>
            ActivatorUtilities.CreateInstance<SourceOwnedDataRepository>(
                    sp, KeeperOver(sp, sp.GetRequiredService<IApsSnapshotRepository>(), _ => reads++))
                .CountsBySourceAsync(Purged, CancellationToken.None));

        counts.GetValueOrDefault(SourceDataTypes.StateSpans).Should().Be(expected);
        reads.Should().BeLessThanOrEqualTo(2);
    }

    /// <summary>The registered keeper, with <paramref name="before"/> told the name of each call it makes to <paramref name="dependency"/>.</summary>
    private static IStatusOverrideKeeper KeeperOver<T>(IServiceProvider sp, T dependency, Action<string> before)
        where T : class =>
        (IStatusOverrideKeeper)ActivatorUtilities.CreateInstance(
            sp, sp.GetRequiredService<IStatusOverrideKeeper>().GetType(), ObservedCalls<T>.Wrap(dependency, before));

    public class ObservedCalls<T> : DispatchProxy
        where T : class
    {
        private T _inner = null!;
        private Action<string> _before = null!;

        public static T Wrap(T inner, Action<string> before)
        {
            var proxy = Create<T, ObservedCalls<T>>();
            ((ObservedCalls<T>)(object)proxy)._inner = inner;
            ((ObservedCalls<T>)(object)proxy)._before = before;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            _before(method!.Name);
            return method.Invoke(_inner, args);
        }
    }
}
