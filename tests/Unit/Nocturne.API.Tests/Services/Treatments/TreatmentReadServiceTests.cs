using Nocturne.API.Tests.TestDoubles;
using Nocturne.Tests.Shared.Logging;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Npgsql;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Contracts;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Treatments;

public class TreatmentReadServiceTests
{
    private const string StoredLoopId = "69f15fd2-8075-4deb-aea3-4352f455840d";

    private readonly Mock<IV4ToLegacyProjectionService> _projection = new Mock<IV4ToLegacyProjectionService>().AnswersNoDuplicateGroups();
    private readonly Mock<IPerTreatmentDecomposer> _decomposer = new Mock<IPerTreatmentDecomposer>().AnswersBatchPerTreatment();
    private readonly Mock<ITempBasalRepository> _tempBasalRepo = new();
    private readonly Mock<IBolusRepository> _bolusRepo = new();
    private readonly Mock<ICarbIntakeRepository> _carbIntakeRepo = new();
    private readonly Mock<IBGCheckRepository> _bgCheckRepo = new();
    private readonly Mock<INoteRepository> _noteRepo = new();
    private readonly Mock<IDeviceEventRepository> _deviceEventRepo = new();
    private readonly Mock<IBolusCalculationRepository> _bolusCalcRepo = new();
    private readonly TreatmentReadService _service;
    private readonly ListLogger<TreatmentReadService> _logs = new();

    public TreatmentReadServiceTests()
    {
        LegacyTreatmentRepositoryMockExtensions.AnswerServedIdsPerKey(
            _tempBasalRepo, _bolusRepo, _carbIntakeRepo, _bgCheckRepo, _noteRepo, _deviceEventRepo, _bolusCalcRepo);
        _projection.AnswersSpanIdsPerId().AnswersProjectedSpansPerId();
        _service = new TreatmentReadService(
            _projection.Object,
            _decomposer.Object,
            TestLegacyRepositories.Of(
                tempBasals: _tempBasalRepo.Object,
                boluses: _bolusRepo.Object,
                carbIntakes: _carbIntakeRepo.Object,
                bgChecks: _bgCheckRepo.Object,
                notes: _noteRepo.Object,
                deviceEvents: _deviceEventRepo.Object,
                bolusCalculations: _bolusCalcRepo.Object,
                profileActivations: new Mock<IProfileActivationRepository>().AnswersServedIdsPerKey<IProfileActivationRepository, ProfileActivation>().Object),
            Mock.Of<IStateSpanService>(),
            new NothingSentRecords(),
            _logs);
    }

    [Fact]
    public async Task QueryAsync_DelegatesToProjection()
    {
        var treatments = new List<Treatment>
        {
            new() { Id = "1", Mills = 1000 },
            new() { Id = "2", Mills = 2000 },
        };

        _projection.SetupWindowRead(treatments, range => range is { From: null, To: null, Limit: 10 });

        var result = await _service.QueryAsync(new TreatmentQuery { Count = 10 });

        result.Should().HaveCount(2);
        _projection.VerifyWindowRead(range => range is { From: null, To: null, Limit: 10 }, Times.Once());
    }

    [Fact]
    public async Task QueryAsync_AppliesSkipAndTake()
    {
        var treatments = new List<Treatment>
        {
            new() { Id = "1", Mills = 3000 },
            new() { Id = "2", Mills = 2000 },
            new() { Id = "3", Mills = 1000 },
        };

        _projection.SetupWindowRead(treatments, range => range is { From: null, To: null });

        var result = await _service.QueryAsync(new TreatmentQuery { Count = 1, Skip = 1 });

        result.Should().HaveCount(1);
        result[0].Id.Should().Be("2");
    }

    private void StoreHoldingTreatmentsAt(params long[] mills)
    {
        var all = mills.Select(m => new Treatment { Id = m.ToString(), Mills = m }).ToList();

        _projection.SetupWindowRead(
            range => (range.Descending ? all.OrderByDescending(t => t.Mills) : all.OrderBy(t => t.Mills))
                .Take(range.Limit)
                .ToList(),
            range => range is { From: null, To: null });
    }

