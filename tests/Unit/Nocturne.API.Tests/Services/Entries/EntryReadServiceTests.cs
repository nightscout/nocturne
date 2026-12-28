using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Services.Entries;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Contracts;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Entries;

public class EntryReadServiceTests
{
    private readonly Mock<ISensorGlucoseRepository> _sgRepo = new();
    private readonly Mock<IMeterGlucoseRepository> _mgRepo = new();
    private readonly Mock<ICalibrationRepository> _calRepo = new();
    private readonly Mock<IDemoModeService> _demoMode = new();
    private readonly EntryReadService _sut;

    private static readonly DateTime Now = new(2025, 1, 15, 12, 0, 0, DateTimeKind.Utc);

    public EntryReadServiceTests()
    {
        _demoMode.Setup(d => d.IsEnabled).Returns(false);
        _sut = new EntryReadService(
            _sgRepo.Object,
            _mgRepo.Object,
            _calRepo.Object,
            new DemoReadScope(_demoMode.Object, new SettableTenantAccessor()),
            Mock.Of<ILogger<EntryReadService>>());
    }

    #region QueryAsync — type routing

    [Fact]
    [Trait("Category", "Unit")]
    public async Task QueryAsync_TypeSgv_QueriesOnlySensorGlucoseRepo()
    {
        var sg = MakeSg(Now, 120);
        _sgRepo.Setup(r => r.GetForEntriesAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(new[] { sg });

        var result = await _sut.QueryAsync(new EntryQuery { Type = "sgv", Count = 10 });

        Assert.Single(result);
        Assert.Equal("sgv", result[0].Type);
        _mgRepo.Verify(r => r.GetAsync(
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _calRepo.Verify(r => r.GetAsync(
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task QueryAsync_TypeMbg_QueriesOnlyMeterGlucoseRepo()
    {
        var mg = MakeMg(Now, 150);
        _mgRepo.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { mg });

        var result = await _sut.QueryAsync(new EntryQuery { Type = "mbg", Count = 10 });

        Assert.Single(result);
        Assert.Equal("mbg", result[0].Type);
        _sgRepo.Verify(r => r.GetForEntriesAsync(
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()), Times.Never);
        _calRepo.Verify(r => r.GetAsync(
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task QueryAsync_TypeCal_QueriesOnlyCalibrationRepo()
    {
        var cal = MakeCal(Now);
        _calRepo.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { cal });

        var result = await _sut.QueryAsync(new EntryQuery { Type = "cal", Count = 10 });

        Assert.Single(result);
        Assert.Equal("cal", result[0].Type);
        _sgRepo.Verify(r => r.GetForEntriesAsync(
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()), Times.Never);
        _mgRepo.Verify(r => r.GetAsync(
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task QueryAsync_NoTypeFilter_MergesAllThreeByTimestampDesc()
    {
        var sg = MakeSg(Now.AddMinutes(-1), 120);
        var mg = MakeMg(Now, 150);
        var cal = MakeCal(Now.AddMinutes(-2));

        _sgRepo.Setup(r => r.GetForEntriesAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), true, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(new[] { sg });
        _mgRepo.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { mg });
        _calRepo.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { cal });

        var result = await _sut.QueryAsync(new EntryQuery { Type = null, Count = 10 });

        Assert.Equal(3, result.Count);
        // Newest first: mg (Now), sg (Now-1m), cal (Now-2m)
        Assert.Equal("mbg", result[0].Type);
        Assert.Equal("sgv", result[1].Type);
        Assert.Equal("cal", result[2].Type);
    }

    #endregion

    #region QueryAsync — pagination

    [Fact]
    [Trait("Category", "Unit")]
    public async Task QueryAsync_SingleType_PagesTheCanonicalStreamInTheQuery()
    {
        var entries = Enumerable.Range(1, 2)
            .Select(i => MakeSg(Now.AddMinutes(-i), 100 + i))
            .ToArray();

        _sgRepo.Setup(r => r.GetForEntriesAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                2, 1, true, null, null, It.IsAny<CancellationToken>(), null, GlucoseStreams.CanonicalExcludingEphemeral))
            .ReturnsAsync(entries);

        var result = await _sut.QueryAsync(new EntryQuery { Type = "sgv", Count = 2, Skip = 1 });

        result.Select(e => e.Sgv).Should().Equal(entries.Select(e => (double?)e.Mgdl));
        _sgRepo.Verify(r => r.GetForEntriesAsync(
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(),
            It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task QueryAsync_AllTypes_ReadsCountPlusSkipFromEachRepo()
    {
        var sg = MakeSg(Now, 120);
        var mg = MakeMg(Now.AddMinutes(-1), 150);
        var cal = MakeCal(Now.AddMinutes(-2));

        _sgRepo.Setup(r => r.GetForEntriesAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                3, 0, true, null, null, It.IsAny<CancellationToken>(), null, GlucoseStreams.CanonicalExcludingEphemeral))
            .ReturnsAsync(new[] { sg });
        _mgRepo.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                3, 0, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { mg });
        _calRepo.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                3, 0, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { cal });

        var result = await _sut.QueryAsync(new EntryQuery { Type = null, Count = 2, Skip = 1 });

        // Skip 1, take 2 from the merged 3
        result.Select(e => e.Type).Should().Equal("mbg", "cal");
    }

    #endregion

    #region GetCurrentAsync

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetCurrentAsync_ReturnsMostRecentSgv()
    {
        var sg = MakeSg(Now, 120);
        _sgRepo.Setup(r => r.GetForEntriesAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), 0, true, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(new[] { sg });

        var result = await _sut.GetCurrentAsync(Now);

        Assert.NotNull(result);
        Assert.Equal("sgv", result.Type);
        Assert.Equal(120, result.Sgv);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetCurrentAsync_NoEntries_ReturnsNull()
    {
        _sgRepo.Setup(r => r.GetForEntriesAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), 0, true, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(Enumerable.Empty<SensorGlucose>());

        var result = await _sut.GetCurrentAsync(Now);

        Assert.Null(result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetCurrentAsync_IgnoresAReadingDatedAfterTheBound_AndKeepsOneAtIt()
    {
        var bound = Now.AddMinutes(5);
        var stored = new[]
        {
            MakeSg(Now.AddHours(3), 300),
            MakeSg(Now.AddMinutes(4), 110),
            MakeSg(Now.AddMinutes(-5), 100),
        };
        _sgRepo.Setup(r => r.GetForEntriesAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), 0, true, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync((DateTime? _, DateTime? to, string? _, string? _, int limit, int _, bool _,
                    DateTime? _, Guid? _, CancellationToken _, Guid? _, GlucoseStreams _) =>
                stored.Where(r => r.Timestamp <= to).Take(limit).ToList());

        (await _sut.GetCurrentAsync(bound))!.Sgv.Should().Be(110);

        (await _sut.GetCurrentAsync(Now.AddMinutes(-1)))!.Sgv.Should().Be(100);
    }

    #endregion

    #region GetByIdAsync

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetByIdAsync_WithUuid_QueriesByPrimaryKey()
    {
        var id = Guid.NewGuid();
        var sg = MakeSg(Now, 120, id);
        _sgRepo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(sg);

        var result = await _sut.GetByIdAsync(id.ToString());

        Assert.NotNull(result);
        Assert.Equal("sgv", result.Type);
        _sgRepo.Verify(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// An id naming the member a duplicate group is served under reads the group: the primary's
    /// reading, served under the id the caller named.
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetByIdAsync_NamingAGroupsIdentity_ServesTheGroup()
    {
        const string identity = "507f1f77bcf86cd799439011";
        var named = MakeSg(Now, 118, legacyId: identity, dataSource: "glooko-connector");
        var primary = MakeSg(Now, 121, dataSource: "dexcom-connector");
        var served = MakeSg(Now, 121, primary.Id, legacyId: identity, dataSource: "dexcom-connector");
        _sgRepo.Setup(r => r.GetByLegacyIdAsync(identity, It.IsAny<CancellationToken>())).ReturnsAsync(named);
        _sgRepo.Setup(r => r.GetServedPrimaryIdAsync(named.Id, It.IsAny<CancellationToken>())).ReturnsAsync(primary.Id);
        _sgRepo.Setup(r => r.GetByIdAsync(primary.Id, It.IsAny<CancellationToken>())).ReturnsAsync(primary);
        _sgRepo.Setup(r => r.GetServedForEntriesAsync(primary, It.IsAny<CancellationToken>())).ReturnsAsync(served);

        var result = await _sut.GetByIdAsync(identity);

        result!.Id.Should().Be(identity);
        result.Sgv.Should().Be(121);
    }

    /// <summary>An edit naming a group's identity is written onto the group's primary.</summary>
    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetForEditAsync_NamingAGroupsIdentity_NamesThePrimaryTheEditIsWrittenOnto()
    {
        const string identity = "507f1f77bcf86cd799439011";
        var named = MakeSg(Now, 118, legacyId: identity, dataSource: "glooko-connector");
        var primary = MakeSg(Now, 121, dataSource: "dexcom-connector");
        var served = MakeSg(Now, 121, primary.Id, legacyId: identity, dataSource: "dexcom-connector");
        _sgRepo.Setup(r => r.GetByLegacyIdAsync(identity, It.IsAny<CancellationToken>())).ReturnsAsync(named);
        _sgRepo.Setup(r => r.GetServedPrimaryIdAsync(named.Id, It.IsAny<CancellationToken>())).ReturnsAsync(primary.Id);
        _sgRepo.Setup(r => r.GetByIdAsync(primary.Id, It.IsAny<CancellationToken>())).ReturnsAsync(primary);
        _sgRepo.Setup(r => r.GetServedForEntriesAsync(primary, It.IsAny<CancellationToken>())).ReturnsAsync(served);

        var edited = await _sut.GetForEditAsync(identity);

        edited!.StoredFor("sgv").Should().BeSameAs(primary);
        edited.StoredFor("SGV").Should().BeSameAs(primary);
        edited.StoredFor("mbg").Should().BeSameAs(named, "a move leaves the group's other copies where they are");
        edited.Entry.Id.Should().Be(identity);
        edited.Entry.Sgv.Should().Be(121);
        (await _sut.GetForEditAsync("507f1f77bcf86cd7994390ff")).Should().BeNull();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetByIdAsync_WithLegacyId_QueriesByLegacyId()
    {
        var legacyId = "507f1f77bcf86cd799439011";
        var sg = MakeSg(Now, 120, legacyId: legacyId);
        _sgRepo.Setup(r => r.GetByLegacyIdAsync(legacyId, It.IsAny<CancellationToken>())).ReturnsAsync(sg);

        var result = await _sut.GetByIdAsync(legacyId);

        Assert.NotNull(result);
        Assert.Equal("sgv", result.Type);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetByIdAsync_WithUuid_FallsThroughToMeterGlucose()
    {
        var id = Guid.NewGuid();
        _sgRepo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync((SensorGlucose?)null);
        var mg = MakeMg(Now, 150, id);
        _mgRepo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(mg);

        var result = await _sut.GetByIdAsync(id.ToString());

        Assert.NotNull(result);
        Assert.Equal("mbg", result.Type);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetByIdAsync_WithUuid_FallsThroughToCalibration()
    {
        var id = Guid.NewGuid();
        _sgRepo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync((SensorGlucose?)null);
        _mgRepo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync((MeterGlucose?)null);
        var cal = MakeCal(Now, id);
        _calRepo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(cal);

        var result = await _sut.GetByIdAsync(id.ToString());

        Assert.NotNull(result);
        Assert.Equal("cal", result.Type);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetByIdAsync_NotFound_ReturnsNull()
    {
        var id = Guid.NewGuid();
        _sgRepo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync((SensorGlucose?)null);
        _mgRepo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync((MeterGlucose?)null);
        _calRepo.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync((Calibration?)null);

        var result = await _sut.GetByIdAsync(id.ToString());

        Assert.Null(result);
    }

    #endregion

    #region CheckDuplicateAsync

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckDuplicateAsync_MatchFound_ReturnsEntry()
    {
        var sg = MakeSg(Now, 120);
        _sgRepo.Setup(r => r.FindStoredDuplicateAsync(
                "xdrip", It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(sg);

        var result = await _sut.CheckDuplicateAsync("xdrip", "sgv", sg.Mills);

        Assert.NotNull(result);
        Assert.Equal("sgv", result.Type);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("sgv")]
    [InlineData("mbg")]
    [InlineData("cal")]
    public async Task CheckDuplicateAsync_ReadsOnlyTheEntrysOwnMillisecond(string type)
    {
        var captured = new List<(DateTime? From, DateTime? To)>();
        _sgRepo.Setup(r => r.FindStoredDuplicateAsync(
                It.IsAny<string?>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Callback<string?, DateTime, DateTime, CancellationToken>((_, from, to, _) => captured.Add((from, to)))
            .ReturnsAsync((SensorGlucose?)null);
        _mgRepo.Setup(r => r.FindStoredDuplicateAsync(
                It.IsAny<string?>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Callback<string?, DateTime, DateTime, CancellationToken>((_, from, to, _) => captured.Add((from, to)))
            .ReturnsAsync((MeterGlucose?)null);
        _calRepo.Setup(r => r.FindStoredDuplicateAsync(
                It.IsAny<string?>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Callback<string?, DateTime, DateTime, CancellationToken>((_, from, to, _) => captured.Add((from, to)))
            .ReturnsAsync((Calibration?)null);
        var mills = new DateTimeOffset(Now, TimeSpan.Zero).ToUnixTimeMilliseconds();

        await _sut.CheckDuplicateAsync("xdrip", type, mills);

        captured.Should().ContainSingle()
            .Which.Should().Be(((DateTime?)Now, (DateTime?)Now.AddMilliseconds(1)));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckDuplicateAsync_NoMatch_ReturnsNull()
    {
        _sgRepo.Setup(r => r.FindStoredDuplicateAsync(
                "xdrip", It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SensorGlucose?)null);

        var mills = new DateTimeOffset(Now, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var result = await _sut.CheckDuplicateAsync("xdrip", "sgv", mills);

        Assert.Null(result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckDuplicateAsync_TypeMbg_QueriesMeterGlucoseRepo()
    {
        var mg = MakeMg(Now, 150);
        _mgRepo.Setup(r => r.FindStoredDuplicateAsync(
                "meter", It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(mg);

        var result = await _sut.CheckDuplicateAsync("meter", "mbg", mg.Mills);

        Assert.NotNull(result);
        Assert.Equal("mbg", result.Type);
    }

    #endregion

    #region CheckDuplicatesAsync — one query per batch

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckDuplicatesAsync_ContiguousBatch_ProbesStorageOnce()
    {
        StubNoSgvCandidates();
        var probes = FiveMinutelyProbes(200, "xdrip");

        var results = await _sut.CheckDuplicatesAsync(probes);

        Assert.Equal(200, results.Count);
        Assert.All(results, Assert.Null);
        _sgRepo.Verify(r => r.FindStoredDuplicateCandidatesAsync(
            It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
            It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        _sgRepo.Verify(r => r.FindStoredDuplicateAsync(
            It.IsAny<string?>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckDuplicatesAsync_ProbesFarApart_QueriesEachClusterSeparately()
    {
        // Two entries a week apart must not make one query read a week of readings.
        StubNoSgvCandidates();
        var mills = new DateTimeOffset(Now, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var probes = new[]
        {
            new EntryDuplicateProbe("xdrip", "sgv", mills),
            new EntryDuplicateProbe("xdrip", "sgv", mills + (long)TimeSpan.FromDays(7).TotalMilliseconds),
        };

        await _sut.CheckDuplicatesAsync(probes);

        _sgRepo.Verify(r => r.FindStoredDuplicateCandidatesAsync(
            It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
            It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckDuplicatesAsync_QueryRangeCoversEveryProbesMillisecond()
    {
        var captured = new List<(DateTime From, DateTime To)>();
        _sgRepo.Setup(r => r.FindStoredDuplicateCandidatesAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyCollection<string>?, DateTime, DateTime, int, CancellationToken>(
                (_, from, to, _, _) => captured.Add((from, to)))
            .ReturnsAsync(Array.Empty<SensorGlucose>());

        var probes = FiveMinutelyProbes(10, "xdrip");

        await _sut.CheckDuplicatesAsync(probes);

        Assert.All(probes, probe =>
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(probe.Mills).UtcDateTime;
            Assert.Contains(captured, w => w.From <= at && w.To > at);
        });
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckDuplicatesAsync_AllProbesShareADevice_FiltersToThatDevice()
    {
        IReadOnlyCollection<string>? devices = null;
        _sgRepo.Setup(r => r.FindStoredDuplicateCandidatesAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyCollection<string>?, DateTime, DateTime, int, CancellationToken>(
                (d, _, _, _, _) => devices = d)
            .ReturnsAsync(Array.Empty<SensorGlucose>());

        await _sut.CheckDuplicatesAsync(FiveMinutelyProbes(5, "xdrip"));

        Assert.NotNull(devices);
        Assert.Equal(["xdrip"], devices);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckDuplicatesAsync_AnyProbeWithoutADevice_FetchesEveryDevice()
    {
        // A probe with no device matches a stored reading from any device, so the fetch cannot
        // be narrowed to the devices the other probes named.
        IReadOnlyCollection<string>? devices = new[] { "sentinel" };
        _sgRepo.Setup(r => r.FindStoredDuplicateCandidatesAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyCollection<string>?, DateTime, DateTime, int, CancellationToken>(
                (d, _, _, _, _) => devices = d)
            .ReturnsAsync(Array.Empty<SensorGlucose>());

        var mills = new DateTimeOffset(Now, TimeSpan.Zero).ToUnixTimeMilliseconds();
        await _sut.CheckDuplicatesAsync(new[]
        {
            new EntryDuplicateProbe("xdrip", "sgv", mills),
            new EntryDuplicateProbe(null, "sgv", mills + 300_000),
        });

        Assert.Null(devices);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckDuplicatesAsync_UnknownType_IsNeverADuplicateAndCostsNoQuery()
    {
        var mills = new DateTimeOffset(Now, TimeSpan.Zero).ToUnixTimeMilliseconds();

        var results = await _sut.CheckDuplicatesAsync(
            [new EntryDuplicateProbe("xdrip", "food", mills)]);

        Assert.Null(Assert.Single(results));
        _sgRepo.VerifyNoOtherCalls();
        _mgRepo.VerifyNoOtherCalls();
        _calRepo.VerifyNoOtherCalls();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckDuplicatesAsync_ResultsAlignWithSubmissionOrder()
    {
        var mills = new DateTimeOffset(Now, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var stored = MakeSg(Now.AddMinutes(-30), 99);
        _sgRepo.Setup(r => r.FindStoredDuplicateCandidatesAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([stored]);

        // Submitted newest-first, so the stored reading answers the *last* probe: chunking sorts
        // by time internally and must not reorder the results.
        var results = await _sut.CheckDuplicatesAsync(new[]
        {
            new EntryDuplicateProbe("test-device", "sgv", mills),
            new EntryDuplicateProbe("test-device", "sgv", stored.Mills),
        });

        Assert.Null(results[0]);
        Assert.NotNull(results[1]);
        Assert.Equal(stored.Mills, results[1]!.Entry.Mills);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckDuplicatesAsync_NoQueryReadsMoreThanTheChunkSpanCap()
    {
        // 400 entries half an hour apart span 8.3 days, and their per-entry budget (400 h) would
        // allow all of it in one query. The absolute span cap is what stops that.
        var captured = CaptureCandidateWindows();

        await _sut.CheckDuplicatesAsync(SpacedProbes(400, TimeSpan.FromMinutes(30), "xdrip"));

        captured.Should().HaveCountGreaterThan(1);
        captured.Max(w => w.To - w.From)
            .Should().BeLessThanOrEqualTo(TimeSpan.FromDays(7) + TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckDuplicatesAsync_EntriesSpacedAtTheBudget_DoNotWalkItUpwards()
    {
        // Entries spaced exactly the per-entry budget apart: a non-strict comparison lets each one
        // pay for the next and the chunk widens without bound.
        var captured = CaptureCandidateWindows();

        await _sut.CheckDuplicatesAsync(SpacedProbes(200, TimeSpan.FromHours(1), "xdrip"));

        captured.Max(w => w.To - w.From)
            .Should().Be(TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckDuplicatesAsync_ChunkHoldsAtMostFiveHundredEntries()
    {
        // Rows per query must have a ceiling that does not depend on how densely the tenant's
        // stored readings fill the span, so entry count is capped as well as span.
        var captured = CaptureCandidateWindows();

        await _sut.CheckDuplicatesAsync(SpacedProbes(1_000, TimeSpan.FromMinutes(5), "xdrip"));

        captured.Should().HaveCount(2);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckDuplicatesAsync_SeveralDevices_FiltersToAllOfThem()
    {
        IReadOnlyCollection<string>? devices = null;
        _sgRepo.Setup(r => r.FindStoredDuplicateCandidatesAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyCollection<string>?, DateTime, DateTime, int, CancellationToken>(
                (d, _, _, _, _) => devices = d)
            .ReturnsAsync(Array.Empty<SensorGlucose>());

        var mills = new DateTimeOffset(Now, TimeSpan.Zero).ToUnixTimeMilliseconds();
        await _sut.CheckDuplicatesAsync(new[]
        {
            new EntryDuplicateProbe("xdrip", "sgv", mills),
            new EntryDuplicateProbe("Dexcom G6", "sgv", mills + 60_000),
            new EntryDuplicateProbe("xdrip", "sgv", mills + 120_000),
        });

        devices.Should().BeEquivalentTo(new[] { "xdrip", "Dexcom G6" });
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckDuplicatesAsync_NonSgvTypes_KeepThePerEntryProbe()
    {
        _mgRepo.Setup(r => r.FindStoredDuplicateAsync(
                It.IsAny<string?>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MeterGlucose?)null);

        var mills = new DateTimeOffset(Now, TimeSpan.Zero).ToUnixTimeMilliseconds();
        await _sut.CheckDuplicatesAsync(new[]
        {
            new EntryDuplicateProbe("meter", "mbg", mills),
            new EntryDuplicateProbe("meter", "mbg", mills + 60_000),
        });

        _mgRepo.Verify(r => r.FindStoredDuplicateAsync(
            "meter", It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckDuplicatesAsync_EqualReadingAtAnotherProbesMillisecond_IsNotItsDuplicate()
    {
        // One chunk covers every probe, so the candidate list holds rows that belong to other
        // probes. On a flat trace a minute apart they carry the same value, and matching one drops
        // a genuinely new reading from the write.
        var mills = new DateTimeOffset(Now, TimeSpan.Zero).ToUnixTimeMilliseconds();
        _sgRepo.Setup(r => r.FindStoredDuplicateCandidatesAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeSg(Now.AddMinutes(1), 120)]);

        var results = await _sut.CheckDuplicatesAsync(new[]
        {
            new EntryDuplicateProbe("test-device", "sgv", mills),
            new EntryDuplicateProbe("test-device", "sgv", mills + 60_000L),
        });

        results[0].Should().BeNull("the stored reading is a minute after this probe");
        results[1].Should().NotBeNull();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckDuplicatesAsync_EntriesJustUnderTheGap_DoNotWalkTheChunkOpen()
    {
        // Spacing an entry a millisecond under the limit is the shape that defeats a budget
        // measured from the chunk's start: each entry pays for the next and the window grows
        // without bound. The gap is measured against the neighbour instead.
        var captured = CaptureCandidateWindows();
        var justUnder = TimeSpan.FromHours(1) - TimeSpan.FromMilliseconds(1);

        await _sut.CheckDuplicatesAsync(SpacedProbes(400, justUnder, "xdrip"));

        captured.Max(w => w.To - w.From)
            .Should().BeLessThanOrEqualTo(TimeSpan.FromDays(7) + TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckDuplicatesAsync_WindowHoldsMoreRowsThanTheCap_FallsBackToPerEntryProbes()
    {
        // The span and gap limits bound the chunk's window, not how many readings a tenant has
        // inside it. Above the row cap the chunk must not hold them all in memory.
        var flood = Enumerable.Range(0, 20_001).Select(i => MakeSg(Now.AddSeconds(-i), 100)).ToArray();
        _sgRepo.Setup(r => r.FindStoredDuplicateCandidatesAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(flood);
        _sgRepo.Setup(r => r.FindStoredDuplicateAsync(
                It.IsAny<string?>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((SensorGlucose?)null);

        var results = await _sut.CheckDuplicatesAsync(FiveMinutelyProbes(3, "xdrip"));

        Assert.All(results, Assert.Null);
        _sgRepo.Verify(r => r.FindStoredDuplicateAsync(
            It.IsAny<string?>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
            It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("SGV")]
    [InlineData("Sgv")]
    public async Task CheckDuplicatesAsync_SgvInAnyCase_FindsTheStoredReading(string type)
    {
        var stored = MakeSg(Now, 120);
        stored.Device = "xdrip";
        _sgRepo.Setup(r => r.FindStoredDuplicateCandidatesAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([stored]);
        _sgRepo.Setup(r => r.FindStoredDuplicateAsync(
                "xdrip", It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        var mills = new DateTimeOffset(Now, TimeSpan.Zero).ToUnixTimeMilliseconds();

        var results = await _sut.CheckDuplicatesAsync([new EntryDuplicateProbe("xdrip", type, mills)]);

        Assert.Equal(stored.Id, Assert.Single(results)!.Entry.RecordId);
        Assert.Equal(stored.Id, (await _sut.CheckDuplicateAsync("xdrip", type, mills))!.RecordId);
        _sgRepo.Verify(r => r.FindStoredDuplicateCandidatesAsync(
            It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
            It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("sgv ")]
    [InlineData("etc")]
    public async Task CheckDuplicatesAsync_TypeNocturneDoesNotStore_NeverReachesTheBatchRead(string type)
    {
        var mills = new DateTimeOffset(Now, TimeSpan.Zero).ToUnixTimeMilliseconds();

        var results = await _sut.CheckDuplicatesAsync(
            [new EntryDuplicateProbe("xdrip", type, mills)]);

        Assert.Null(Assert.Single(results));
        _sgRepo.Verify(r => r.FindStoredDuplicateCandidatesAsync(
            It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
            It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckDuplicatesAsync_DeviceFilter_KeepsDevicesThatDifferOnlyByCase()
    {
        // Folding case here would filter the query to one spelling, miss the other's stored
        // readings, and re-insert them on every upload cycle.
        IReadOnlyCollection<string>? devices = null;
        _sgRepo.Setup(r => r.FindStoredDuplicateCandidatesAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyCollection<string>?, DateTime, DateTime, int, CancellationToken>(
                (d, _, _, _, _) => devices = d)
            .ReturnsAsync(Array.Empty<SensorGlucose>());

        var mills = new DateTimeOffset(Now, TimeSpan.Zero).ToUnixTimeMilliseconds();
        await _sut.CheckDuplicatesAsync(new[]
        {
            new EntryDuplicateProbe("xdrip", "sgv", mills),
            new EntryDuplicateProbe("XDRIP", "sgv", mills + 60_000),
        });

        devices.Should().BeEquivalentTo(new[] { "xdrip", "XDRIP" });
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckDuplicatesAsync_CancelledToken_StopsClassifying()
    {
        StubNoSgvCandidates();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _sut.CheckDuplicatesAsync(FiveMinutelyProbes(5, "xdrip"), cancelled.Token));
    }

    private List<(DateTime From, DateTime To)> CaptureCandidateWindows()
    {
        var captured = new List<(DateTime From, DateTime To)>();
        _sgRepo.Setup(r => r.FindStoredDuplicateCandidatesAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyCollection<string>?, DateTime, DateTime, int, CancellationToken>(
                (_, from, to, _, _) => captured.Add((from, to)))
            .ReturnsAsync(Array.Empty<SensorGlucose>());
        return captured;
    }

    private static EntryDuplicateProbe[] SpacedProbes(int count, TimeSpan spacing, string? device)
    {
        var start = new DateTimeOffset(Now, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var step = (long)spacing.TotalMilliseconds;
        return Enumerable.Range(0, count)
            .Select(i => new EntryDuplicateProbe(device, "sgv", start + (i * step)))
            .ToArray();
    }

    private void StubNoSgvCandidates() =>
        _sgRepo.Setup(r => r.FindStoredDuplicateCandidatesAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<SensorGlucose>());

    private static EntryDuplicateProbe[] FiveMinutelyProbes(int count, string? device)
    {
        var start = new DateTimeOffset(Now, TimeSpan.Zero).ToUnixTimeMilliseconds();
        return Enumerable.Range(0, count)
            .Select(i => new EntryDuplicateProbe(device, "sgv", start + (i * 300_000L)))
            .ToArray();
    }

    #endregion

    #region QueryAsync — demo mode filtering

    [Fact]
    [Trait("Category", "Unit")]
    public async Task QueryAsync_DemoDisabled_ReadsTheCanonicalStreamWithoutEphemeralSources()
    {
        var realSg = MakeSg(Now, 120, dataSource: "xdrip");
        _sgRepo.Setup(r => r.GetForEntriesAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), null,
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>(), null, GlucoseStreams.CanonicalExcludingEphemeral))
            .ReturnsAsync(new[] { realSg });

        var result = await _sut.QueryAsync(new EntryQuery { Type = "sgv", Count = 10 });

        Assert.Single(result);
        Assert.Equal(120, result[0].Sgv);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task QueryAsync_DemoEnabled_ReadsOnlyTheDemoSourcesCanonicalStream()
    {
        _demoMode.Setup(d => d.IsEnabled).Returns(true);
        var sut = new EntryReadService(
            _sgRepo.Object, _mgRepo.Object, _calRepo.Object,
            new DemoReadScope(_demoMode.Object, new SettableTenantAccessor()), Mock.Of<ILogger<EntryReadService>>());

        var demoSg = MakeSg(Now, 100, dataSource: "demo-service");

        _sgRepo.Setup(r => r.GetForEntriesAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), "demo-service",
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>(), null, GlucoseStreams.Canonical))
            .ReturnsAsync(new[] { demoSg });

        var result = await sut.QueryAsync(new EntryQuery { Type = "sgv", Count = 10 });

        Assert.Single(result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetCurrentAsync_ReadsTheNewestCanonicalReadingWithoutEphemeralSources()
    {
        var realSg = MakeSg(Now.AddMinutes(-1), 120, dataSource: "xdrip");

        _sgRepo.Setup(r => r.GetForEntriesAsync(
                null, Now, null, null, 1, 0, true, null, null,
                It.IsAny<CancellationToken>(), null, GlucoseStreams.CanonicalExcludingEphemeral))
            .ReturnsAsync(new[] { realSg });

        var result = await _sut.GetCurrentAsync(Now);

        Assert.NotNull(result);
        Assert.Equal(120, result.Sgv);
    }

    #endregion

    #region QueryAsync — DateString filter

    [Fact]
    [Trait("Category", "Unit")]
    public async Task QueryAsync_WithDateString_ParsesIntoTimestampFilter()
    {
        var sg = MakeSg(Now, 120);
        _sgRepo.Setup(r => r.GetForEntriesAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(new[] { sg });

        var result = await _sut.QueryAsync(new EntryQuery
        {
            Type = "sgv",
            DateString = "2025-01-15",
            Count = 10
        });

        Assert.Single(result);
    }

    #endregion

    #region QueryAsync — ReverseResults

    [Fact]
    [Trait("Category", "Unit")]
    public async Task QueryAsync_ReverseResults_PassesDescendingFalse()
    {
        _sgRepo.Setup(r => r.GetForEntriesAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), false, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(Enumerable.Empty<SensorGlucose>());

        await _sut.QueryAsync(new EntryQuery { Type = "sgv", ReverseResults = true, Count = 10 });

        _sgRepo.Verify(r => r.GetForEntriesAsync(
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<int>(), It.IsAny<int>(), false, It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()), Times.Once);
    }

    #endregion

    #region QueryAsync sort field

    private void StoreHoldingReadings(params SensorGlucose[] readings)
    {
        _sgRepo.Setup(r => r.GetForEntriesByValueAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync((DateTime? _, DateTime? _, string? _, int limit, int offset, bool descending, CancellationToken _, GlucoseStreams _) =>
                (descending
                    ? readings.OrderByDescending(r => r.Mgdl).ThenByDescending(r => r.Timestamp)
                    : readings.OrderBy(r => r.Mgdl).ThenBy(r => r.Timestamp))
                .Skip(offset).Take(limit).ToList());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task QueryAsync_SgvSortAscending_ReturnsTheLowestReadingsRatherThanTheOldest()
    {
        StoreHoldingReadings(MakeSg(Now.AddMinutes(-4), 200), MakeSg(Now.AddMinutes(-3), 90), MakeSg(Now.AddMinutes(-2), 150), MakeSg(Now.AddMinutes(-1), 60));

        var result = await _sut.QueryAsync(new EntryQuery
        {
            Type = "sgv",
            Count = 2,
            ReverseResults = true,
            SortField = ReadSortField.Sgv,
        });

        Assert.Equal([60d, 90d], result.Select(e => e.Sgv!.Value));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task QueryAsync_SgvSortDescending_ReturnsTheHighestReadingsFirst()
    {
        StoreHoldingReadings(MakeSg(Now.AddMinutes(-4), 200), MakeSg(Now.AddMinutes(-3), 90), MakeSg(Now.AddMinutes(-2), 150), MakeSg(Now.AddMinutes(-1), 60));

        var result = await _sut.QueryAsync(new EntryQuery
        {
            Type = "sgv",
            Count = 2,
            SortField = ReadSortField.Sgv,
        });

        Assert.Equal([200d, 150d], result.Select(e => e.Sgv!.Value));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task QueryAsync_SgvSortAcrossTypes_PlacesEntriesWithoutAnSgvBelowEveryReading()
    {
        StoreHoldingReadings(MakeSg(Now.AddMinutes(-3), 90), MakeSg(Now.AddMinutes(-2), 60));
        _mgRepo.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { MakeMg(Now.AddMinutes(-1), 300) });
        _calRepo.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<Calibration>());

        var ascending = await _sut.QueryAsync(new EntryQuery
        {
            Count = 3,
            ReverseResults = true,
            SortField = ReadSortField.Sgv,
        });
        var descending = await _sut.QueryAsync(new EntryQuery { Count = 3, SortField = ReadSortField.Sgv });

        Assert.Equal(["mbg", "sgv", "sgv"], ascending.Select(e => e.Type));
        Assert.Equal(["sgv", "sgv", "mbg"], descending.Select(e => e.Type));
    }

    #endregion

    #region Helpers

    private static SensorGlucose MakeSg(DateTime ts, double mgdl, Guid? id = null, string? legacyId = null, string? dataSource = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        Timestamp = ts,
        Mgdl = mgdl,
        Device = "test-device",
        LegacyId = legacyId,
        DataSource = dataSource,
        CreatedAt = ts,
        ModifiedAt = ts,
    };

    private static MeterGlucose MakeMg(DateTime ts, double mgdl, Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        Timestamp = ts,
        Mgdl = mgdl,
        Device = "test-meter",
        CreatedAt = ts,
        ModifiedAt = ts,
    };

    private static Calibration MakeCal(DateTime ts, Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        Timestamp = ts,
        Slope = 1000,
        Intercept = 25000,
        Scale = 1,
        Device = "test-cal",
        CreatedAt = ts,
        ModifiedAt = ts,
    };

    #endregion
}
