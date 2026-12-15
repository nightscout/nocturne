using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.Queries;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// An <c>Exercise</c> treatment is a span with a start and an end, never a note: Trio's is the override
/// it runs, any other is an Exercise span. Both are served back as the treatment they were uploaded as,
/// and both reach Loop Analysis.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentDecomposerExerciseTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private const long At = 1_780_000_000_000;
    private const long Minute = 60_000;

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly TestNocturneDbContextFactory _factory;
    private readonly AuditContext _audit = new()
    {
        SubjectId = Guid.Parse("00000000-0000-0000-0000-0000000000aa"),
        SubjectName = "owner@example.com",
        AuthType = "SessionCookie",
    };
    private readonly Mock<IStateSpanService> _stateSpans = new();
    private readonly List<StateSpan> _spans = [];

    public TreatmentDecomposerExerciseTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _factory = new TestNocturneDbContextFactory(_context);
        _stateSpans.BacksWith(_spans);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private TreatmentDecomposer Decomposer() =>
        TreatmentDecomposerDoubles.Stored(_factory, Mock.Of<IDuplicateLinker>(), _audit, stateSpans: _stateSpans.Object);

    private Task DecomposeAsync(Treatment treatment) => Decomposer().DecomposeOneAsync(treatment, WriteOrigin.Live);

    private static Treatment TrioExercise(double? duration = 30) => new()
    {
        EventType = "Exercise",
        Mills = At,
        DurationOnWire = duration,
        Notes = "Running",
        EnteredBy = "Trio",
    };

    private static Treatment CareportalExercise(double? duration = 45) => new()
    {
        Id = "careportal-1",
        EventType = "Exercise",
        Mills = At,
        DurationOnWire = duration,
        Notes = "Gym",
        EnteredBy = "Nightscout",
    };

    private static DateTime AtPlus(long minutes) => DateTimeOffset.FromUnixTimeMilliseconds(At + minutes * Minute).UtcDateTime;

    private static Treatment Served(StateSpan span)
    {
        var entity = StateSpanMapper.ToEntity(span);
        entity.Id = Guid.CreateVersion7();
        return LegacyTreatmentTables.StateSpanTables.Single(t => t.Category == span.Category)
            .Project(entity, CarbFoodIndex.Empty);
    }

    [Fact]
    public async Task ATrioExerciseIsStoredAsAnOverrideNamedByItsNotesAndRunningForItsDuration()
    {
        await DecomposeAsync(TrioExercise(30));

        var span = _spans.Should().ContainSingle().Subject;
        span.Category.Should().Be(StateSpanCategory.Override);
        span.OriginalId.Should().NotBeNullOrEmpty("Trio sends no id, so the decomposer keys the span");
        span.StartTimestamp.Should().Be(AtPlus(0));
        span.EndTimestamp.Should().Be(AtPlus(30));
        span.Metadata.TryReadString("name").Should().Be("Running");
        (await _context.Notes.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task ATrioExerciseWithNoDurationIsAnOpenOverride()
    {
        await DecomposeAsync(TrioExercise(duration: null));

        _spans.Should().ContainSingle().Which.EndTimestamp.Should().BeNull();
    }

    [Fact]
    public async Task AnyOtherExerciseIsStoredAsAnExerciseSpanKeepingItsNotes()
    {
        await DecomposeAsync(CareportalExercise(45));

        var span = _spans.Should().ContainSingle().Subject;
        span.Category.Should().Be(StateSpanCategory.Exercise);
        span.OriginalId.Should().Be("careportal-1");
        span.StartTimestamp.Should().Be(AtPlus(0));
        span.EndTimestamp.Should().Be(AtPlus(45));
        span.Metadata.TryReadString("notes").Should().Be("Gym");
        (await _context.Notes.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task AnExerciseWithNoDurationEndsWhereItStartsRatherThanRunningOn()
    {
        await DecomposeAsync(CareportalExercise(duration: null));

        _spans.Should().ContainSingle().Which.EndTimestamp.Should().Be(AtPlus(0));
    }

    [Fact]
    public async Task ATrioExerciseIsServedAsTheTreatmentItWasUploadedAs()
    {
        await DecomposeAsync(TrioExercise(43200));

        var served = Served(_spans.Single());

        served.EventType.Should().Be("Exercise");
        served.Duration.Should().Be(43200);
        served.Notes.Should().Be("Running");
        served.EnteredBy.Should().Be("Trio");
        served.LegacyId.Should().Be(_spans.Single().OriginalId);
        served.Mills.Should().Be(At);
        served.RawTimestamp.Should().BeNull("Trio sent none, and an override's own fallback would add one");
    }

    [Fact]
    public async Task AnotherExerciseIsServedAsTheTreatmentItWasUploadedAs()
    {
        await DecomposeAsync(CareportalExercise(45));

        var served = Served(_spans.Single());

        served.EventType.Should().Be("Exercise");
        served.Duration.Should().Be(45);
        served.Notes.Should().Be("Gym");
        served.EnteredBy.Should().Be("Nightscout");
        served.LegacyId.Should().Be("careportal-1");
        served.Mills.Should().Be(At);
    }

    [Fact]
    public async Task AnExerciseUploadedWithNoDurationIsServedWithNoneAsNightscoutDoes()
    {
        await DecomposeAsync(CareportalExercise(duration: null));

        Served(_spans.Single()).Duration.Should().Be(0);
    }

    [Fact]
    public async Task ATemporaryOverrideIsStillServedAsOne()
    {
        await DecomposeAsync(new Treatment { Id = "o-1", EventType = "Temporary Override", Mills = At, DurationOnWire = 60, EnteredBy = "Loop" });

        var served = Served(_spans.Single());

        served.EventType.Should().Be("Temporary Override");
        served.RawTimestamp.Should().NotBeNull("an override with no uploaded timestamp is served one");
    }

    [Fact]
    public async Task AnOverrideIsServedWithEveryFieldItWasUploadedWith()
    {
        await DecomposeAsync(new Treatment
        {
            Id = "o-2",
            EventType = "Temporary Override",
            Mills = At,
            DurationOnWire = 60,
            EnteredBy = "Loop",
            Reason = "Running",
            ReasonDisplay = "Run",
            TargetTop = 140,
            TargetBottom = 120,
            InsulinNeedsScaleFactor = 0.8,
            DurationType = "finite",
        });

        _spans.Single().EndTimestamp = AtPlus(10);

        var served = Served(_spans.Single());

        served.Reason.Should().Be("Running");
        served.ReasonDisplay.Should().Be("Run");
        served.TargetTop.Should().Be(140);
        served.TargetBottom.Should().Be(120);
        served.InsulinNeedsScaleFactor.Should().Be(0.8);
        served.DurationType.Should().Be("finite");
        served.Duration.Should().Be(60);
        served.DurationIsUploaded.Should().BeTrue();
    }

    [Theory]
    [InlineData("indefinite", 0.0)]
    [InlineData("finite", 60.0)]
    public async Task AnOverrideWithNoUploadedDurationIsServedWithNoneWhenIndefiniteElseWithItsLength(string durationType, double? expected)
    {
        await DecomposeAsync(new Treatment
        {
            Id = "o-3",
            EventType = "Temporary Override",
            Mills = At,
            DurationOnWire = 60,
            EnteredBy = "Loop",
            DurationType = durationType,
        });
        var span = _spans.Single();
        span.Metadata!.Remove(StateSpanMetadataExtensions.UploadedDurationKey);

        var served = Served(span);

        served.Duration.Should().Be(expected);
        served.DurationIsUploaded.Should().BeFalse();
    }

    [Fact]
    public async Task ASpanWithNoUploadedDurationIsServedWithItsLength()
    {
        await DecomposeAsync(CareportalExercise(45));
        var span = _spans.Single();
        span.Metadata!.Remove(StateSpanMetadataExtensions.UploadedDurationKey);

        Served(span).Duration.Should().Be(45);
        Served(span).DurationIsUploaded.Should().BeFalse();
    }

    [Fact]
    public async Task AnUploadedDurationIsServedAsUploadedWhateverTheSpanLength()
    {
        await DecomposeAsync(CareportalExercise(45));
        var span = _spans.Single();
        span.EndTimestamp = AtPlus(10);

        var served = Served(span);

        served.Duration.Should().Be(45);
        served.DurationIsUploaded.Should().BeTrue();
    }

    [Fact]
    public async Task AnExerciseSpanIsMarkedAsWrittenFromATreatment()
    {
        await DecomposeAsync(CareportalExercise(45));

        _spans.Single().Metadata.IsFromTreatment().Should().BeTrue();
    }

    [Fact]
    public async Task OnlyAnExerciseSpanWithALegacyIdFromATreatmentIsServed()
    {
        await DecomposeAsync(CareportalExercise(45));
        var served = StateSpanMapper.ToEntity(_spans.Single());
        served.Id = Guid.CreateVersion7();
        served.TenantId = TenantId;
        var unkeyed = StateSpanMapper.ToEntity(_spans.Single());
        unkeyed.Id = Guid.CreateVersion7();
        unkeyed.TenantId = TenantId;
        unkeyed.LegacyId = null;
        _context.StateSpans.AddRange(served, unkeyed);
        await _context.SaveChangesAsync();
        var table = LegacyTreatmentTables.StateSpanTables.Single(t => t.Category == StateSpanCategory.Exercise);

        (await table.Rows(_context).Select(s => s.Id).ToListAsync()).Should().Equal(served.Id);
    }

    [Fact]
    public async Task AnExerciseResentAfterBeingStoredAsATempBasalLeavesNoTempBasal()
    {
        _context.TempBasals.Add(new TempBasalEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = "careportal-1",
            Timestamp = AtPlus(0),
            EndTimestamp = AtPlus(60),
            Rate = 1,
            Origin = "Manual",
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        await DecomposeAsync(CareportalExercise(45));

        (await _context.TempBasals.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task AnUpstreamEditOfAnExerciseRewritesItsSpan()
    {
        _stateSpans
            .Setup(s => s.RewriteFromUpstreamAsync("connector", It.IsAny<IReadOnlyList<StateSpan>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["careportal-1"]);

        var rewritten = await Decomposer().RepublishSpansAsync("connector", [CareportalExercise(45)], WriteOrigin.Live);

        rewritten.Should().ContainSingle();
        _stateSpans.Verify(s => s.RewriteFromUpstreamAsync(
            "connector",
            It.Is<IReadOnlyList<StateSpan>>(spans =>
                spans.Single().Category == StateSpanCategory.Exercise && spans.Single().OriginalId == "careportal-1"),
            It.IsAny<WriteOrigin>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AResendUnderTheSameIdMovesTheSpanInsteadOfAddingOne()
    {
        var upload = CareportalExercise(30);
        await DecomposeAsync(upload);
        upload.Duration = 90;

        await DecomposeAsync(upload);

        _spans.Should().ContainSingle().Which.EndTimestamp.Should().Be(AtPlus(90));
    }

    [Fact]
    public async Task AResentExerciseThatWasStoredAsANoteLeavesNoNote()
    {
        await DecomposeAsync(new Treatment { Id = "careportal-1", EventType = "Note", Mills = At, Notes = "Gym" });
        (await _context.Notes.CountAsync()).Should().Be(1);

        await DecomposeAsync(CareportalExercise(45));

        (await _context.Notes.CountAsync()).Should().Be(0);
        _spans.Should().ContainSingle().Which.Category.Should().Be(StateSpanCategory.Exercise);
    }

    [Fact]
    public async Task InvalidatingTheIdTombstonesTheSpan()
    {
        await DecomposeAsync(CareportalExercise());
        await StoreSpansAsync();

        var deleted = await Decomposer().InvalidateAsync(["careportal-1"], WriteOrigin.Live);

        deleted.Should().Be(1);
        (await _context.StateSpans.CountAsync()).Should().Be(0);
        (await _context.StateSpans.IgnoreQueryFilters().CountAsync(s => s.LegacyId == "careportal-1" && s.DeletedAt != null)).Should().Be(1);
    }

    [Fact]
    public async Task TriosDeleteByCreatedAtAndEventTypeFindsTheOverrideItUploadedAndTombstonesIt()
    {
        await DecomposeAsync(TrioUpload(43200));
        var served = Served(_spans.Single());
        await StoreSpansAsync();

        FindQuery.Parse(TriosDeleteFind).Matches(served).Should().BeTrue();
        var deleted = await Decomposer().InvalidateAsync([served.LegacyId!], WriteOrigin.Live);

        deleted.Should().Be(1);
        (await _context.StateSpans.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task AUploadOfTheRunAfterTriosDeleteLeavesExactlyOneLiveSpan()
    {
        await DecomposeAsync(TrioUpload(43200));
        var indefinite = Served(_spans.Single());
        await StoreSpansAsync();
        await Decomposer().InvalidateAsync([indefinite.LegacyId!], WriteOrigin.Live);

        await DecomposeAsync(TrioUpload(25));
        await StoreSpansAsync();

        var live = await _context.StateSpans.ToListAsync();
        live.Should().ContainSingle().Which.EndTimestamp.Should().Be(AtPlus(0).AddMilliseconds(TrioCreatedAtMillis) + TimeSpan.FromMinutes(25));
    }

    private const int TrioCreatedAtMillis = 123;

    private static string TriosCreatedAt =>
        DateTimeOffset.FromUnixTimeMilliseconds(At + TrioCreatedAtMillis).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    private static string TriosDeleteFind => $"find[created_at][$eq]={TriosCreatedAt}&find[eventType][$eq]=Exercise";

    private static Treatment TrioUpload(int duration) => JsonSerializer.Deserialize<Treatment>(
        $$"""{"duration":{{duration}},"eventType":"Exercise","created_at":"{{TriosCreatedAt}}","enteredBy":"Trio","notes":"Running"}""")!;

    private async Task StoreSpansAsync()
    {
        foreach (var span in _spans)
        {
            var entity = StateSpanMapper.ToEntity(span);
            entity.Id = Guid.CreateVersion7();
            entity.TenantId = TenantId;
            _context.StateSpans.Add(entity);
        }

        _spans.Clear();
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    [Fact]
    public async Task AnExerciseSpanOfTheActivityPathIsNotServedAsATreatment()
    {
        var activity = ActivityStateSpanMapper.ToStateSpan(new Activity { Id = "activity-1", Type = "exercise", Mills = At, Duration = 30 });
        var entity = StateSpanMapper.ToEntity(activity);
        entity.Id = Guid.CreateVersion7();
        entity.TenantId = TenantId;
        _context.StateSpans.Add(entity);
        await _context.SaveChangesAsync();
        var table = LegacyTreatmentTables.StateSpanTables.Single(t => t.Category == StateSpanCategory.Exercise);

        (await table.Rows(_context).CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task AnExerciseUploadReachesTheLoopAnalysisExerciseMask()
    {
        await DecomposeAsync(CareportalExercise(45));

        var sources = await MaskSourcesAsync(ExerciseMarks.None);

        sources.Exercise.Should().Equal(new MillsInterval(At, At + 45 * Minute));
    }

    [Fact]
    public async Task ATrioExerciseUploadReachesTheMaskByItsName_UntilThePersonOptsItsOverrideOut()
    {
        await DecomposeAsync(TrioExercise(30));
        var reading = ExerciseAdjustments.Read(_spans.Single(), At + 30 * Minute)!;

        reading.Identity.Name.Should().Be("Running");
        (await MaskSourcesAsync(ExerciseMarks.None)).Exercise
            .Should().Equal(new MillsInterval(At, At + 30 * Minute));
        (await MaskSourcesAsync(ExerciseMarks.Of([], [reading.Identity]))).Exercise.Should().BeEmpty();
    }

    private async Task<LoopAnalysisMaskSources> MaskSourcesAsync(ExerciseMarks marks)
    {
        var spans = _spans.GroupBy(s => s.Category).ToDictionary(g => g.Key, g => g.ToList());
        return LoopAnalysisService.MaskSources(
            spans, marks, [], await DeviceDateClockDoubles.Utc().ResolveAsync(CancellationToken.None),
            [], [], At + 24 * 60 * Minute);
    }
}
