using Nocturne.API.Services.Audit;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.ProfileActivations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// The recent path a catch-up hands activity below its cursor to. An activity is stored as a state
/// span, heart rate, step count or sleep session under its id. One nothing holds is written; one this
/// source holds is written again only when the source changed it since its rows were written.
/// </summary>
[Trait("Category", "Unit")]
public class RecentActivityPublishTests : IDisposable
{
    private const string Source = "nightscout-connector";
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid OtherTenantId = Guid.Parse("00000000-0000-0000-0000-000000000002");

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly Mock<IActivityService> _activities = new();
    private readonly List<Activity> _created = [];

    public RecentActivityPublishTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId).SeedTenant(OtherTenantId, "other");
        _context = _db.CreateContext();
        _activities
            .Setup(s => s.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<Activity>, WriteOrigin, CancellationToken>((batch, _, _) => _created.AddRange(batch))
            .ReturnsAsync((IEnumerable<Activity> batch, WriteOrigin _, CancellationToken _) => new BulkWrite<Activity>(batch.ToList(), 0));
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task Only_activities_nothing_stored_holds_are_written()
    {
        var now = DateTime.UtcNow;
        _context.StateSpans.Add(Span("act-span", deletedAt: null));
        _context.StateSpans.Add(Span("act-user-deleted", deletedAt: now));
        _context.StateSpans.Add(Span("act-swept", deletedAt: now));
        _context.HeartRates.Add(new HeartRateEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, OriginalId = "act-hr", Timestamp = now, Bpm = 70 });
        _context.StepCounts.Add(new StepCountEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, OriginalId = "act-steps", Timestamp = now, Metric = 500 });
        _context.SleepSessions.Add(new SleepSessionEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            OriginalId = "act-sleep",
            Source = ActivityStateSpanMapper.StoredSleepSessionSource,
            StartTime = now.AddHours(-8),
            EndTime = now,
            Type = "sleep",
            DetectionMethod = "manual",
        });
        _context.SleepSessions.Add(new SleepSessionEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            OriginalId = "act-sleep-deleted",
            Source = ActivityStateSpanMapper.StoredSleepSessionSource,
            StartTime = now.AddHours(-8),
            EndTime = now,
            Type = "sleep",
            DetectionMethod = "manual",
            DeletedAt = now,
        });
        await _context.SaveChangesAsync();
        MarkDeletedByUser(_context.StateSpans.IgnoreQueryFilters().Single(s => s.LegacyId == "act-user-deleted"));
        MarkDeletedByUser(_context.SleepSessions.IgnoreQueryFilters().Single(s => s.OriginalId == "act-sleep-deleted"));

        var written = await Publisher().PublishRecentActivityAsync(
            [
                Activity("act-span"), Activity("act-user-deleted"), Activity("act-swept"),
                Activity("act-hr"), Activity("act-steps"), Activity("act-sleep"), Activity("act-sleep-deleted"),
                Activity("act-late"), Activity(null), Activity(""),
            ],
            Source, WriteOrigin.Live);

        written.Should().Be(2);
        _created.Select(a => a.Id).Should().BeEquivalentTo(["act-swept", "act-late"],
            "a live row or a user tombstone holds the id; a system sweep does not");
        _created.Should().OnlyContain(a => a.DataSource == Source);
    }

    [Theory]
    [InlineData(WriteOrigin.Backfill)]
    [InlineData(WriteOrigin.Live)]
    public async Task The_write_carries_the_origin_it_is_given(WriteOrigin origin)
    {
        var written = await Publisher().PublishRecentActivityAsync([Activity("act-late")], Source, origin);

        written.Should().Be(1);
        _activities.Verify(
            s => s.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), origin, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Another_tenants_row_does_not_hold_the_id()
    {
        var other = Span("act-shared-id", deletedAt: null);
        other.TenantId = OtherTenantId;
        _context.StateSpans.Add(other);
        await _context.SaveChangesAsync();

        var written = await Publisher().PublishRecentActivityAsync([Activity("act-shared-id")], Source, WriteOrigin.Live);

        written.Should().Be(1);
        _created.Select(a => a.Id).Should().Equal("act-shared-id");
    }

    [Fact]
    public async Task Another_sources_sleep_session_does_not_hold_the_id()
    {
        var now = DateTime.UtcNow;
        _context.SleepSessions.Add(new SleepSessionEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            OriginalId = "act-shared-sleep-id",
            Source = "Apple",
            StartTime = now.AddHours(-8),
            EndTime = now,
            Type = "sleep",
            DetectionMethod = "manual",
        });
        await _context.SaveChangesAsync();

        var written = await Publisher().PublishRecentActivityAsync([Activity("act-shared-sleep-id")], Source, WriteOrigin.Live);

        written.Should().Be(1, "an activity's sleep session is keyed by its own source and the id");
        _created.Select(a => a.Id).Should().Equal("act-shared-sleep-id");
    }

    [Fact]
    public async Task Nothing_unheld_writes_nothing()
    {
        _context.StateSpans.Add(Span("act-span", deletedAt: null));
        await _context.SaveChangesAsync();

        var written = await Publisher().PublishRecentActivityAsync([Activity("act-span")], Source, WriteOrigin.Live);

        written.Should().Be(0);
        _activities.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_lookup_that_hits_a_defect_propagates_it_and_writes_nothing()
    {
        var publisher = Publisher();
        _context.Dispose();

        var act = () => publisher.PublishRecentActivityAsync([Activity("act-late")], Source, WriteOrigin.Live);

        await act.Should().ThrowAsync<ObjectDisposedException>();
        _activities.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Reports_what_the_write_stored_not_what_it_was_handed()
    {
        _activities
            .Setup(s => s.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Activity> batch, WriteOrigin _, CancellationToken _) => new BulkWrite<Activity>(batch.Take(1).ToList(), 0));

        var written = await Publisher().PublishRecentActivityAsync(
            [Activity("act-late-1"), Activity("act-late-2"), Activity("act-late-3")], Source, WriteOrigin.Live);

        written.Should().Be(1, "the other two were skipped by the write, e.g. as user-deleted");
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.StoreFailures), MemberType = typeof(StoreFailureTests))]
    public async Task A_write_that_hits_a_store_failure_reports_the_failure(Exception failure)
    {
        _activities
            .Setup(s => s.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var written = await Publisher().PublishRecentActivityAsync([Activity("act-late")], Source, WriteOrigin.Live);

        written.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.StoreFailures), MemberType = typeof(StoreFailureTests))]
    public async Task A_comparison_that_hits_a_store_failure_reports_the_failure_and_writes_nothing(Exception failure)
    {
        var keys = new Mock<IDecomposedActivityKeys>();
        keys.Setup(k => k.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var written = await Publisher(keys.Object).PublishRecentActivityAsync([Activity("act-late")], Source, WriteOrigin.Live);

        written.Should().BeNull();
        _activities.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task The_sources_stored_activity_is_read_and_deleted_by_id_and_each_delete_is_announced()
    {
        _context.StateSpans.Add(Span("act-gone", deletedAt: null));
        _context.HeartRates.Add(HeartRate("act-gone-hr", null));
        _context.HeartRates.Add(HeartRate("act-kept", null));
        await _context.SaveChangesAsync();
        var publisher = Publisher();

        (await publisher.GetStoredActivityIdsAsync(Source, DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddMinutes(1)))
            .Keys.Should().BeEquivalentTo(["act-gone", "act-gone-hr", "act-kept"]);
        (await publisher.DeleteActivityAsync(Source, new HashSet<string> { "act-gone", "act-gone-hr", "act-absent" }))
            .Should().Be(2);

        await using var read = _db.CreateContext();
        (await read.StateSpans.CountAsync()).Should().Be(0);
        (await read.HeartRates.Select(h => h.OriginalId).ToListAsync()).Should().Equal("act-kept");
        _activities.Verify(s => s.AnnounceDeletedAsync(It.Is<IEnumerable<string>>(ids =>
            ids.OrderBy(id => id).SequenceEqual(new[] { "act-gone", "act-gone-hr" }))), Times.Once);
    }

    [Fact]
    public async Task A_delete_that_finds_nothing_announces_nothing()
    {
        (await Publisher().DeleteActivityAsync(Source, new HashSet<string> { "act-absent" })).Should().Be(0);

        _activities.Verify(s => s.AnnounceDeletedAsync(It.IsAny<IEnumerable<string>>()), Times.Never);
    }

    [Theory]
    [MemberData(nameof(StoreFailureTests.Defects), MemberType = typeof(StoreFailureTests))]
    public async Task A_write_that_hits_a_defect_propagates_it(Exception defect)
    {
        _activities
            .Setup(s => s.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(defect);

        var act = () => Publisher().PublishRecentActivityAsync([Activity("act-late")], Source, WriteOrigin.Live);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(defect);
    }

    [Fact]
    public async Task An_activity_the_source_changed_since_its_rows_were_written_is_written_again()
    {
        _context.StateSpans.Add(Span("act-edited", deletedAt: null, Fingerprint(Activity("act-edited"))));
        await _context.SaveChangesAsync();
        var edited = Activity("act-edited");
        edited.Duration = 45;

        var written = await Publisher().PublishRecentActivityAsync([edited], Source, WriteOrigin.Live);

        written.Should().Be(1);
        _created.Should().ContainSingle().Which.Duration.Should().Be(45);
    }

    [Fact]
    public async Task An_activity_the_source_has_not_changed_is_not_written_again()
    {
        _context.StateSpans.Add(Span("act-same", deletedAt: null, Fingerprint(Activity("act-same"))));
        _context.HeartRates.Add(HeartRate("act-same", Fingerprint(Activity("act-same"))));
        await _context.SaveChangesAsync();

        var written = await Publisher().PublishRecentActivityAsync([Activity("act-same")], Source, WriteOrigin.Live);

        written.Should().Be(0);
        _activities.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task An_activity_whose_heart_rate_the_source_changed_is_written_again()
    {
        _context.HeartRates.Add(HeartRate("act-hr", "stale"));
        await _context.SaveChangesAsync();

        var written = await Publisher().PublishRecentActivityAsync([Activity("act-hr")], Source, WriteOrigin.Live);

        written.Should().Be(1);
        _created.Select(a => a.Id).Should().Equal("act-hr");
    }

    [Fact]
    public async Task Rows_without_a_fingerprint_take_the_activity_as_it_stands_and_keep_their_values()
    {
        _context.StateSpans.Add(Span("act-edited-here", deletedAt: null));
        await _context.SaveChangesAsync();

        var written = await Publisher().PublishRecentActivityAsync([Activity("act-edited-here")], Source, WriteOrigin.Live);

        written.Should().Be(0, "an edit made in Nocturne stays until the source changes the activity");
        _activities.VerifyNoOtherCalls();
        await using var read = _db.CreateContext();
        (await read.StateSpans.SingleAsync()).UpstreamFingerprint.Should().Be(Fingerprint(Activity("act-edited-here")));
    }

    [Fact]
    public async Task An_activity_only_another_source_holds_is_not_written()
    {
        var theirs = Span("act-theirs", deletedAt: null, "stale");
        theirs.Source = "uploader";
        _context.StateSpans.Add(theirs);
        await _context.SaveChangesAsync();

        var written = await Publisher().PublishRecentActivityAsync([Activity("act-theirs")], Source, WriteOrigin.Live);

        written.Should().Be(0);
        _activities.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_copy_returning_under_a_held_records_identifier_is_not_written()
    {
        _context.StateSpans.Add(Span("act-span", deletedAt: null));
        await _context.SaveChangesAsync();
        var copy = Activity("act-copy");
        copy.UpstreamIdentifier = "act-span";

        var written = await Publisher().PublishRecentActivityAsync([copy, Activity("act-new")], Source, WriteOrigin.Live);

        written.Should().Be(1);
        _created.Select(a => a.Id).Should().Equal("act-new");
    }

    private static string Fingerprint(Activity activity) => ActivityDecomposer.UpstreamFingerprint(activity);

    private static HeartRateEntity HeartRate(string originalId, string? fingerprint) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = TenantId,
        OriginalId = originalId,
        DataSource = Source,
        Timestamp = DateTime.UtcNow,
        Bpm = 70,
        UpstreamFingerprint = fingerprint,
    };

    private void MarkDeletedByUser(object row)
    {
        _context.Entry(row).Property("DeletedByUser").CurrentValue = true;
        _context.SaveChanges();
        _context.ChangeTracker.Clear();
    }

    private static StateSpanEntity Span(string originalId, DateTime? deletedAt, string? fingerprint = null) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = TenantId,
        Category = "Exercise",
        State = "exercise",
        StartTimestamp = DateTime.UtcNow.AddHours(-3),
        Source = Source,
        LegacyId = originalId,
        DeletedAt = deletedAt,
        UpstreamFingerprint = fingerprint,
    };

    private static Activity Activity(string? id) =>
        new() { Id = id, Type = "exercise", CreatedAt = "2026-03-01T09:00:00.000Z", Duration = 30 };

    private MetadataPublisher Publisher(IDecomposedActivityKeys? keys = null) => new(
        Mock.Of<IProfileWriteService>(),
        Mock.Of<IFoodService>(),
        Mock.Of<IConnectorFoodEntryService>(),
        _activities.Object,
        ActivityDecomposerDoubles.Build(),
        Mock.Of<IStateSpanService>(),
        Mock.Of<ISystemEventRepository>(),
        Mock.Of<INoteRepository>(),
        Mock.Of<IBodyWeightService>(),
        Mock.Of<IStepCountService>(),
        Mock.Of<IHeartRateService>(),
        Mock.Of<ISleepService>(),
        Mock.Of<ITenantOwnerResolver>(),
        new SettableTenantAccessor(),
        keys ?? new DecomposedActivityKeys(_context.AsFactory(), TimeProvider.System),
        Mock.Of<IProfileActivationRepository>(),
        ProfileActivationTestDeps.Writer(Mock.Of<IProfileActivationRepository>(), TempBasalTestDeps.NoReresolution()),
        Mock.Of<IBasalScheduleRepository>(),
        Mock.Of<ITherapySettingsRepository>(),
        TestAuditHorizon.NeverPurged(),
        new AuditContext(),
        new PublishSkipTally(),
        Mock.Of<IDocumentProcessingService>(), NullLogger<MetadataPublisher>.Instance);
}
