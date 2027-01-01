using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.Health;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// A history-clamped writer re-sending a keyed record stored before its window updates that record as an
/// unclamped writer does. The unique index on the key spans the tenant, so an insert beside the row the
/// clamp hides would fail with 23505. The answer carries nothing the writer did not send. A record that would move
/// such a row into the window is refused, since the writer would then read what the row keeps.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class ClampedKeyedUpsertTests(RlsCompletenessFixture fx) : IAsyncLifetime
{
    private static readonly DateTime StoredCreatedAt = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    private ServiceProvider _provider = null!;
    private Guid _tenant;

    public async Task InitializeAsync()
    {
        _provider = TenantReaderData.BuildProvider(fx.AppConnectionString);
        _tenant = await TenantReaderData.SeedTenantAsync(fx, _provider);
    }

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task SystemEvent_StoredBeforeTheWindow_IsUpdatedInPlaceAndAnsweredAsSent()
    {
        var mills = new DateTimeOffset(DateTime.UtcNow.AddDays(-2)).ToUnixTimeMilliseconds();
        await SeedAsync(db => db.SystemEvents.Add(new SystemEventEntity
        {
            Id = Guid.CreateVersion7(),
            EventType = "Info",
            Category = "Pump",
            Description = "stored",
            Mills = mills,
            OriginalId = "event-hidden",
            CreatedAt = StoredCreatedAt,
        }));
        await using var scope = ClampedScope();
        var repository = new SystemEventRepository(Factory(scope));

        var answered = await repository.UpsertSystemEventAsync(new SystemEvent
        {
            EventType = SystemEventType.Alarm,
            Category = SystemEventCategory.Cgm,
            Description = "resent",
            Mills = mills,
            Source = "manual",
            OriginalId = "event-hidden",
        });

        answered.Id.Should().Be("event-hidden");
        answered.Description.Should().Be("resent");
        answered.CreatedAt.Should().BeNull("the stored creation time is not the writer's to read");
        await using var owner = await OwnerAsync();
        var row = await owner.SystemEvents.AsNoTracking().SingleAsync(e => e.OriginalId == "event-hidden");
        row.Description.Should().Be("resent");
        row.EventType.Should().Be("Alarm");
        row.CreatedAt.Should().Be(StoredCreatedAt);
    }

    [Fact]
    public async Task SystemEvent_StoredInsideTheWindow_AnswersAsItAlwaysDid()
    {
        var mills = new DateTimeOffset(DateTime.UtcNow.AddHours(-1)).ToUnixTimeMilliseconds();
        await SeedAsync(db => db.SystemEvents.Add(new SystemEventEntity
        {
            Id = Guid.CreateVersion7(),
            EventType = "Info",
            Category = "Pump",
            Mills = mills,
            OriginalId = "event-visible",
            CreatedAt = StoredCreatedAt,
        }));
        await using var scope = ClampedScope();
        var repository = new SystemEventRepository(Factory(scope));

        var answered = await repository.UpsertSystemEventAsync(new SystemEvent
        {
            EventType = SystemEventType.Info,
            Category = SystemEventCategory.Pump,
            Description = "resent",
            Mills = mills,
            OriginalId = "event-visible",
        });

        answered.CreatedAt.Should().Be(StoredCreatedAt);
        await using var owner = await OwnerAsync();
        (await owner.SystemEvents.CountAsync(e => e.OriginalId == "event-visible")).Should().Be(1);
    }

    [Fact]
    public async Task SystemEvent_NewKey_InsertsForAClampedWriter()
    {
        await using var scope = ClampedScope();
        var repository = new SystemEventRepository(Factory(scope));

        await repository.UpsertSystemEventAsync(new SystemEvent
        {
            EventType = SystemEventType.Info,
            Category = SystemEventCategory.Pump,
            Mills = new DateTimeOffset(DateTime.UtcNow.AddDays(-4)).ToUnixTimeMilliseconds(),
            OriginalId = "event-new",
        });

        await using var owner = await OwnerAsync();
        (await owner.SystemEvents.CountAsync(e => e.OriginalId == "event-new")).Should().Be(1);
    }

    [Fact]
    public async Task StateSpan_StoredBeforeTheWindow_IsUpdatedInPlaceAndAnsweredAsSent()
    {
        var now = DateTime.UtcNow;
        var successor = Guid.CreateVersion7();
        await SeedAsync(db => db.StateSpans.AddRange(
            new StateSpanEntity
            {
                Id = Guid.CreateVersion7(),
                Category = "Override",
                State = "stored",
                LegacyId = "span-hidden",
                StartTimestamp = now.AddDays(-5),
                EndTimestamp = now.AddDays(-3),
                SupersededById = successor,
            },
            new StateSpanEntity
            {
                Id = successor,
                Category = "Override",
                State = "open",
                StartTimestamp = now.AddDays(-3),
            }));
        DateTime storedCreatedAt;
        await using (var before = await OwnerAsync())
            storedCreatedAt = (await before.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == "span-hidden")).CreatedAt;
        await using var scope = ClampedScope();
        var repository = StateSpans(scope);

        var answered = await repository.UpsertStateSpanAsync(new StateSpan
        {
            Category = StateSpanCategory.Override,
            State = "resent",
            StartTimestamp = now.AddDays(-5),
            OriginalId = "span-hidden",
        }, WriteOrigin.Live);

        answered.Id.Should().Be("span-hidden");
        answered.State.Should().Be("resent");
        answered.SupersededById.Should().BeNull("the row's supersession is not the writer's to read");
        answered.EndTimestamp.Should().BeNull("the stored end is not the writer's to read");
        answered.CreatedAt.Should().NotBe(storedCreatedAt);
        await using var owner = await OwnerAsync();
        var row = await owner.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == "span-hidden");
        row.State.Should().Be("resent");
        row.SupersededById.Should().Be(successor, "the upload named no end, so the supersession stands");
        row.CreatedAt.Should().Be(storedCreatedAt);
    }

    [Fact]
    public async Task Activity_StoredBeforeTheWindow_KeepsItsLengthAndDoesNotAnswerIt()
    {
        var start = RecordTime.AtMillisecond(DateTime.UtcNow.AddDays(-5));
        await SeedAsync(db => db.StateSpans.Add(new StateSpanEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenant,
            LegacyId = "exercise-hidden",
            Category = nameof(StateSpanCategory.Exercise),
            State = "exercise",
            StartTimestamp = start,
            EndTimestamp = start.AddMinutes(45),
        }));
        await using var scope = ClampedScope();
        StateSpan Sent(string notes) => ActivityStateSpanMapper.ToStateSpan(
            new Activity { Id = "exercise-hidden", Type = "exercise", Mills = start.ToMills(), Notes = notes });

        var answered = await StateSpans(scope).CreateActivitiesAsStateSpansAsync([Sent("first"), Sent("second")], WriteOrigin.Live);

        answered.Select(span => ($"{span.Metadata!["notes"]}", span.EndTimestamp)).Should().Equal(("first", start), ("second", start));
        await using var owner = await OwnerAsync();
        var row = await owner.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == "exercise-hidden");
        row.EndTimestamp.Should().Be(start.AddMinutes(45));
        row.MetadataJson.Should().Contain("second");
    }

    [Fact]
    public async Task StateSpan_UserDeletedBeforeTheWindow_IsNotRecreatedOrRevealed()
    {
        var now = DateTime.UtcNow;
        await SeedAsync(db =>
        {
            var tombstone = new StateSpanEntity
            {
                Id = Guid.CreateVersion7(),
                Category = "Override",
                State = "deleted state",
                LegacyId = "span-deleted",
                StartTimestamp = now.AddDays(-5),
                EndTimestamp = now.AddDays(-4),
                DeletedAt = now.AddDays(-4),
            };
            db.StateSpans.Add(tombstone);
            db.Entry(tombstone).Property(NocturneDbContext.DeletedByUserProperty).CurrentValue = true;
        });
        await using var scope = ClampedScope();
        var repository = StateSpans(scope);

        var answered = (await repository.BulkUpsertAsync(
        [
            new StateSpan
            {
                Category = StateSpanCategory.Override, State = "resent", StartTimestamp = now.AddDays(-5),
                OriginalId = "span-deleted",
            },
        ], WriteOrigin.Live)).Single();

        answered.Outcome.Should().BeNull();
        answered.Span.State.Should().Be("resent", "the answer is the span as sent");
        await using var owner = await OwnerAsync();
        var rows = await owner.StateSpans.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.LegacyId == "span-deleted").ToListAsync();
        rows.Should().ContainSingle().Which.State.Should().Be("deleted state");
    }

    [Fact]
    public async Task BodyWeight_StoredBeforeTheWindow_IsUpdatedInPlaceAndAnsweredAsSent()
    {
        var mills = new DateTimeOffset(DateTime.UtcNow.AddDays(-3)).ToUnixTimeMilliseconds();
        await SeedAsync(db => db.BodyWeights.Add(new BodyWeightEntity
        {
            Id = Guid.CreateVersion7(),
            Mills = mills,
            WeightKg = 70,
            DataSource = "scale",
            SyncIdentifier = "weigh-in",
            CreatedAt = "stored creation time",
        }));
        await using var scope = ClampedScope();
        var repository = new BodyWeightRepository(Factory(scope), TimeProvider.System);

        var answered = await repository.UpsertAsync(
        [
            new BodyWeight { Mills = mills, WeightKg = 71, DataSource = "scale", SyncIdentifier = "weigh-in" },
        ]);

        answered.Should().ContainSingle().Which.WeightKg.Should().Be(71);
        answered[0].CreatedAt.Should().BeNull("the stored creation time is not the writer's to read");
        await using var owner = await OwnerAsync();
        var row = await owner.BodyWeights.AsNoTracking().SingleAsync(w => w.SyncIdentifier == "weigh-in");
        row.WeightKg.Should().Be(71);
        row.CreatedAt.Should().Be("stored creation time");
    }

    [Fact]
    public async Task HeartRate_StoredBeforeTheWindow_IsUpdatedInPlace()
    {
        var timestamp = DateTime.UtcNow.AddDays(-3);
        await SeedAsync(db => db.HeartRates.Add(new HeartRateEntity
        {
            Id = Guid.CreateVersion7(),
            Timestamp = timestamp,
            Bpm = 60,
            DataSource = "watch",
            SyncIdentifier = "beat",
        }));
        await using var scope = ClampedScope();
        var repository = new HeartRateRepository(Factory(scope), TimeProvider.System);

        var answered = await repository.UpsertAsync(
        [
            new HeartRate { Timestamp = timestamp, Bpm = 90, DataSource = "watch", SyncIdentifier = "beat" },
        ]);

        answered.Should().ContainSingle().Which.Bpm.Should().Be(90);
        await using var owner = await OwnerAsync();
        (await owner.HeartRates.AsNoTracking().SingleAsync(h => h.SyncIdentifier == "beat")).Bpm.Should().Be(90);
    }

    [Fact]
    public async Task ActivityHealthSeries_StoredBeforeTheWindow_IsUpdatedInPlace()
    {
        var timestamp = DateTime.UtcNow.AddDays(-3);
        await SeedAsync(db => db.StepCounts.Add(new StepCountEntity
        {
            Id = Guid.CreateVersion7(),
            Timestamp = timestamp,
            Metric = 100,
            DataSource = "watch",
            SyncIdentifier = "stride",
        }));
        await using var scope = ClampedScope();
        var repository = new ActivityRecordRepository(Factory(scope), TimeProvider.System);

        var written = await repository.WriteHealthSeriesAsync(
            [], [(0, new StepCount { Timestamp = timestamp, Metric = 250, DataSource = "watch", SyncIdentifier = "stride" })]);

        written.StepCountWrites.Updated.Should().ContainSingle();
        await using var owner = await OwnerAsync();
        (await owner.StepCounts.AsNoTracking().SingleAsync(s => s.SyncIdentifier == "stride")).Metric.Should().Be(250);
    }

    /// <summary>
    /// The system deleted the row the id names, and another row was stored with its sync key since. Only the unique
    /// index of PostgreSQL shows that bringing the first back fails.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ADeletedRow_StaysWhenALiveRowHasItsSyncKey(bool clamped, bool byActivity)
    {
        const string id = "a0000000000000000000000a";
        var timestamp = DateTime.UtcNow.AddDays(-3);
        var live = Guid.CreateVersion7();
        await SeedAsync(db => db.HeartRates.AddRange(
            new HeartRateEntity
            {
                Id = Guid.CreateVersion7(),
                Timestamp = timestamp,
                Bpm = 60,
                OriginalId = id,
                DataSource = "watch",
                SyncIdentifier = "beat",
                DeletedAt = timestamp,
            },
            new HeartRateEntity
            {
                Id = live,
                Timestamp = timestamp,
                Bpm = 61,
                DataSource = "watch",
                SyncIdentifier = "beat",
            }));
        await using var scope = clamped ? ClampedScope() : UnclampedScope();
        var sent = new HeartRate { Id = id, Timestamp = timestamp, Bpm = 90 };

        var answered = await WriteAsync(scope, byActivity, sent, new HeartRate { Timestamp = timestamp, Bpm = 91 });

        answered.Select(h => h.Bpm).Should().BeEquivalentTo([90, 91]);
        if (clamped)
            answered.Should().NotContain(h => h.SyncIdentifier == "beat", "the stored key is not the writer's to read");
        await using var owner = await OwnerAsync();
        var rows = await owner.HeartRates.IgnoreQueryFilters().AsNoTracking().Where(h => h.SyncIdentifier == "beat").ToListAsync();
        rows.Select(h => (h.Bpm, h.DeletedAt is null)).Should().BeEquivalentTo([(60, false), (90, true)]);
        rows.Single(h => h.DeletedAt is null).Id.Should().Be(live);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ADeletedRowAndANewRowOfItsSyncKey_AreNotBothLiveAfterOneBatch(bool clamped, bool byActivity)
    {
        const string id = "a0000000000000000000000a";
        var timestamp = DateTime.UtcNow.AddDays(-3);
        await SeedAsync(db => db.HeartRates.Add(new HeartRateEntity
        {
            Id = Guid.CreateVersion7(),
            Timestamp = timestamp,
            Bpm = 60,
            OriginalId = id,
            DataSource = "watch",
            SyncIdentifier = "beat",
            DeletedAt = timestamp,
        }));
        await using var scope = clamped ? ClampedScope() : UnclampedScope();

        var answered = await WriteAsync(
            scope, byActivity,
            new HeartRate { Id = id, Timestamp = timestamp, Bpm = 90 },
            new HeartRate { Timestamp = timestamp, Bpm = 91, DataSource = "watch", SyncIdentifier = "beat" });

        answered.Should().ContainSingle().Which.Bpm.Should().Be(91);
        await using var owner = await OwnerAsync();
        var rows = await owner.HeartRates.IgnoreQueryFilters().AsNoTracking().Where(h => h.SyncIdentifier == "beat").ToListAsync();
        rows.Select(h => (h.Bpm, h.DeletedAt is null)).Should().BeEquivalentTo([(60, false), (91, true)]);
    }

    private static async Task<IReadOnlyList<HeartRate>> WriteAsync(AsyncServiceScope scope, bool byActivity, params HeartRate[] records)
    {
        if (!byActivity)
            return await new HeartRateRepository(Factory(scope), TimeProvider.System).UpsertAsync(records);

        var written = (await new ActivityRecordRepository(Factory(scope), TimeProvider.System).WriteHealthSeriesAsync(
            [.. records.Select((record, index) => (index, record))], [])).HeartRateWrites;
        return [.. written.Created.Concat(written.Updated).Concat(written.Unchanged).Select(w => w.Record)];
    }

    [Fact]
    public async Task SleepSession_StoredBeforeTheWindow_IsReplacedInPlaceAndAnsweredAsSent()
    {
        var start = DateTime.UtcNow.AddDays(-7);
        Guid storedId;
        await using (var unclamped = _provider.CreateAsyncScope())
        {
            TenantReaderData.Resolve(unclamped.ServiceProvider, _tenant);
            storedId = Guid.Parse((await new SleepSessionRepository(Factory(unclamped), time: TimeProvider.System).UpsertSessionAsync(
                Session(start, "sleep-hidden", createdAt: StoredCreatedAt))).Id!);
        }

        await using var scope = ClampedScope();
        var answered = await new SleepSessionRepository(Factory(scope), time: TimeProvider.System).UpsertSessionAsync(
            Session(start, "sleep-hidden", createdAt: null));

        answered.Id.Should().Be(storedId.ToString(), "a re-sync keeps the session's id");
        answered.CreatedAt.Should().NotBe(StoredCreatedAt, "the stored creation time is not the writer's to read");
        await using var read = await OwnerAsync();
        var row = await read.SleepSessions.AsNoTracking().SingleAsync(s => s.OriginalId == "sleep-hidden");
        row.Id.Should().Be(storedId);
        row.CreatedAt.Should().Be(StoredCreatedAt);
    }

    [Theory]
    [InlineData(ProfileActivationOrigin.Connector, null, true)]
    [InlineData(ProfileActivationOrigin.Uploader, "treatment", true)]
    [InlineData(ProfileActivationOrigin.Uploader, null, false)]
    public async Task ProfileActivation_StoredBeforeTheWindow_IsKnownByWhoWroteIt(
        ProfileActivationOrigin origin, string? legacyId, bool heldByAnother)
    {
        await SeedAsync(db => db.ProfileActivations.Add(ProfileActivationMapper.ToEntity(new ProfileActivation
        {
            Id = Guid.CreateVersion7(),
            Timestamp = DateTime.UtcNow.AddDays(-7),
            EndTimestamp = DateTime.UtcNow.AddDays(-6),
            Origin = origin,
            LegacyId = legacyId,
            DataSource = "pump-cloud",
            SyncIdentifier = "switch-1",
            BaseProfileName = "Weekday",
        })));
        await using var scope = ClampedScope();
        var repository = new ProfileActivationRepository(
            Factory(scope), Mock.Of<IAuditContext>(), NullLogger<ProfileActivationRepository>.Instance);

        (await repository.FindBySyncIdentifierAsync("pump-cloud", "switch-1")).Should().BeNull();
        (await repository.IsHeldByAnotherWriterAsync("pump-cloud", "switch-1")).Should().Be(heldByAnother);
        (await repository.IsHeldByAnotherWriterAsync("pump-cloud", "switch-2")).Should().BeFalse();
    }

    [Fact]
    public async Task SleepSession_StoredBeforeTheWindowAndAddressedById_KeepsItsSourceRecordAndAnswersTheOneSent()
    {
        var start = DateTime.UtcNow.AddDays(-7);
        Guid storedId;
        await using (var unclamped = _provider.CreateAsyncScope())
        {
            TenantReaderData.Resolve(unclamped.ServiceProvider, _tenant);
            var stored = Session(start, "sleep-of-a-watch", createdAt: StoredCreatedAt);
            stored.Source = SleepSource.Oura;
            storedId = Guid.Parse((await new SleepSessionRepository(Factory(unclamped), time: TimeProvider.System)
                .UpsertSessionAsync(stored)).Id!);
        }

        await using var scope = ClampedScope();
        var request = Session(start, "sent-original-id", createdAt: null);
        request.Id = storedId.ToString();
        request.Source = SleepSource.Manual;
        var answered = await new SleepSessionRepository(Factory(scope), time: TimeProvider.System).UpsertSessionAsync(request);

        answered.Source.Should().Be(SleepSource.Manual);
        answered.OriginalId.Should().Be("sent-original-id");
        await using var read = await OwnerAsync();
        var row = await read.SleepSessions.AsNoTracking().SingleAsync(s => s.Id == storedId);
        (row.Source, row.OriginalId).Should().Be((nameof(SleepSource.Oura), "sleep-of-a-watch"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SleepSession_StoredBeforeTheWindow_KeepsWhatIsNotTheWritersAndDoesNotAnswerIt(bool sentAsActivity)
    {
        var start = DateTime.UtcNow.AddDays(-7);
        await using (var unclamped = _provider.CreateAsyncScope())
        {
            TenantReaderData.Resolve(unclamped.ServiceProvider, _tenant);
            await new SleepSessionRepository(Factory(unclamped), time: TimeProvider.System).UpsertSessionAsync(
                Session(start, "sleep-edited", createdAt: null));
            await using var db = await Factory(unclamped).CreateAsync();
            var stored = await db.SleepSessions.SingleAsync(s => s.OriginalId == "sleep-edited");
            (stored.SleepScore, stored.EditedFields) = (12, sentAsActivity ? null : ["SleepScore", "Stages"]);
            db.SleepStages.Add(new SleepStageEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = _tenant,
                SleepSessionId = stored.Id,
                StartTime = start,
                EndTime = start.AddHours(1),
                Stage = "Deep",
            });
            await db.SaveChangesAsync();
        }

        await using var scope = ClampedScope();
        var sent = Session(start, "sleep-edited", createdAt: null);
        (sent.SentAsActivity, sent.SentWithoutLength, sent.EndTime) = (sentAsActivity, sentAsActivity, start.AddHours(9));
        var answered = await new SleepSessionRepository(Factory(scope), time: TimeProvider.System).UpsertSessionAsync(sent);

        (answered.SleepScore, answered.Stages, answered.EndTime)
            .Should().BeEquivalentTo(((short?)null, new List<SleepStageInterval>(), start.AddHours(9)));
        await using var read = await OwnerAsync();
        var row = await read.SleepSessions.AsNoTracking().Include(s => s.Stages).SingleAsync(s => s.OriginalId == "sleep-edited");
        row.SleepScore.Should().Be(12);
        (row.EndTime - row.StartTime).Should().Be(TimeSpan.FromHours(sentAsActivity ? 8 : 9));
        row.Stages.Should().ContainSingle();
    }

    [Fact]
    public async Task SleepSession_UserDeletedBeforeTheWindow_IsRefusedWithoutNamingTheStoredRow()
    {
        var start = DateTime.UtcNow.AddDays(-7);
        var storedId = Guid.CreateVersion7();
        await SeedAsync(db =>
        {
            var tombstone = new SleepSessionEntity
            {
                Id = storedId,
                TenantId = _tenant,
                OriginalId = "stored-original-id",
                Source = "StoredSource",
                StartTime = start,
                EndTime = start.AddHours(8),
                Type = "Overnight",
                DetectionMethod = "Auto",
                DeletedAt = DateTime.UtcNow.AddDays(-6),
            };
            db.SleepSessions.Add(tombstone);
            db.Entry(tombstone).Property(NocturneDbContext.DeletedByUserProperty).CurrentValue = true;
        });
        await using var scope = ClampedScope();
        var request = Session(start, "request-original-id", createdAt: null);
        request.Id = storedId.ToString();

        var refusal = (await FluentActions
            .Awaiting(() => new SleepSessionRepository(Factory(scope), time: TimeProvider.System).UpsertSessionAsync(request))
            .Should().ThrowAsync<RecreationBlockedException>()).Which;

        refusal.Message.Should().Contain("request-original-id").And.Contain("Fitbit");
        refusal.Message.Should().NotContain("stored-original-id").And.NotContain("StoredSource");
        await using var owner = await OwnerAsync();
        var rows = await owner.SleepSessions.IgnoreQueryFilters().AsNoTracking().Where(s => s.Id == storedId).ToListAsync();
        rows.Should().ContainSingle().Which.OriginalId.Should().Be("stored-original-id");
    }

    [Fact]
    public async Task StateSpan_HiddenRowEqualToTheUpload_AnswersUpdatedNotUnchanged()
    {
        var start = Truncated(DateTime.UtcNow.AddDays(-5));
        var end = Truncated(DateTime.UtcNow.AddDays(-3));
        await SeedAsync(db => db.StateSpans.Add(new StateSpanEntity
        {
            Id = Guid.CreateVersion7(),
            Category = "Override",
            State = "same",
            LegacyId = "span-same",
            StartTimestamp = start,
            EndTimestamp = end,
        }));
        StateSpan Upload() => new()
        {
            Category = StateSpanCategory.Override,
            State = "same",
            StartTimestamp = start,
            EndTimestamp = end,
            OriginalId = "span-same",
        };

        await using (var unclamped = _provider.CreateAsyncScope())
        {
            TenantReaderData.Resolve(unclamped.ServiceProvider, _tenant);
            (await StateSpans(unclamped).BulkUpsertAsync([Upload()], WriteOrigin.Live)).Single().Outcome
                .Should().Be(UpsertOutcome.Unchanged, "the control: a writer who can read the row is told it matches");
        }

        await using var scope = ClampedScope();
        (await StateSpans(scope).BulkUpsertAsync([Upload()], WriteOrigin.Live)).Single().Outcome
            .Should().Be(UpsertOutcome.Updated, "a clamped writer is not told whether a guess equals a row it cannot read");
    }

    [Fact]
    public async Task ActivityHealthSeries_HiddenRowEqualToTheUpload_AnswersUpdatedNotUnchanged()
    {
        var timestamp = Truncated(DateTime.UtcNow.AddDays(-3));
        await SeedAsync(db => db.StepCounts.Add(new StepCountEntity
        {
            Id = Guid.CreateVersion7(),
            Timestamp = timestamp,
            Metric = 100,
            DataSource = "watch",
            SyncIdentifier = "stride-same",
        }));
        (int, StepCount) Upload() =>
            (0, new StepCount { Timestamp = timestamp, Metric = 100, DataSource = "watch", SyncIdentifier = "stride-same" });

        await using (var unclamped = _provider.CreateAsyncScope())
        {
            TenantReaderData.Resolve(unclamped.ServiceProvider, _tenant);
            var control = await new ActivityRecordRepository(Factory(unclamped), TimeProvider.System)
                .WriteHealthSeriesAsync([], [Upload()]);
            control.StepCountWrites.Unchanged.Should().ContainSingle("the control: a writer who can read the row is told it matches");
        }

        await using var scope = ClampedScope();
        var written = await new ActivityRecordRepository(Factory(scope), TimeProvider.System)
            .WriteHealthSeriesAsync([], [Upload()]);

        written.StepCountWrites.Unchanged.Should().BeEmpty();
        written.StepCountWrites.Updated.Should().ContainSingle();
    }

    [Fact]
    public async Task HeartRate_ResentByAnIdStoredBeforeTheWindow_IsUpdatedInPlace()
    {
        var timestamp = DateTime.UtcNow.AddDays(-3);
        const string recordId = "glooko-heart-rate-1";
        await SeedAsync(db => db.HeartRates.Add(new HeartRateEntity
        {
            Id = RecordIdKey.ParseIdToGuid(recordId),
            Timestamp = timestamp,
            Bpm = 60,
        }));
        await using var scope = ClampedScope();
        var repository = new HeartRateRepository(Factory(scope), TimeProvider.System);

        var answered = await repository.UpsertAsync([new HeartRate { Id = recordId, Timestamp = timestamp, Bpm = 90 }]);

        answered.Should().ContainSingle().Which.Bpm.Should().Be(90);
        await using var owner = await OwnerAsync();
        var rows = await owner.HeartRates.AsNoTracking().ToListAsync();
        rows.Should().ContainSingle().Which.Bpm.Should().Be(90);
    }

    /// <summary>
    /// The sync key names a row before the window and the id one inside it: the hidden row is written, as an unclamped
    /// writer's would be, and the answer has nothing of what it held but its id.
    /// </summary>
    [Fact]
    public async Task HeartRate_WhoseKeysNameAHiddenAndAShownRow_WritesTheHiddenOneAndAnswersAsSent()
    {
        const string shownId = "a0000000000000000000000a";
        var hiddenId = Guid.CreateVersion7();
        await SeedAsync(db => db.HeartRates.AddRange(
            new HeartRateEntity { Id = hiddenId, Timestamp = DateTime.UtcNow.AddDays(-3), Bpm = 60, DataSource = "watch", SyncIdentifier = "beat" },
            new HeartRateEntity { Id = Guid.CreateVersion7(), Timestamp = DateTime.UtcNow.AddHours(-1), Bpm = 61, OriginalId = shownId }));
        await using var scope = ClampedScope();

        var written = await new ActivityRecordRepository(Factory(scope), TimeProvider.System).WriteHealthSeriesAsync(
            [(0, new HeartRate { Id = shownId, Timestamp = DateTime.UtcNow.AddDays(-3), Bpm = 90, DataSource = "watch", SyncIdentifier = "beat" })], []);

        written.HeartRateWrites.Updated.Should().ContainSingle().Which.Record.Id.Should().Be(hiddenId.ToString());
        await using var owner = await OwnerAsync();
        (await owner.HeartRates.AsNoTracking().OrderBy(h => h.Bpm).Select(h => h.Bpm).ToListAsync()).Should().Equal(61, 90);
    }

    [Fact]
    public async Task HeartRate_ResentByAnIdStoredBeforeTheWindow_IsNotToldWhichSourceStoredIt()
    {
        const string id = "a0000000000000000000000a";
        await SeedAsync(db => db.HeartRates.Add(new HeartRateEntity
        {
            Id = Guid.CreateVersion7(),
            OriginalId = id,
            Timestamp = DateTime.UtcNow.AddDays(-3),
            Bpm = 60,
            DataSource = "stored-source",
            SyncIdentifier = "stored-key",
        }));
        await using var scope = ClampedScope();
        HeartRate Reading() => new() { Id = id, Timestamp = DateTime.UtcNow.AddDays(-3), Bpm = 90 };

        var answered = await new HeartRateRepository(Factory(scope), TimeProvider.System).UpsertAsync([Reading()]);
        var written = await new ActivityRecordRepository(Factory(scope), TimeProvider.System).WriteHealthSeriesAsync([(0, Reading())], []);

        foreach (var record in answered.Concat(written.HeartRateWrites.Updated.Select(u => u.Record)))
            (record.Id, record.Bpm, record.DataSource, record.SyncIdentifier).Should().Be((id, 90, null, null));
        await using var owner = await OwnerAsync();
        var row = await owner.HeartRates.AsNoTracking().SingleAsync(h => h.OriginalId == HiddenId);
        (row.Bpm, row.DataSource, row.SyncIdentifier).Should().Be((90, "stored-source", "stored-key"));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ASleepSaveOverANightDeletedBeforeTheWindow_IsRefusedUnlessAnActivitysNightIsLiveThere(bool live, bool refused)
    {
        const string id = "a0000000000000000000000a";
        var start = DateTime.UtcNow.AddDays(-7);
        SleepSessionEntity Night(string source) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenant,
            OriginalId = id,
            Source = source,
            StartTime = start,
            EndTime = start.AddHours(8),
            Type = "Overnight",
            DetectionMethod = "Auto",
        };
        await SeedAsync(db =>
        {
            var deleted = Night("Oura");
            deleted.DeletedAt = start.AddDays(1);
            db.SleepSessions.Add(deleted);
            db.Entry(deleted).Property(NocturneDbContext.DeletedByUserProperty).CurrentValue = true;
            if (live)
                db.SleepSessions.Add(Night(ActivityStateSpanMapper.StoredSleepSessionSource));
        });
        await using var scope = ClampedScope();

        (await new ActivityRecordRepository(Factory(scope), TimeProvider.System).IsSleepDeletedByUserAsync(id)).Should().Be(refused);
    }

    private const string HiddenId = "a0000000000000000000000a";

    /// <summary>
    /// The record names a row stored before the window by its id alone, so the row would keep its source and sync key and
    /// the writer read them.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HeartRate_MovedIntoTheWindow_IsRefusedAndTheRestIsWritten(bool byActivity)
    {
        var stored = Truncated(DateTime.UtcNow.AddDays(-3));
        await SeedAsync(db => db.HeartRates.Add(new HeartRateEntity
        {
            Id = Guid.CreateVersion7(),
            OriginalId = HiddenId,
            Timestamp = stored,
            Bpm = 60,
            DataSource = "stored-source",
            SyncIdentifier = "stored-key",
        }));
        await using var scope = ClampedScope();
        HeartRate Moved(int bpm) => new() { Id = HiddenId, Timestamp = DateTime.UtcNow.AddHours(-1), Bpm = bpm };

        var answered = await WriteAsync(scope, byActivity, Moved(90), new HeartRate { Timestamp = DateTime.UtcNow.AddHours(-2), Bpm = 91 });

        answered.Should().ContainSingle().Which.Bpm.Should().Be(91);
        await using var owner = await OwnerAsync();
        var row = await owner.HeartRates.AsNoTracking().SingleAsync(h => h.OriginalId == HiddenId);
        (row.Bpm, row.Timestamp, row.DataSource, row.SyncIdentifier).Should().Be((60, stored, "stored-source", "stored-key"));
        (await new HeartRateRepository(Factory(scope), TimeProvider.System).GetNewestFirstAsync(10, 0))
            .Should().ContainSingle().Which.Bpm.Should().Be(91);
    }

    /// <summary>The refused record gives way to the one of its id that keeps the row where it is, whichever comes last.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HeartRate_MovedAndNotMovedInOneBatch_IsWrittenAsTheRecordThatIsNotRefused(bool movedLast)
    {
        var stored = Truncated(DateTime.UtcNow.AddDays(-3));
        await SeedAsync(db => db.HeartRates.Add(new HeartRateEntity
        {
            Id = Guid.CreateVersion7(),
            OriginalId = HiddenId,
            Timestamp = stored,
            Bpm = 60,
        }));
        await using var scope = ClampedScope();
        var moved = new HeartRate { Id = HiddenId, Timestamp = DateTime.UtcNow.AddHours(-1), Bpm = 90 };
        var kept = new HeartRate { Id = HiddenId, Timestamp = stored, Bpm = 91 };

        await WriteAsync(scope, byActivity: true, movedLast ? [kept, moved] : [moved, kept]);

        await using var owner = await OwnerAsync();
        var row = await owner.HeartRates.AsNoTracking().SingleAsync(h => h.OriginalId == HiddenId);
        (row.Bpm, row.Timestamp).Should().Be((91, stored));
    }

    /// <summary>A sync does not move a record from the time a person gave it, so there is no move to refuse.</summary>
    [Fact]
    public async Task HiddenRecords_AtATimeAPersonSet_AreSyncedAndStayBeforeTheWindow()
    {
        var stored = Truncated(DateTime.UtcNow.AddDays(-3));
        await SeedAsync(db =>
        {
            db.HeartRates.Add(new HeartRateEntity
            {
                Id = Guid.CreateVersion7(),
                OriginalId = HiddenId,
                Timestamp = stored,
                Bpm = 60,
                EditedFields = ["Timestamp"],
            });
            var night = SleepSessionMapper.ToEntity(Session(stored, "moved-by-a-person", createdAt: null), _tenant);
            night.EditedFields = ["Timestamp"];
            db.SleepSessions.Add(night);
        });
        await using var scope = ClampedScope();
        var now = DateTime.UtcNow;

        await new HeartRateRepository(Factory(scope), TimeProvider.System)
            .UpsertAsync([new HeartRate { Id = HiddenId, Timestamp = now.AddHours(-1), Bpm = 90 }]);
        await new SleepSessionRepository(Factory(scope), time: TimeProvider.System)
            .UpsertSessionAsync(Session(now.AddHours(-9), "moved-by-a-person", createdAt: null));

        await using var owner = await OwnerAsync();
        var row = await owner.HeartRates.AsNoTracking().SingleAsync(h => h.OriginalId == HiddenId);
        (row.Bpm, row.Timestamp).Should().Be((90, stored));
        (await owner.SleepSessions.AsNoTracking().SingleAsync(s => s.OriginalId == "moved-by-a-person")).StartTime.Should().Be(stored);
    }

    [Fact]
    public async Task HealthRecords_AloneAndMovedIntoTheWindow_AreRefused()
    {
        var before = DateTime.UtcNow.AddDays(-3);
        var bySyncKey = Guid.CreateVersion7();
        await SeedAsync(db =>
        {
            db.StepCounts.Add(new StepCountEntity { Id = Guid.CreateVersion7(), OriginalId = HiddenId, Timestamp = before, Metric = 100 });
            db.BodyWeights.Add(new BodyWeightEntity
            {
                Id = bySyncKey,
                Mills = before.ToMills(),
                WeightKg = 70,
                DataSource = "scale",
                SyncIdentifier = "weigh-in",
            });
        });
        await using var scope = ClampedScope();
        var now = DateTime.UtcNow;

        var steps = () => new StepCountRepository(Factory(scope), TimeProvider.System)
            .UpsertAsync([new StepCount { Id = HiddenId, Timestamp = now, Metric = 200 }]);
        var weight = () => new BodyWeightRepository(Factory(scope), TimeProvider.System)
            .UpsertAsync([new BodyWeight { Mills = now.ToMills(), WeightKg = 71, DataSource = "scale", SyncIdentifier = "weigh-in" }]);

        await steps.Should().ThrowAsync<HistoryClampRefusalException>();
        await weight.Should().ThrowAsync<HistoryClampRefusalException>();
        await using var owner = await OwnerAsync();
        (await owner.StepCounts.AsNoTracking().SingleAsync(c => c.OriginalId == HiddenId)).Metric.Should().Be(100);
        (await owner.BodyWeights.AsNoTracking().SingleAsync(w => w.Id == bySyncKey)).WeightKg.Should().Be(70);
    }

    [Fact]
    public async Task SystemEvent_StoredBeforeTheWindow_AnswersTheSourceSentAndNotTheOneStored()
    {
        var mills = DateTime.UtcNow.AddDays(-2).ToMills();
        await SeedAsync(db => db.SystemEvents.Add(HiddenEvent(mills)));
        await using var scope = ClampedScope();

        var answered = await new SystemEventRepository(Factory(scope)).UpsertSystemEventAsync(Event(mills, "resent"));

        answered.Source.Should().BeNull();
        await using var owner = await OwnerAsync();
        var row = await owner.SystemEvents.AsNoTracking().SingleAsync();
        (row.Source, row.Description).Should().Be(("stored-source", "resent"));
    }

    [Fact]
    public async Task SystemEvent_MovedIntoTheWindow_IsRefusedAndTheRestIsWritten()
    {
        var mills = DateTime.UtcNow.AddDays(-2).ToMills();
        await SeedAsync(db => db.SystemEvents.Add(HiddenEvent(mills)));
        await using var scope = ClampedScope();
        var repository = new SystemEventRepository(Factory(scope));
        var moved = Event(DateTime.UtcNow.ToMills(), "moved");
        var added = Event(DateTime.UtcNow.ToMills(), "added");
        added.OriginalId = "event-new";

        await repository.Awaiting(r => r.UpsertSystemEventAsync(moved)).Should().ThrowAsync<HistoryClampRefusalException>();
        await repository.Awaiting(r => r.UpdateStoredAsync([moved])).Should().ThrowAsync<HistoryClampRefusalException>();
        (await repository.BulkUpsertAsync([moved, added])).Should().Be(1);

        await using var owner = await OwnerAsync();
        (await owner.SystemEvents.AsNoTracking().OrderBy(e => e.Description).Select(e => e.Description).ToListAsync())
            .Should().Equal("added", "stored");
        (await owner.SystemEvents.AsNoTracking().SingleAsync(e => e.OriginalId == "event-hidden")).Mills.Should().Be(mills);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SystemEvent_DeletedBeforeTheWindow_ComesBackOnItsRowUnlessAPersonDeletedIt(bool byPerson)
    {
        var mills = DateTime.UtcNow.AddDays(-2).ToMills();
        await SeedAsync(db =>
        {
            var row = HiddenEvent(mills);
            row.DeletedAt = DateTime.UtcNow.AddDays(-1);
            db.SystemEvents.Add(row).Property<bool>("DeletedByUser").CurrentValue = byPerson;
        });
        await using var scope = ClampedScope();

        (await new SystemEventRepository(Factory(scope)).BulkUpsertAsync([Event(mills, "resent")])).Should().Be(byPerson ? 0 : 1);

        await using var owner = await OwnerAsync();
        (await owner.SystemEvents.Where(e => e.DeletedAt == null).Select(e => e.Description).ToListAsync())
            .Should().Equal(byPerson ? [] : ["resent"]);
    }

    private static SystemEventEntity HiddenEvent(long mills) => new()
    {
        Id = Guid.CreateVersion7(),
        EventType = "Info",
        Category = "Pump",
        Description = "stored",
        Mills = mills,
        OriginalId = "event-hidden",
        Source = "stored-source",
        CreatedAt = StoredCreatedAt,
    };

    private static SystemEvent Event(long mills, string description) => new()
    {
        EventType = SystemEventType.Info,
        Category = SystemEventCategory.Pump,
        Description = description,
        Mills = mills,
        OriginalId = "event-hidden",
    };

    /// <summary>The clamp reads the end of a night, so one that began before the window and ends in it is a move too.</summary>
    [Theory]
    [InlineData(-8)]
    [InlineData(-30)]
    public async Task SleepSession_MovedIntoTheWindow_IsRefused(int startHours)
    {
        var start = Truncated(DateTime.UtcNow.AddDays(-7));
        Guid storedId;
        await using (var unclamped = UnclampedScope())
        {
            var stored = Session(start, "sleep-of-a-watch", createdAt: StoredCreatedAt);
            stored.Source = SleepSource.Oura;
            storedId = Guid.Parse((await new SleepSessionRepository(Factory(unclamped), time: TimeProvider.System)
                .UpsertSessionAsync(stored)).Id!);
        }

        await using var scope = ClampedScope();
        var moved = Session(DateTime.UtcNow.AddHours(startHours), "sent-original-id", createdAt: null);
        moved.Id = storedId.ToString();

        await new SleepSessionRepository(Factory(scope), time: TimeProvider.System)
            .Awaiting(r => r.UpsertSessionAsync(moved)).Should().ThrowAsync<HistoryClampRefusalException>();

        await using var owner = await OwnerAsync();
        var row = await owner.SleepSessions.AsNoTracking().SingleAsync(s => s.Id == storedId);
        (row.StartTime, row.Source, row.OriginalId).Should().Be((start, nameof(SleepSource.Oura), "sleep-of-a-watch"));
    }

    [Fact]
    public async Task SleepSession_StoredBeforeTheWindow_IsNotAnsweredWithTheConnectorThatStoredIt()
    {
        var start = DateTime.UtcNow.AddDays(-7);
        Guid storedId;
        await using (var unclamped = UnclampedScope())
        {
            var stored = Session(start, "sleep-of-a-watch", createdAt: null);
            stored.DataSource = "stored-connector";
            storedId = Guid.Parse((await new SleepSessionRepository(Factory(unclamped), time: TimeProvider.System)
                .UpsertSessionAsync(stored)).Id!);
        }

        await using var scope = ClampedScope();
        var resent = Session(start, "sent-original-id", createdAt: null);
        resent.Id = storedId.ToString();

        (await new SleepSessionRepository(Factory(scope), time: TimeProvider.System).UpsertSessionAsync(resent))
            .DataSource.Should().BeNull();
        await using var owner = await OwnerAsync();
        (await owner.SleepSessions.AsNoTracking().SingleAsync(s => s.Id == storedId)).DataSource.Should().Be("stored-connector");
    }

    private static DateTime Truncated(DateTime value) =>
        new(value.Ticks - value.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);

    private static SleepSession Session(DateTime start, string originalId, DateTime? createdAt) => new()
    {
        StartTime = start,
        EndTime = start.AddHours(8),
        Type = SleepSessionType.Overnight,
        DetectionMethod = SleepDetectionMethod.Auto,
        Source = SleepSource.Fitbit,
        OriginalId = originalId,
        DurationMs = 28_800_000,
        TotalSleepMs = 25_200_000,
        CreatedAt = createdAt,
    };

    private static StateSpanRepository StateSpans(AsyncServiceScope scope) => new(
        Factory(scope), new Mock<IDuplicateLinker>().Object, new TestAuditActor(),
        NullLogger<StateSpanRepository>.Instance);

    private async Task SeedAsync(Action<NocturneDbContext> add)
    {
        await using var owner = await OwnerAsync();
        add(owner);
        await owner.SaveChangesAsync();
    }

    private ValueTask<NocturneDbContext> OwnerAsync() =>
        _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant);

    private AsyncServiceScope UnclampedScope()
    {
        var scope = _provider.CreateAsyncScope();
        TenantReaderData.Resolve(scope.ServiceProvider, _tenant);
        return scope;
    }

    private AsyncServiceScope ClampedScope()
    {
        var scope = UnclampedScope();
        scope.ServiceProvider.GetRequiredService<ICategoryReadContext>().ClampMemberHistory();
        return scope;
    }

    private static INocturneDbContextFactory Factory(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>();
}