    private List<long> ServeModifiedSince(IReadOnlyList<Treatment> all)
    {
        var cursors = new List<long>();
        _projection
            .Setup(p => p.GetProjectedTreatmentsModifiedSinceAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long cursor, int limit, CancellationToken _) =>
            {
                cursors.Add(cursor);
                return all.Where(t => t.SrvModified > cursor).OrderBy(t => t.SrvModified).Take(limit).ToList();
            });
        return cursors;
    }

    [Fact]
    public async Task QueryAsync_SrvModifiedAfterACursor_ReadsOnlyTheModifiedSincePages_AndNeverTheTimeWindow()
    {
        var all = Enumerable.Range(1, 1200)
            .Select(i => new Treatment { Id = i.ToString(), Mills = 5000 - i, SrvModified = 10_000 + i })
            .ToList();
        var cursors = ServeModifiedSince(all);

        var result = await _service.QueryAsync(new TreatmentQuery
        {
            Find = "find[srvModified][$gt]=10100",
            Count = 3,
            Skip = 1,
            ReverseResults = true,
            SortField = ReadSortField.SrvModified,
        });

        result.Select(t => t.SrvModified).Should().Equal(10_102L, 10_103L, 10_104L);
        cursors.Should().Equal(10_100L);
        _projection.VerifyWindowRead(null, Times.Never());
    }

    [Fact]
    public async Task QueryAsync_SrvModifiedOrderedPage_ResumesAcrossPagesWithoutLosingARecord()
    {
        var all = Enumerable.Range(1, 1200)
            .Select(i => new Treatment { Id = i.ToString(), Mills = 5000 - i, SrvModified = 10_000 + i })
            .ToList();
        ServeModifiedSince(all);

        var result = await _service.QueryAsync(new TreatmentQuery
        {
            Count = 1000,
            Skip = 100,
            ReverseResults = true,
            SortField = ReadSortField.SrvModified,
        });

        result.Select(t => t.SrvModified).Should().Equal(Enumerable.Range(101, 1000).Select(i => (long?)(10_000 + i)));
    }

    [Fact]
    public async Task QueryAsync_SrvModifiedAfterACursor_LeavesOutDeletedAndOrdersByTimeWhenAsked()
    {
        var all = new List<Treatment>
        {
            new() { Id = "a", Mills = 3000, SrvModified = 10_001 },
            new() { Id = "b", Mills = 1000, SrvModified = 10_002 },
            new() { Id = "gone", Mills = 2000, SrvModified = 10_003, IsValid = false },
        };
        ServeModifiedSince(all);

        var result = await _service.QueryAsync(new TreatmentQuery
        {
            Find = "find[srvModified][$gte]=10001",
            Count = 10,
            ReverseResults = true,
        });

        result.Select(t => t.Id).Should().Equal("b", "a");
    }

    [Fact]
    public async Task QueryAsync_SrvModifiedBesideAnotherFilter_KeepsTheTimeOrderedRead()
    {
        StoreHoldingTreatmentsAt(1000, 2000);

        await _service.QueryAsync(new TreatmentQuery
        {
            Find = "find[srvModified][$gt]=10100&find[eventType]=Note",
            Count = 2,
            ReverseResults = true,
            SortField = ReadSortField.SrvModified,
        });

        _projection.Verify(
            p => p.GetProjectedTreatmentsModifiedSinceAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task QueryAsync_ReverseResultsWithASmallLimit_ReturnsTheOldestTreatments()
    {
        StoreHoldingTreatmentsAt(1000, 2000, 3000, 4000, 5000);

        var result = await _service.QueryAsync(new TreatmentQuery { Count = 2, ReverseResults = true });

        result.Select(t => t.Mills).Should().Equal(1000, 2000);
    }

    [Fact]
    public async Task QueryAsync_ReverseResultsWithSkip_PagesFromTheOldestEnd()
    {
        StoreHoldingTreatmentsAt(1000, 2000, 3000, 4000, 5000);

        var result = await _service.QueryAsync(new TreatmentQuery { Count = 2, Skip = 2, ReverseResults = true });

        result.Select(t => t.Mills).Should().Equal(3000, 4000);
    }

    [Fact]
    public async Task QueryAsync_DescendingWithASmallLimit_ReturnsTheNewestTreatmentsNewestFirst()
    {
        StoreHoldingTreatmentsAt(1000, 2000, 3000, 4000, 5000);

        var result = await _service.QueryAsync(new TreatmentQuery { Count = 2 });

        result.Select(t => t.Mills).Should().Equal(5000, 4000);
    }

    [Fact]
    public async Task GetByIdAsync_WithGuid_SearchesV4Repos()
    {
        var id = Guid.NewGuid();
        var timestamp = DateTimeOffset.FromUnixTimeMilliseconds(1000).UtcDateTime;
        var bolus = new Bolus { Id = id, Timestamp = timestamp };
        var projected = new List<Treatment> { new() { Id = id.ToString(), Mills = 1000 } };

        _bolusRepo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(bolus);
        _projection
            .Setup(p => p.GetProjectedTreatmentsAtAsync(It.Is<IReadOnlyCollection<long>>(at => at.SequenceEqual(new[] { 1000L })), It.IsAny<CancellationToken>()))
            .ReturnsAsync(projected);

        var result = await _service.GetByIdAsync(id.ToString());

        result.Should().NotBeNull();
        result!.Id.Should().Be(id.ToString());
    }

    [Fact]
    public async Task GetByIdAsync_WithLegacyId_SearchesByLegacyId()
    {
        var legacyId = "abc123";
        var timestamp = DateTimeOffset.FromUnixTimeMilliseconds(1000).UtcDateTime;
        var bolus = new Bolus { Id = Guid.NewGuid(), Timestamp = timestamp, LegacyId = legacyId };
        var projected = new List<Treatment> { new() { Id = bolus.Id.ToString(), Mills = 1000 } };

        _bolusRepo.Setup(r => r.GetByLegacyIdAsync(legacyId, It.IsAny<CancellationToken>())).ReturnsAsync(bolus);
        _projection
            .Setup(p => p.GetProjectedTreatmentsAtAsync(It.Is<IReadOnlyCollection<long>>(at => at.SequenceEqual(new[] { 1000L })), It.IsAny<CancellationToken>()))
            .ReturnsAsync(projected);

        var result = await _service.GetByIdAsync(legacyId);

        result.Should().NotBeNull();
    }

    [Fact]
    public async Task GetByIdAsync_TempBasalWithNoCopy_LooksItsGroupUpOnce()
    {
        var tempBasal = new TempBasal
        {
            Id = Guid.CreateVersion7(),
            LegacyId = "loop-1",
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(1000).UtcDateTime,
            Rate = 1,
        };
        _tempBasalRepo.Setup(r => r.GetByLegacyIdAsync("loop-1", It.IsAny<CancellationToken>())).ReturnsAsync(tempBasal);

        var read = await _service.GetByIdAsync("loop-1");

        read!.Id.Should().Be(tempBasal.Id.ToString());
        read.Copies.Should().BeNull();
        _projection.Invocations.Should().ContainSingle()
            .Which.Method.Name.Should().Be(nameof(IV4ToLegacyProjectionService.GetServedGroupsAsync));
    }

    [Fact]
    public async Task GetByIdAsync_NotFound_ReturnsNull()
    {
        _bolusRepo.Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync((Bolus?)null);
        _carbIntakeRepo.Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync((CarbIntake?)null);
        _bgCheckRepo.Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync((BGCheck?)null);
        _noteRepo.Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync((Note?)null);
        _deviceEventRepo.Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync((DeviceEvent?)null);
        _bolusCalcRepo.Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync((BolusCalculation?)null);
        _tempBasalRepo.Setup(r => r.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync((TempBasal?)null);

        var result = await _service.GetByIdAsync(Guid.NewGuid().ToString());

        result.Should().BeNull();
    }

    [Fact]
    public async Task CreateAsync_DecomposesEachTreatment()
    {
        var treatment = new Treatment { Id = "t1", Mills = 1000, EventType = "Note", Notes = "test" };
        var decompositionResult = new DecompositionResult { CorrelationId = Guid.NewGuid() };
        decompositionResult.CreatedRecords.Add(new Note
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(1000).UtcDateTime
        });

        _decomposer
            .Setup(d => d.DecomposeAsync(treatment, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(decompositionResult);

        var result = await _service.CreateAsync([treatment], WriteOrigin.Live);

        result.Should().HaveCount(1);
        _decomposer.Verify(d => d.DecomposeAsync(treatment, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false, nameof(ITreatmentDecomposer.DecomposeBatchAsync))]
    [InlineData(true, nameof(ITreatmentDecomposer.EditBatchAsync))]
    public async Task CreateAsync_DecomposesAsTheModeAsks(bool edit, string expected)
    {
        var treatment = new Treatment { Id = "t1", Mills = 1000, EventType = "Note", Notes = "test" };
        _decomposer
            .Setup(d => d.DecomposeAsync(treatment, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DecompositionResult { CorrelationId = Guid.NewGuid() });

        await _service.CreateAsync(
            [treatment], WriteOrigin.Live, mode: edit ? TreatmentWriteMode.Edit : TreatmentWriteMode.Upload);

        _decomposer.Invocations
            .Where(i => i.Method.Name is nameof(ITreatmentDecomposer.DecomposeBatchAsync) or nameof(ITreatmentDecomposer.EditBatchAsync))
            .Select(i => i.Method.Name)
            .Should().Equal(expected);
    }

    [Fact]
    public async Task CreateAsync_WhenTheCallerCancelsDuringDecomposition_StopsTheBatchCarryingWhatWasStored()
    {
        var first = new Treatment { Id = "t1", Mills = 1000, EventType = "Note" };
        var canceled = new Treatment { Id = "t2", Mills = 2000, EventType = "Note" };
        var next = new Treatment { Id = "t3", Mills = 3000, EventType = "Note" };
        DecomposeAll(writes: true);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        FailOn(canceled, new OperationCanceledException(cts.Token));

        var act = () => _service.CreateAsync([first, canceled, next], WriteOrigin.Live, cts.Token);

        var failed = (await act.Should().ThrowAsync<TreatmentBatchFailedException>()).Which;
        failed.InnerException.Should().BeOfType<OperationCanceledException>();
        failed.Written.Select(t => t.Id).Should().Equal("t1");
        NeverDecomposed(next);
    }

    [Theory]
    [MemberData(nameof(TransientFailures))]
    public async Task CreateAsync_WhenATreatmentFailsTransiently_StopsTheBatchAndCarriesWhatWasStored(Exception failure)
    {
        var first = new Treatment { Id = "t1", Mills = 1000, EventType = "Note" };
        var bad = new Treatment { Id = "t2", Mills = 2000, EventType = "Note" };
        var last = new Treatment { Id = "t3", Mills = 3000, EventType = "Note" };
        DecomposeAll(skippedDeleted: 1, writes: true);
        FailOn(bad, failure);

        var act = () => _service.CreateAsync([first, bad, last], WriteOrigin.Live);

        var failed = (await act.Should().ThrowAsync<TreatmentBatchFailedException>()).Which;
        failed.FailedIndex.Should().Be(1);
        failed.InnerException.Should().BeSameAs(failure);
        failed.Written.Select(t => t.Id).Should().Equal("t1");
        failed.Written.SkippedDeleted.Should().Be(1);
        failed.Message.Should().Contain("1 treatment(s) were stored");
        NeverDecomposed(last);
    }

    [Fact]
    public async Task CreateAsync_WhenTheBatchStops_CarriesItsRefusalsAndNamesNoRefusedTreatment()
    {
        var first = new Treatment { Id = "t1", Mills = 1000, EventType = "Note" };
        var refused = new Treatment { Id = "t2", Mills = 2000, EventType = "Note" };
        var failing = new Treatment { Id = "t3", Mills = 3000, EventType = "Note" };
        DecomposeAll(writes: true);
        FailOn(refused, new TreatmentMappingException(new FormatException("bad date")));
        FailOn(failing, new NpgsqlException("connection broken"));

        var act = () => _service.CreateAsync([first, refused, failing], WriteOrigin.Live);

        var failed = (await act.Should().ThrowAsync<TreatmentBatchFailedException>()).Which;
        failed.Written.Rejected.Should().ContainSingle().Which.Index.Should().Be(1);
        failed.FailedIndex.Should().Be(2, "a treatment refused for its data stores nothing by design");
        failed.Written.Select(t => t.Id).Should().Equal("t1");
    }

    [Fact]
    public async Task CreateAsync_WhenTheBatchStopsAfterEveryTreatmentStored_NamesNone()
    {
        _decomposer
            .Setup(d => d.DecomposeBatchAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(),
                It.IsAny<TreatmentDecomposition?>()))
            .Returns((IReadOnlyList<Treatment> treatments, WriteOrigin _, CancellationToken _, TreatmentDecomposition? into) =>
            {
                var groups = treatments.Select(_ => Guid.CreateVersion7()).ToList();
                into!.Begin(groups);
                into.CreatedRecords.AddRange(groups.Select(g => new Note { Id = Guid.CreateVersion7(), CorrelationId = g }));
                throw new NpgsqlException("the span write timed out");
            });

        var act = () => _service.CreateAsync(
            [new Treatment { Id = "t1", Mills = 1000, EventType = "Note" }, new Treatment { Id = "t2", Mills = 2000, EventType = "Note" }],
            WriteOrigin.Live);

        var failed = (await act.Should().ThrowAsync<TreatmentBatchFailedException>()).Which;
        failed.FailedIndex.Should().BeNull();
        failed.Written.Select(t => t.Id).Should().Equal("t1", "t2");
        failed.Message.Should().Contain("no treatment left to store").And.Contain("2 treatment(s) were stored").And.Contain("0 refused");
    }

    public static TheoryData<Exception> TransientFailures() => new()
    {
        new NpgsqlException("connection broken"),
        new DbUpdateException("unique", new PostgresException("duplicate key", "ERROR", "ERROR", "23505")),
        new DbUpdateException("network", new InvalidOperationException("connection reset")),
        new DbUpdateException("our bug", new PostgresException("null value", "ERROR", "ERROR", "23502")),
        new DbUpdateException("our bug", new PostgresException("invalid input syntax", "ERROR", "ERROR", "22P02")),
    };

    [Theory]
    [MemberData(nameof(DeterministicFailures))]
    public async Task CreateAsync_WhenATreatmentCanNeverBeStored_RefusesItAndStoresTheRest(Exception failure, string reason)
    {
        var first = new Treatment { Id = "t1", Mills = 1000, EventType = "Note" };
        var bad = new Treatment { Id = "t2", Mills = 2000, EventType = "Note" };
        var last = new Treatment { Id = "t3", Mills = 3000, EventType = "Note" };
        DecomposeAll();
        FailOn(bad, failure);

        var written = await _service.CreateAsync([first, bad, last], WriteOrigin.Live);

        written.Select(t => t.Id).Should().Equal("t1", "t3");
        written.Rejected.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new BulkWriteRejection<Treatment>(1, bad, reason));
    }

    public static TheoryData<Exception, string> DeterministicFailures() => new()
    {
        {
            new DbUpdateException("too long", new PostgresException("value too long for type character varying(255)", "ERROR", "ERROR", "22001")),
            "A text value is longer than Nocturne can store; parts of the treatment may be stored"
        },
        {
            new DbUpdateException("out of range", new PostgresException("date/time field value out of range", "ERROR", "ERROR", "22008")),
            "A date or time is invalid or outside the range Nocturne can store; parts of the treatment may be stored"
        },
        {
            new TreatmentMappingException(new FormatException("bad date")),
            "A field of the treatment has a value Nocturne cannot read; parts of the treatment may be stored"
        },
    };

    [Fact]
    public async Task CreateAsync_WhenAnArgumentErrorComesFromOutsideTheMappingStep_DoesNotRefuseTheTreatment()
    {
        var bad = new Treatment { Id = "t1", Mills = 1000, EventType = "Note" };
        DecomposeAll();
        FailOn(bad, new ArgumentException("resolver bug"));

        var act = () => _service.CreateAsync([bad], WriteOrigin.Live);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task CreateAsync_ReportsEachStoredTreatmentAsItLands()
    {
        var first = new Treatment { Id = "t1", Mills = 1000, EventType = "Note" };
        var bad = new Treatment { Id = "t2", Mills = 2000, EventType = "Note" };
        var note = new Note { Id = Guid.CreateVersion7(), LegacyId = "t1" };
        var written = new DecompositionResult();
        written.CreatedRecords.Add(note);
        _decomposer
            .Setup(d => d.DecomposeAsync(first, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(written);
        FailOn(bad, new NotSupportedException());
        var stored = new List<StoredTreatment>();

        var act = () => _service.CreateAsync([first, bad], WriteOrigin.Live, CancellationToken.None, stored);

        await act.Should().ThrowAsync<NotSupportedException>();
        stored.Select(t => t.Created.Id).Should().Equal(note.Id.ToString());
    }

    /// <summary>
    /// A create whose decomposition updated a stored record rather than inserting one is reported
    /// as an update, so it is announced as one; one that inserted is not.
    /// </summary>
    [Fact]
    public async Task CreateAsync_ReportsATreatmentThatUpdatedAStoredRecordAsUpdated()
    {
        var resent = new Treatment { Id = "65a1b2c3d4e5f60718293a4b", Mills = 1000, EventType = "Note", Notes = "resent" };
        var fresh = new Treatment { Id = "65a1b2c3d4e5f60718293a4c", Mills = 2000, EventType = "Note", Notes = "fresh" };
        var resentResult = new DecompositionResult();
        resentResult.UpdatedRecords.Add(new Note { Id = Guid.CreateVersion7(), LegacyId = resent.Id });
        var freshResult = new DecompositionResult();
        freshResult.CreatedRecords.Add(new Note { Id = Guid.CreateVersion7(), LegacyId = fresh.Id });
        _decomposer
            .Setup(d => d.DecomposeAsync(resent, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(resentResult);
        _decomposer
            .Setup(d => d.DecomposeAsync(fresh, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(freshResult);
        var stored = new List<StoredTreatment>();

        await _service.CreateAsync([resent, fresh], WriteOrigin.Live, CancellationToken.None, stored);

        stored.Select(t => t.Updated).Should().Equal(true, false);
    }

    /// <summary>
    /// A treatment stored as a span (an override here) whose re-upload updated that span is reported
    /// updated. A pump resume that closed another treatment's suspension span created its own record,
    /// so it is not.
    /// </summary>
    [Fact]
    public async Task CreateAsync_ReportsATreatmentThatUpdatedItsOwnSpanAsUpdated()
    {
        var resentOverride = new Treatment { Id = "override-1", Mills = 1000, EventType = "Temporary Override", Duration = 30 };
        var resume = new Treatment { Id = "resume-1", Mills = 2000, EventType = "Pump Resume" };
        var overrideResult = new DecompositionResult();
        overrideResult.UpdatedRecords.Add(new StateSpan { Id = Guid.CreateVersion7().ToString(), OriginalId = resentOverride.Id });
        var resumeResult = new DecompositionResult();
        resumeResult.CreatedRecords.Add(new DeviceEvent { Id = Guid.CreateVersion7(), LegacyId = resume.Id });
        resumeResult.UpdatedRecords.Add(new StateSpan { Id = Guid.CreateVersion7().ToString(), OriginalId = "pump-suspended-tx:suspend-1" });
        _decomposer
            .Setup(d => d.DecomposeAsync(resentOverride, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(overrideResult);
        _decomposer
            .Setup(d => d.DecomposeAsync(resume, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(resumeResult);
        var stored = new List<StoredTreatment>();

        await _service.CreateAsync([resentOverride, resume], WriteOrigin.Live, CancellationToken.None, stored);

        stored.Select(t => t.Updated).Should().Equal(true, false);
    }

    [Fact]
    public async Task CreateAsync_DoesNotReportATreatmentTheUserDeletedAsStored()
    {
        DecomposeAll(skippedDeleted: 1);
        var stored = new List<StoredTreatment>();

        var created = await _service.CreateAsync(
            [new Treatment { Id = "t1", Mills = 1000, EventType = "Note" }], WriteOrigin.Live, CancellationToken.None, stored);

        created.Should().ContainSingle();
        created.SkippedDeleted.Should().Be(1);
        stored.Should().BeEmpty();
    }

    [Fact]
    public async Task CreateAsync_DecomposesUnderTheGivenOrigin()
    {
        DecomposeAll();

        await _service.CreateAsync([new Treatment { Id = "t1", Mills = 1000, EventType = "Note" }], WriteOrigin.Backfill);

        _decomposer.Verify(d => d.DecomposeAsync(It.IsAny<Treatment>(), WriteOrigin.Backfill, It.IsAny<CancellationToken>()), Times.Once);
    }

    public static TheoryData<Exception> ReadBackFailures => new()
    {
        new NpgsqlException("connection broken"),
        new RetryLimitExceededException("retries exhausted", new NpgsqlException("connection refused")),
    };

    [Theory]
    [MemberData(nameof(ReadBackFailures))]
    public async Task CreateAsync_WhenAStoredTreatmentCannotBeReadBack_CarriesItAsStored(Exception readFailure)
    {
        var first = new Treatment { Id = "t1", Mills = 1000, EventType = "Note" };
        var span = new Treatment { Id = "t2", Mills = 2000, EventType = "Temporary Target" };
        var last = new Treatment { Id = "t3", Mills = 3000, EventType = "Note" };
        DecomposeAll();
        var spanResult = new DecompositionResult { CorrelationId = Guid.NewGuid() };
        spanResult.CreatedRecords.Add(new StateSpan { OriginalId = "t2", Category = StateSpanCategory.TemporaryTarget });
        _decomposer
            .Setup(d => d.DecomposeAsync(span, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(spanResult);
        _projection
            .Setup(p => p.GetProjectedStateSpanTreatmentAsync("t2", It.IsAny<CancellationToken>()))
            .ThrowsAsync(readFailure);

        var act = () => _service.CreateAsync([first, span, last], WriteOrigin.Live);

        var failed = (await act.Should().ThrowAsync<TreatmentBatchFailedException>()).Which;
        failed.Written.Select(t => t.Id).Should().Equal("t1", "t2");
        failed.Message.Should().Contain("was stored but could not be read back");
        failed.FailedIndex.Should().Be(1);
        _logs.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task CreateAsync_WhenASpanCannotBeReadBack_NamesTheStoredTreatmentsBeforeItWithoutReading()
    {
        var first = new Treatment { Id = "t1", Mills = 1000, EventType = "Note" };
        var span = new Treatment { Id = "t2", Mills = 2000, EventType = "Temporary Target" };
        var last = new Treatment { Id = "t3", Mills = 3000, EventType = "Note" };
        DecomposeAll(writes: true);
        var noteId = Guid.CreateVersion7();
        var spanResult = new DecompositionResult { CorrelationId = Guid.NewGuid() };
        spanResult.CreatedRecords.Add(new StateSpan { OriginalId = "t2", Category = StateSpanCategory.TemporaryTarget });
        _decomposer
            .Setup(d => d.DecomposeAsync(first, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var written = new DecompositionResult { CorrelationId = Guid.NewGuid() };
                written.CreatedRecords.Add(new Note { Id = noteId, CorrelationId = written.CorrelationId });
                return written;
            });
        _decomposer
            .Setup(d => d.DecomposeAsync(span, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(spanResult);
        _projection
            .Setup(p => p.GetProjectedStateSpanTreatmentsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NpgsqlException("connection broken"));
        var stored = new List<StoredTreatment>();

        var act = () => _service.CreateAsync([first, span, last], WriteOrigin.Live, CancellationToken.None, stored);

        var failed = (await act.Should().ThrowAsync<TreatmentBatchFailedException>()).Which;
        failed.FailedIndex.Should().Be(1);
        failed.Written.Select(t => t.Id).Should().Equal(noteId.ToString(), "t2", "t3");
        stored.Should().HaveCount(3);
        stored[0].Should().BeOfType<StoredTreatment.Named>().Which.Created.Id.Should().Be(noteId.ToString());
        stored.Skip(1).Should().AllBeOfType<StoredTreatment.Unnamed>();
    }

    [Fact]
    public async Task CreateAsync_WhenTheStoreFailsPastItsRetries_EndsTheBatchAsFailed()
    {
        var treatment = new Treatment { Id = "t1", Mills = 1000, EventType = "Note" };
        _decomposer
            .Setup(d => d.DecomposeBatchAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(),
                It.IsAny<TreatmentDecomposition>()))
            .ThrowsAsync(new RetryLimitExceededException(
                "retries exhausted", new NpgsqlException("connection refused")));

        var act = () => _service.CreateAsync([treatment], WriteOrigin.Live);

        await act.Should().ThrowAsync<TreatmentBatchFailedException>();
    }

    [Fact]
    public async Task CreateAsync_WhenACancellationIsNotTheCallers_PropagatesIt()
    {
        var canceled = new OperationCanceledException();
        _decomposer
            .Setup(d => d.DecomposeBatchAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(),
                It.IsAny<TreatmentDecomposition>()))
            .ThrowsAsync(canceled);

        var act = () => _service.CreateAsync(
            [new Treatment { Id = "t1", Mills = 1000, EventType = "Note" }], WriteOrigin.Live);

        (await act.Should().ThrowAsync<OperationCanceledException>()).Which.Should().BeSameAs(canceled);
    }

    public static TheoryData<Exception> DefectsInABatch => new()
    {
        new InvalidOperationException("a second operation was started on this context"),
        new ObjectDisposedException("NocturneDbContext"),
        new TimeoutException("not the store's"),
        new NullReferenceException(),
    };

    [Theory]
    [MemberData(nameof(DefectsInABatch))]
    public async Task CreateAsync_WhenAWriteHitsADefect_PropagatesItInsteadOfEndingTheBatch(Exception defect)
    {
        var first = new Treatment { Id = "t1", Mills = 1000, EventType = "Note" };
        var bad = new Treatment { Id = "t2", Mills = 2000, EventType = "Note" };
        var last = new Treatment { Id = "t3", Mills = 3000, EventType = "Note" };
        DecomposeAll(writes: true);
        FailOn(bad, defect);

        var act = () => _service.CreateAsync([first, bad, last], WriteOrigin.Live);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(defect);
        NeverDecomposed(last);
    }

    [Theory]
    [MemberData(nameof(DefectsInABatch))]
    public async Task CreateAsync_WhenTheReadBackHitsADefect_PropagatesItInsteadOfEndingTheBatch(Exception defect)
    {
        var span = new Treatment { Id = "t1", Mills = 1000, EventType = "Temporary Target" };
        DecomposeAll();
        var spanResult = new DecompositionResult { CorrelationId = Guid.NewGuid() };
        spanResult.CreatedRecords.Add(new StateSpan { OriginalId = "t1", Category = StateSpanCategory.TemporaryTarget });
        _decomposer
            .Setup(d => d.DecomposeAsync(span, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(spanResult);
        _projection
            .Setup(p => p.GetProjectedStateSpanTreatmentAsync("t1", It.IsAny<CancellationToken>()))
            .ThrowsAsync(defect);
        _projection
            .Setup(p => p.GetProjectedStateSpanTreatmentsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(defect);

        var act = () => _service.CreateAsync([span], WriteOrigin.Live);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(defect);
    }

    [Fact]
    public async Task CreateAsync_WhenTheCallerCancelsTheReadBack_EndsTheBatchCarryingWhatWasStored()
    {
        var first = new Treatment { Id = "t1", Mills = 1000, EventType = "Note" };
        var span = new Treatment { Id = "t2", Mills = 2000, EventType = "Temporary Target" };
        DecomposeAll(writes: true);
        var spanResult = new DecompositionResult { CorrelationId = Guid.NewGuid() };
        spanResult.CreatedRecords.Add(new StateSpan { OriginalId = "t2", Category = StateSpanCategory.TemporaryTarget });
        _decomposer
            .Setup(d => d.DecomposeAsync(span, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(spanResult);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        _projection
            .Setup(p => p.GetProjectedStateSpanTreatmentsAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.Is<CancellationToken>(t => t.IsCancellationRequested)))
            .ThrowsAsync(new OperationCanceledException(cts.Token));

        var act = () => _service.CreateAsync([first, span], WriteOrigin.Live, cts.Token);

        var failed = (await act.Should().ThrowAsync<TreatmentBatchFailedException>()).Which;
        failed.InnerException.Should().BeOfType<OperationCanceledException>();
        failed.FailedIndex.Should().Be(1);
        failed.Written.Select(t => t.Id).Should().Contain("t2");
    }

    /// <summary>A row the write inserted and then wrote again was not there before it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateAsync_OfARowItInsertedAndThenLeftAsItWas_IsACreate(bool span)
    {
        var note = new Treatment { Id = "t1", Mills = 1000, EventType = span ? "Temporary Target" : "Note" };
        object row = span
            ? new StateSpan { RecordId = Guid.CreateVersion7(), OriginalId = "t1", Category = StateSpanCategory.TemporaryTarget }
            : new Note { Id = Guid.CreateVersion7() };
        var result = new DecompositionResult { CorrelationId = Guid.NewGuid() };
        result.CreatedRecords.Add(row);
        result.UnchangedRecords.Add(row);
        _decomposer
            .Setup(d => d.DecomposeAsync(note, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);
        var stored = new List<StoredTreatment>();

        await _service.CreateAsync([note], WriteOrigin.Live, CancellationToken.None, stored);

        stored.Should().ContainSingle().Which.Updated.Should().BeFalse();
    }

    /// <summary>Whatever ends a batch, a treatment that was stored before it is told of as an update.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateAsync_WhenTheReadOfItsSpansFails_KeepsWhichTreatmentsWereStoredBefore(bool storedBefore)
    {
        var span = new Treatment { Id = "t1", Mills = 1000, EventType = "Temporary Target" };
        var note = new Treatment { Id = "t2", Mills = 2000, EventType = "Note" };
        Writes(span, new StateSpan { OriginalId = "t1", Category = StateSpanCategory.TemporaryTarget }, storedBefore);
        Writes(note, new Note { Id = Guid.CreateVersion7() }, storedBefore);
        ReportingFailsWith(new NpgsqlException("connection broken"));
        var stored = new List<StoredTreatment>();

        var act = () => _service.CreateAsync([span, note], WriteOrigin.Live, CancellationToken.None, stored);

        await act.Should().ThrowAsync<TreatmentBatchFailedException>();
        stored.Select(s => s.Updated).Should().Equal(storedBefore, storedBefore);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task CreateAsync_WhenTheBatchHitsADefect_KeepsWhichTreatmentsWereStoredBefore(bool storedBefore, bool reportFails)
    {
        var (span, bad, _) = ABatchFailingAfterASpanWasWritten();
        Writes(span, new StateSpan { OriginalId = "t1", Category = StateSpanCategory.TemporaryTarget }, storedBefore);
        if (reportFails)
            ReportingFailsWith(new NpgsqlException("connection broken"));
        else
            _projection
                .Setup(p => p.GetProjectedStateSpanTreatmentsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<string, Treatment> { ["t1"] = new() { Id = Guid.CreateVersion7().ToString(), Mills = 1000 } });
        var stored = new List<StoredTreatment>();

        var act = () => _service.CreateAsync([span, bad], WriteOrigin.Live, CancellationToken.None, stored);

        await act.Should().ThrowAsync<NotSupportedException>();
        stored.Should().ContainSingle().Which.Updated.Should().Be(storedBefore);
        (stored[0] is StoredTreatment.Named).Should().Be(!reportFails);
    }

    private void Writes(Treatment treatment, object record, bool storedBefore)
    {
        var result = new DecompositionResult { CorrelationId = Guid.NewGuid() };
        (storedBefore ? result.UpdatedRecords : result.CreatedRecords).Add(record);
        _decomposer
            .Setup(d => d.DecomposeAsync(treatment, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);
    }

    [Fact]
    public async Task CreateAsync_WhenReportingWhatCommittedHitsAStoreFailure_ReportsTheTreatmentUnderItsSentId()
    {
        var (span, bad, unexpected) = ABatchFailingAfterASpanWasWritten();
        ReportingFailsWith(new NpgsqlException("connection broken"));
        var stored = new List<StoredTreatment>();

        var act = () => _service.CreateAsync([span, bad], WriteOrigin.Live, CancellationToken.None, stored);

        (await act.Should().ThrowAsync<NotSupportedException>()).Which.Should().BeSameAs(unexpected);
        stored.Should().ContainSingle().Which.Should().BeOfType<StoredTreatment.Unnamed>();
    }

    private (Treatment Span, Treatment Bad, NotSupportedException Unexpected) ABatchFailingAfterASpanWasWritten()
    {
        var span = new Treatment { Id = "t1", Mills = 1000, EventType = "Temporary Target" };
        var bad = new Treatment { Id = "t2", Mills = 2000, EventType = "Note" };
        DecomposeAll();
        var spanResult = new DecompositionResult { CorrelationId = Guid.NewGuid() };
        spanResult.CreatedRecords.Add(new StateSpan { OriginalId = "t1", Category = StateSpanCategory.TemporaryTarget });
        _decomposer
            .Setup(d => d.DecomposeAsync(span, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(spanResult);
        var unexpected = new NotSupportedException();
        FailOn(bad, unexpected);
        return (span, bad, unexpected);
    }

    private void ReportingFailsWith(Exception failure)
    {
        _projection
            .Setup(p => p.GetProjectedStateSpanTreatmentAsync("t1", It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        _projection
            .Setup(p => p.GetProjectedStateSpanTreatmentsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
    }

    public static TheoryData<Exception> ReportFailuresThatAreNotTheStores
    {
        get
        {
            var failures = new TheoryData<Exception> { new OperationCanceledException() };
            failures.Add(new InvalidOperationException("a second operation was started on this context"));
            failures.Add(new NullReferenceException());
            return failures;
        }
    }

    [Theory]
    [MemberData(nameof(ReportFailuresThatAreNotTheStores))]
    public async Task CreateAsync_WhenReportingWhatCommittedFailsOtherwise_SurfacesBothFailures(Exception reportFailure)
    {
        var (span, bad, unexpected) = ABatchFailingAfterASpanWasWritten();
        ReportingFailsWith(reportFailure);

        var act = () => _service.CreateAsync([span, bad], WriteOrigin.Live, CancellationToken.None, new List<StoredTreatment>());

        var failed = (await act.Should().ThrowAsync<AggregateException>()).Which;
        failed.Message.Should().StartWith("A failed batch of treatments could not report what it committed.");
        failed.InnerExceptions.Should().HaveCount(2);
        failed.InnerExceptions[0].Should().BeSameAs(unexpected);
        failed.InnerExceptions[1].Should().BeSameAs(reportFailure);
    }

    [Fact]
    public async Task CreateAsync_WhenTheBatchFails_DoesNotLogItBeforeRethrowingIt()
    {
        var (span, bad, unexpected) = ABatchFailingAfterASpanWasWritten();

        var act = () => _service.CreateAsync([span, bad], WriteOrigin.Live, CancellationToken.None, new List<StoredTreatment>());

        (await act.Should().ThrowAsync<NotSupportedException>()).Which.Should().BeSameAs(unexpected);
        _logs.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task CreateAsync_WhenAStoreFailureStopsTheBatch_DoesNotLogItItself()
    {
        var first = new Treatment { Id = "t1", Mills = 1000, EventType = "Note" };
        var failing = new Treatment { Id = "t2", Mills = 2000, EventType = "Note" };
        DecomposeAll(writes: true);
        FailOn(failing, new NpgsqlException("connection broken"));

        var act = () => _service.CreateAsync([first, failing], WriteOrigin.Live);

        await act.Should().ThrowAsync<TreatmentBatchFailedException>();
        _logs.Errors.Should().BeEmpty();
    }

    /// <param name="writes">Whether each treatment writes a record, so a batch that fails after it carries it as stored.</param>
    private void DecomposeAll(int skippedDeleted = 0, bool writes = false) =>
        _decomposer
            .Setup(d => d.DecomposeAsync(It.IsAny<Treatment>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var stored = new DecompositionResult { CorrelationId = Guid.NewGuid(), SkippedDeleted = skippedDeleted };
                if (writes)
                    stored.CreatedRecords.Add(new Note { Id = Guid.CreateVersion7(), CorrelationId = stored.CorrelationId });
                return stored;
            });

    private void FailOn(Treatment treatment, Exception failure) =>
        _decomposer
            .Setup(d => d.DecomposeAsync(treatment, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

    private void NeverDecomposed(Treatment treatment) =>
        _decomposer.Verify(
            d => d.DecomposeAsync(treatment, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);

    [Fact]
    public async Task DeleteAsync_ByStoredLegacyId_DeletesEverySiblingThroughThePipeline()
    {
        _bolusRepo
            .Setup(r => r.GetByLegacyIdAsync("t1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Bolus { Id = Guid.CreateVersion7(), LegacyId = "t1" });
        _decomposer
            .Setup(p => p.DeleteByLegacyIdAsync("t1", It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(3);

        var result = await _service.DeleteAsync("t1", findUpstreamCopies: false);

        result.Should().NotBeNull();
        _decomposer.Verify(p => p.DeleteByLegacyIdAsync("t1", It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DeleteAsync_NothingStoredUnderTheId_DeletesNothing()
    {
        var result = await _service.DeleteAsync("t1", findUpstreamCopies: false);

        result.Should().BeNull();
        _decomposer.Verify(
            p => p.DeleteByLegacyIdAsync(It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task CreateAsync_ReturnsTheIdReadsServeForTheStoredRecord()
    {
        var syncIdentifier = Guid.NewGuid().ToString().ToUpperInvariant();
        var treatment = new Treatment { Id = syncIdentifier, Mills = 1000, EventType = "Carb Correction", Carbs = 20 };
        var carb = new CarbIntake { Id = Guid.CreateVersion7(), LegacyId = syncIdentifier };
        var result = new DecompositionResult { CorrelationId = Guid.NewGuid() };
        result.CreatedRecords.Add(carb);
        _decomposer
            .Setup(d => d.DecomposeAsync(treatment, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

        var created = await _service.CreateAsync([treatment], WriteOrigin.Live);

        created.Should().ContainSingle().Which.Id.Should().Be(carb.Id.ToString());
        System.Text.Json.JsonSerializer.SerializeToElement(created[0]).GetProperty("_id").GetString()
            .Should().Be(MongoObjectId.FromGuid(carb.Id));
    }

    [Fact]
    public async Task CreateAsync_MealBolus_ReturnsTheBolusIdTheMealIsReadBackUnder()
    {
        var treatment = new Treatment { Id = "meal-1", Mills = 1000, EventType = "Meal Bolus", Insulin = 2, Carbs = 30, Notes = "lunch" };
        var bolus = new Bolus { Id = Guid.CreateVersion7(), LegacyId = "meal-1" };
        var result = new DecompositionResult { CorrelationId = Guid.NewGuid() };
        result.CreatedRecords.Add(new Note { Id = Guid.CreateVersion7(), LegacyId = "meal-1" });
        result.CreatedRecords.Add(new CarbIntake { Id = Guid.CreateVersion7(), LegacyId = "meal-1" });
        result.UpdatedRecords.Add(bolus);
        _decomposer
            .Setup(d => d.DecomposeAsync(treatment, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

        var created = await _service.CreateAsync([treatment], WriteOrigin.Live);

        created.Should().ContainSingle().Which.Id.Should().Be(bolus.Id.ToString());
    }

    [Fact]
    public async Task CreateAsync_NothingProjectedWritten_KeepsTheClientId()
    {
        var treatment = new Treatment { Id = "override-1", Mills = 1000, EventType = "Temporary Override" };
        var result = new DecompositionResult { CorrelationId = Guid.NewGuid() };
        result.CreatedRecords.Add(new StateSpan { Id = Guid.CreateVersion7().ToString(), OriginalId = "override-1" });
        _decomposer
            .Setup(d => d.DecomposeAsync(treatment, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

        var created = await _service.CreateAsync([treatment], WriteOrigin.Live);

        created.Should().ContainSingle().Which.Id.Should().Be("override-1");
    }

    private readonly List<string?> _decomposedIds = [];

    private Treatment CarbsDecomposedUnder(string id)
    {
        var treatment = new Treatment { Id = id, Mills = 1000, EventType = "Carb Correction", Carbs = 20 };
        var result = new DecompositionResult { CorrelationId = Guid.NewGuid() };
        result.CreatedRecords.Add(new CarbIntake { Id = Guid.CreateVersion7(), LegacyId = id });
        _decomposer
            .Setup(d => d.DecomposeAsync(treatment, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((Treatment decomposed, WriteOrigin _, CancellationToken _) => _decomposedIds.Add(decomposed.Id))
            .ReturnsAsync(result);
        return treatment;
    }

    [Fact]
    public async Task CreateAsync_FreshIdShapedLikeAServedOne_KeepsItWithoutScanningLegacyIdHashes()
    {
        var id = MongoObjectId.FromGuid(Guid.CreateVersion7());
        var treatment = CarbsDecomposedUnder(id);

        await _service.CreateAsync([treatment], WriteOrigin.Live);

        _decomposedIds.Should().Equal(id);
        _carbIntakeRepo.Verify(r => r.GetByGuidRangeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once);
        _bolusRepo.Verify(r => r.GetByLegacyIdHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _carbIntakeRepo.Verify(r => r.GetByLegacyIdHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _bgCheckRepo.Verify(r => r.GetByLegacyIdHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _noteRepo.Verify(r => r.GetByLegacyIdHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _deviceEventRepo.Verify(r => r.GetByLegacyIdHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _bolusCalcRepo.Verify(r => r.GetByLegacyIdHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _tempBasalRepo.Verify(r => r.GetByLegacyIdHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateAsync_ObjectIdNoServedIdCouldBe_LooksNothingUp()
    {
        var treatment = CarbsDecomposedUnder(MongoObjectId.NewObjectId());

        await _service.CreateAsync([treatment], WriteOrigin.Live);

        _carbIntakeRepo.Verify(r => r.GetByLegacyIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _carbIntakeRepo.Verify(r => r.GetByGuidRangeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateAsync_IdServedForAStoredRecord_DecomposesUnderItsLegacyId()
    {
        var carb = new CarbIntake { Id = Guid.CreateVersion7(), LegacyId = "loop-sync-id" };
        var served = MongoObjectId.FromGuid(carb.Id);
        _carbIntakeRepo
            .Setup(r => r.GetByGuidRangeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(carb);
        var treatment = CarbsDecomposedUnder(served);

        await _service.CreateAsync([treatment], WriteOrigin.Live);

        _decomposedIds.Should().Equal("loop-sync-id");
    }

    [Fact]
    public async Task GetByIdAsync_GuidStoredOnlyAsALegacyId_ResolvesIt()
    {
        var clientId = Guid.NewGuid().ToString();
        var carb = new CarbIntake
        {
            Id = Guid.CreateVersion7(),
            LegacyId = clientId,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(1000).UtcDateTime,
        };
        _carbIntakeRepo.Setup(r => r.GetByLegacyIdAsync(clientId, It.IsAny<CancellationToken>())).ReturnsAsync(carb);
        _projection
            .Setup(p => p.GetProjectedTreatmentsAtAsync(It.Is<IReadOnlyCollection<long>>(at => at.SequenceEqual(new[] { 1000L })), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Treatment { Id = carb.Id.ToString(), Mills = 1000 }]);

        var result = await _service.GetByIdAsync(clientId);

        result.Should().NotBeNull();
        result!.Id.Should().Be(carb.Id.ToString());
    }

    [Fact]
    public async Task GetByIdAsync_LegacyIdOfATreatmentWithNotes_ResolvesTheRecordTheCreateReturned()
    {
        var treatment = new Treatment { Id = "site-1", Mills = 1000, EventType = "Site Change", Notes = "left arm" };
        var timestamp = DateTimeOffset.FromUnixTimeMilliseconds(1000).UtcDateTime;
        var deviceEvent = new DeviceEvent { Id = Guid.CreateVersion7(), LegacyId = "site-1", Timestamp = timestamp };
        var note = new Note { Id = Guid.CreateVersion7(), LegacyId = "site-1", Timestamp = timestamp };
        var result = new DecompositionResult { CorrelationId = Guid.NewGuid() };
        result.CreatedRecords.Add(note);
        result.CreatedRecords.Add(deviceEvent);
        _decomposer
            .Setup(d => d.DecomposeAsync(treatment, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);
        _deviceEventRepo.Setup(r => r.GetByLegacyIdAsync("site-1", It.IsAny<CancellationToken>())).ReturnsAsync(deviceEvent);
        _noteRepo.Setup(r => r.GetByLegacyIdAsync("site-1", It.IsAny<CancellationToken>())).ReturnsAsync(note);
        _projection
            .Setup(p => p.GetProjectedTreatmentsAtAsync(It.Is<IReadOnlyCollection<long>>(at => at.SequenceEqual(new[] { 1000L })), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Treatment { Id = note.Id.ToString(), Mills = 1000 },
                new Treatment { Id = deviceEvent.Id.ToString(), Mills = 1000 },
            ]);

        var created = await _service.CreateAsync([treatment], WriteOrigin.Live);
        var read = await _service.GetByIdAsync("site-1");

        created.Should().ContainSingle().Which.Id.Should().Be(deviceEvent.Id.ToString());
        read!.Id.Should().Be(deviceEvent.Id.ToString());
    }

    [Fact]
    public async Task DeleteAsync_IdAnOlderCreateEchoed_DeletesTheRecordStoredUnderTheClientId()
    {
        var storedId = Guid.NewGuid().ToString();
        var syncIdentifier = storedId.ToUpperInvariant();
        var echoed = MongoObjectId.Coerce(syncIdentifier)!;
        _carbIntakeRepo
            .Setup(r => r.GetByLegacyIdUuidPrefixAsync(echoed, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CarbIntake { Id = Guid.CreateVersion7(), LegacyId = syncIdentifier });
        _decomposer
            .Setup(p => p.DeleteByLegacyIdAsync(storedId, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);

        var result = await _service.DeleteAsync(echoed, findUpstreamCopies: false);

        result.Should().NotBeNull();
    }

    [Fact]
    public async Task EditAsync_IdAnOlderCreateEchoed_KeysTheTreatmentToTheStoredClientId()
    {
        const string syncIdentifier = "a1b2c3d4e5f60718293a4b5c6d7e8f90aa";
        var echoed = MongoObjectId.Coerce(syncIdentifier)!;
        var bolus = new Bolus { Id = Guid.CreateVersion7(), LegacyId = syncIdentifier };
        _bolusRepo
            .Setup(r => r.GetByLegacyIdHashAsync(echoed, It.IsAny<CancellationToken>()))
            .ReturnsAsync(bolus);
        ProjectAs(bolus.Id);

        var existing = await KeyedAsync(echoed);

        existing!.Id.Should().Be(syncIdentifier);
    }

    [Fact]
    public async Task DeleteAsync_ExactLegacyIdInOneTable_WinsOverAPrefixMatchInAnother()
    {
        var prefixed = new Bolus { Id = Guid.CreateVersion7(), LegacyId = "bolus-legacy" };
        var wireId = MongoObjectId.FromGuid(prefixed.Id);
        _bolusRepo
            .Setup(r => r.GetByGuidRangeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(prefixed);
        _noteRepo
            .Setup(r => r.GetByLegacyIdAsync(wireId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Note { Id = Guid.CreateVersion7(), LegacyId = wireId });
        _decomposer
            .Setup(p => p.DeleteByLegacyIdAsync(wireId, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);

        await _service.DeleteAsync(wireId, findUpstreamCopies: false);

        _decomposer.Verify(
            p => p.DeleteByLegacyIdAsync("bolus-legacy", It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task DeleteAsync_ByDerivedObjectId_DeletesViaLegacyIdToRemoveSiblings()
    {
        // A meal bolus + its carb share one LegacyId; deleting by the derived wire ObjectId must
        // route through DeleteByLegacyId (removes both) rather than the single-row range delete
        // (which would orphan the carb into a phantom correction).
        var uuid = Guid.CreateVersion7();
        var wireId = MongoObjectId.FromGuid(uuid);
        var bolus = new Bolus { Id = uuid, LegacyId = "syn-meal-1" };

        _decomposer
            .Setup(p => p.DeleteByLegacyIdAsync(wireId, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0); // the ObjectId is not a stored LegacyId
        _bolusRepo
            .Setup(r => r.GetByGuidRangeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(bolus);
        _decomposer
            .Setup(p => p.DeleteByLegacyIdAsync("syn-meal-1", It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(2); // both siblings

        var result = await _service.DeleteAsync(wireId, findUpstreamCopies: false);

        result.Should().NotBeNull();
        _decomposer.Verify(
            p => p.DeleteByLegacyIdAsync("syn-meal-1", It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task EditAsync_BackfillsNullLegacyId_SoUpdateUpsertsInPlace()
    {
        // A native V4 row (LegacyId == null) resolved by a derived ObjectId must be backfilled with
        // that ObjectId so the decomposer upserts it in place instead of inserting a duplicate.
        var uuid = Guid.CreateVersion7();
        var wireId = MongoObjectId.FromGuid(uuid);
        var note = new Note { Id = uuid, LegacyId = null };

        _noteRepo
            .Setup(r => r.GetByGuidRangeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(note);
        ProjectAs(uuid);

        var existing = await KeyedAsync(wireId);

        existing!.Id.Should().Be(wireId);
        // The backfill goes through IV4Repository<Note>.UpdateAsync (the base slot the generic
        // helper is typed against), which INoteRepository new-shadows: verify the base slot.
        _noteRepo.As<IV4Repository<Note>>().Verify(
            r => r.UpdateAsync(uuid, It.Is<Note>(n => n.LegacyId == wireId), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private Task<Treatment?> KeyedAsync(string id) =>
        _service.EditAsync(id, (stored, _) => Task.FromResult(new TreatmentEdit(stored)));

    private void ProjectAs(Guid recordId) =>
        _projection
            .Setup(p => p.GetProjectedTreatmentsAtAsync(It.IsAny<IReadOnlyCollection<long>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Treatment { Id = recordId.ToString() }]);

    private void VerifyOneHashScanPerTable()
    {
        _bolusRepo.Verify(r => r.GetByLegacyIdHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _carbIntakeRepo.Verify(r => r.GetByLegacyIdHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _bgCheckRepo.Verify(r => r.GetByLegacyIdHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _noteRepo.Verify(r => r.GetByLegacyIdHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _deviceEventRepo.Verify(r => r.GetByLegacyIdHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _bolusCalcRepo.Verify(r => r.GetByLegacyIdHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _tempBasalRepo.Verify(r => r.GetByLegacyIdHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DeleteAsync_UnknownObjectId_ScansEachTableOnce()
    {
        (await _service.DeleteAsync("0123456789abcdef01234567", findUpstreamCopies: false)).Should().BeNull();

        VerifyOneHashScanPerTable();
    }

    [Fact]
    public async Task UpdateAsync_UnknownObjectId_ScansEachTableOnce()
    {
        (await _service.UpdateAsync("0123456789abcdef01234567", new Treatment { EventType = "Note" }, TreatmentWriteMode.Edit)).Should().BeNull();

        VerifyOneHashScanPerTable();
        _decomposer.Verify(d => d.DecomposeAsync(
            It.IsAny<Treatment>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EditAsync_UnknownObjectId_ScansEachTableOnce()
    {
        (await KeyedAsync("0123456789abcdef01234567")).Should().BeNull();

        VerifyOneHashScanPerTable();
    }

    [Fact]
    public async Task UpdateAsync_ByAnEchoedId_ReadsTheResultBackByTheUpsertKey()
    {
        var storedId = Guid.NewGuid().ToString();
        var syncIdentifier = storedId.ToUpperInvariant();
        var echoed = MongoObjectId.Coerce(syncIdentifier)!;
        var carb = new CarbIntake { Id = Guid.CreateVersion7(), LegacyId = syncIdentifier };
        _carbIntakeRepo.Setup(r => r.GetByLegacyIdUuidPrefixAsync(echoed, It.IsAny<CancellationToken>())).ReturnsAsync(carb);
        _carbIntakeRepo.Setup(r => r.GetByLegacyIdAsync(storedId, It.IsAny<CancellationToken>())).ReturnsAsync(carb);
        ProjectAs(carb.Id);
        _decomposer
            .Setup(d => d.DecomposeAsync(It.IsAny<Treatment>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DecompositionResult());

        var updated = await _service.UpdateAsync(echoed, new Treatment { EventType = "Carb Correction", Carbs = 25 }, TreatmentWriteMode.Edit);

        updated!.Id.Should().Be(carb.Id.ToString());
        _decomposer.Verify(d => d.DecomposeAsync(
            It.Is<Treatment>(t => t.Id == storedId && t.Carbs == 25),
            It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
        _carbIntakeRepo.Verify(r => r.GetByLegacyIdUuidPrefixAsync(echoed, It.IsAny<CancellationToken>()), Times.Once);
        _carbIntakeRepo.Verify(r => r.GetByLegacyIdHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateAsync_WhenTheStoredTreatmentFailsToDecompose_Propagates(bool stateSpan)
    {
        const string id = "69F15FD2-8075-4DEB-AEA3-4352F455840D";
        if (stateSpan)
        {
            _projection
                .Setup(p => p.GetProjectedStateSpanTreatmentAsync(id, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Treatment { Id = "span-1" });
            _projection
                .Setup(p => p.GetStateSpanTreatmentIdAsync(id, It.IsAny<CancellationToken>()))
                .ReturnsAsync(id);
        }
        else
        {
            var carb = new CarbIntake { Id = Guid.CreateVersion7(), LegacyId = id };
            _carbIntakeRepo.Setup(r => r.GetByLegacyIdAsync(StoredLoopId, It.IsAny<CancellationToken>())).ReturnsAsync(carb);
            ProjectAs(carb.Id);
        }

        _decomposer
            .Setup(d => d.DecomposeAsync(It.IsAny<Treatment>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DbUpdateException("store down"));

        var update = () => _service.UpdateAsync(id, new Treatment { EventType = "Carb Correction", Carbs = 25 }, TreatmentWriteMode.Edit);

        await update.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task UpdateAsync_WhenTheCallerCancels_Propagates()
    {
        const string id = "69F15FD2-8075-4DEB-AEA3-4352F455840D";
        var carb = new CarbIntake { Id = Guid.CreateVersion7(), LegacyId = id };
        _carbIntakeRepo.Setup(r => r.GetByLegacyIdAsync(StoredLoopId, It.IsAny<CancellationToken>())).ReturnsAsync(carb);
        ProjectAs(carb.Id);
        _decomposer
            .Setup(d => d.DecomposeAsync(It.IsAny<Treatment>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var update = () => _service.UpdateAsync(id, new Treatment { EventType = "Carb Correction" }, TreatmentWriteMode.Edit);

        await update.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task GetTombstonesAsync_UnionsEveryTreatmentTableAndTheSpans()
    {
        var note = new StoredTombstone("notes", Guid.NewGuid(), null, DeletedByUser: true);
        var span = new StoredTombstone("state_spans", Guid.NewGuid(), null, DeletedByUser: false);
        _noteRepo.Setup(r => r.GetTombstonesAsync("t1", It.IsAny<CancellationToken>())).ReturnsAsync([note]);
        _projection.Setup(p => p.GetStateSpanTombstonesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => id == "t1" ? [span] : []);

        (await _service.GetTombstonesAsync("t1")).Should().BeEquivalentTo([note, span]);
        (await _service.GetTombstonesAsync("t2")).Should().BeEmpty();
    }
}
