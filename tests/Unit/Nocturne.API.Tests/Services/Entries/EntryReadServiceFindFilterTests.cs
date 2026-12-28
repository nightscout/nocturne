using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Services.Entries;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models.V4;
using Xunit;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Entries;

/// <summary>
/// Tests for <see cref="EntryReadService"/> find-query filtering: a find[type]=x equality routes
/// to the single matching repository, other field filters ($ne, sgv/device conditions) are
/// applied over the projected legacy shape, and time bounds are pushed down.
/// </summary>
public class EntryReadServiceFindFilterTests
{
    private readonly Mock<ISensorGlucoseRepository> _sgRepo = new();
    private readonly Mock<IMeterGlucoseRepository> _mgRepo = new();
    private readonly Mock<ICalibrationRepository> _calRepo = new();
    private readonly Mock<IDemoModeService> _demoMode = new();
    private readonly EntryReadService _sut;

    private static readonly DateTime Now = new(2025, 1, 15, 12, 0, 0, DateTimeKind.Utc);

    public EntryReadServiceFindFilterTests()
    {
        _demoMode.Setup(d => d.IsEnabled).Returns(false);
        _sut = new EntryReadService(
            _sgRepo.Object,
            _mgRepo.Object,
            _calRepo.Object,
            new DemoReadScope(_demoMode.Object, new SettableTenantAccessor()),
            Mock.Of<ILogger<EntryReadService>>());

        _sgRepo.Setup(r => r.GetForEntriesAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<DateTime?>(),
                It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(Array.Empty<SensorGlucose>());
        _mgRepo.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<MeterGlucose>());
        _calRepo.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<Calibration>());
    }

    private void SetupSg(params SensorGlucose[] readings)
    {
        _sgRepo.Setup(r => r.GetForEntriesAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<DateTime?>(),
                It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(readings);
    }

    [Fact]
    public async Task QueryAsync_FindTypeEquality_RoutesToSingleRepo()
    {
        // find[type]=sgv must not fan out to meter/calibration repos
        SetupSg(MakeSg(Now, 120));

        var result = await _sut.QueryAsync(new EntryQuery { Find = "find[type]=sgv", Count = 10 });

        result.Should().ContainSingle().Which.Type.Should().Be("sgv");
        _mgRepo.Verify(r => r.GetAsync(
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _calRepo.Verify(r => r.GetAsync(
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task QueryAsync_TypeNeCal_ExcludesCalibrations()
    {
        // LoopFollow entries poll: find[type][$ne]=cal
        SetupSg(MakeSg(Now, 120));
        _calRepo.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { MakeCal(Now.AddMinutes(-1)) });

        var result = await _sut.QueryAsync(new EntryQuery { Find = "find[type][$ne]=cal", Count = 10 });

        result.Should().ContainSingle().Which.Type.Should().Be("sgv");
    }

    [Fact]
    public async Task QueryAsync_SgvThresholdFilter_MatchesNumerically()
    {
        SetupSg(
            MakeSg(Now, 200),
            MakeSg(Now.AddMinutes(-5), 150),
            MakeSg(Now.AddMinutes(-10), 190));

        var result = await _sut.QueryAsync(new EntryQuery
        {
            Find = "find[type]=sgv&find[sgv][$gte]=180",
            Count = 10,
        });

        result.Should().HaveCount(2);
        result.Should().OnlyContain(e => e.Sgv >= 180);
    }

    [Fact]
    public async Task QueryAsync_DeviceNeFilter_ExcludesDevice()
    {
        var other = MakeSg(Now, 120);
        other.Device = "share2";

        SetupSg(other, MakeSg(Now.AddMinutes(-5), 130));

        var result = await _sut.QueryAsync(new EntryQuery
        {
            Find = "find[type]=sgv&find[device][$ne]=share2",
            Count = 10,
        });

        result.Should().ContainSingle().Which.Device.Should().Be("test-device");
    }

    [Fact]
    public async Task CountAsync_FindTypeEquality_CountsSingleRepo()
    {
        _sgRepo.Setup(r => r.CountForEntriesAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, GlucoseStreams.CanonicalExcludingEphemeral, It.IsAny<CancellationToken>()))
            .ReturnsAsync(7);

        var count = await _sut.CountAsync(find: "find[type]=sgv");

        count.Should().Be(7);
        _mgRepo.Verify(r => r.CountAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private void SetupIncludingDeleted(
        HistoryRecord<SensorGlucose>[] readings,
        HistoryRecord<MeterGlucose>[]? meters = null,
        HistoryRecord<Calibration>[]? calibrations = null)
    {
        _sgRepo.Setup(r => r.GetForEntriesIncludingDeletedAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<GlucoseStreams>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? _, DateTime? to, string? _, int _, int _, bool _, bool _, GlucoseStreams _, CancellationToken _) =>
                [.. readings.Where(row => !(row.Record.Timestamp > to))]);
        _mgRepo.Setup(r => r.GetIncludingDeletedAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? _, DateTime? to, string? _, int _, bool _, CancellationToken _) =>
                [.. (meters ?? []).Where(row => !(row.Record.Timestamp > to))]);
        _calRepo.Setup(r => r.GetIncludingDeletedAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(calibrations ?? []);
    }

    [Fact]
    public async Task QueryAsync_IsValidFalse_ReturnsTheDeletedEntriesOfEveryTypeAndNoLiveOne()
    {
        var liveSg = MakeSg(Now, 120);
        var deletedSg = MakeSg(Now.AddMinutes(-5), 130);
        var deletedMbg = MakeMbg(Now.AddMinutes(-10));
        var liveCal = MakeCal(Now.AddMinutes(-15));
        SetupIncludingDeleted(
            [new(liveSg, false), new(deletedSg, true)],
            [new(deletedMbg, true)],
            [new(liveCal, false)]);

        var result = await _sut.QueryAsync(new EntryQuery { Find = "find[isValid]=false", Count = 10 });

        result.Select(e => e.Mills).Should().Equal(
            new DateTimeOffset(deletedSg.Timestamp).ToUnixTimeMilliseconds(),
            new DateTimeOffset(deletedMbg.Timestamp).ToUnixTimeMilliseconds());
        result.Select(e => e.Type).Should().Equal("sgv", "mbg");
        result.Should().OnlyContain(e => e.IsValid == false);
    }

    [Fact]
    public async Task CountAsync_IsValidFalse_CountsTheDeletedEntriesTheListReturns()
    {
        SetupIncludingDeleted(
            [new(MakeSg(Now, 120), false), new(MakeSg(Now.AddMinutes(-5), 130), true)],
            [new(MakeMbg(Now.AddMinutes(-10)), true)]);

        var count = await _sut.CountAsync(find: "find[isValid]=false");
        var listed = await _sut.QueryAsync(new EntryQuery { Find = "find[isValid]=false", Count = 10 });

        count.Should().Be(2);
        listed.Should().HaveCount((int)count);
    }

    [Fact]
    public async Task QueryAsync_FindThatDoesNotNameIsValid_ReadsLiveEntriesOnly()
    {
        SetupSg(MakeSg(Now, 200));
        SetupIncludingDeleted([new(MakeSg(Now.AddMinutes(-5), 190), true)]);

        var result = await _sut.QueryAsync(new EntryQuery { Find = "find[sgv][$gte]=180", Count = 10 });

        result.Should().ContainSingle().Which.IsValid.Should().NotBe(false);
        _sgRepo.Verify(r => r.GetForEntriesIncludingDeletedAsync(
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(),
            It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<GlucoseStreams>(), It.IsAny<CancellationToken>()), Times.Never);
        _mgRepo.Verify(r => r.GetIncludingDeletedAsync(
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// A reading hidden behind another source's copy of it is in no window read; its own id still names it, under
    /// either field name.
    /// </summary>
    [Theory]
    [InlineData("_id")]
    [InlineData("identifier")]
    public async Task Find_ByTheIdAHiddenDuplicateWasSentWith_ServesTheGroupUnderBothFieldNames(string field)
    {
        const string sent = "xdrip-0b6f7e4a";
        var shown = MakeSg(Now, 121);
        var hidden = MakeSg(Now, 118);
        SetupSg(shown);
        _sgRepo.Setup(r => r.GetByLegacyIdAsync(sent, It.IsAny<CancellationToken>())).ReturnsAsync(hidden);
        _sgRepo.Setup(r => r.GetServedPrimaryIdAsync(hidden.Id, It.IsAny<CancellationToken>())).ReturnsAsync(shown.Id);
        _sgRepo.Setup(r => r.GetByIdAsync(shown.Id, It.IsAny<CancellationToken>())).ReturnsAsync(shown);
        _sgRepo.Setup(r => r.GetServedForEntriesAsync(shown, It.IsAny<CancellationToken>())).ReturnsAsync(shown);

        foreach (var find in new[]
                 {
                     $$"""{"{{field}}":"{{sent}}"}""", $$"""{"{{field}}":{"$in":["{{sent}}","unknown"]} }""",
                 })
        {
            (await _sut.QueryAsync(new EntryQuery { Find = find, Count = 10 })).Select(e => e.Sgv).Should().Equal(121);
            (await _sut.CountAsync(find)).Should().Be(1);
        }
    }

    private static MeterGlucose MakeMbg(DateTime ts) => new()
    {
        Id = Guid.NewGuid(),
        Timestamp = ts,
        Mgdl = 110,
        Device = "test-meter",
        CreatedAt = ts,
        ModifiedAt = ts,
    };

    private static SensorGlucose MakeSg(DateTime ts, double mgdl) => new()
    {
        Id = Guid.NewGuid(),
        Timestamp = ts,
        Mgdl = mgdl,
        Device = "test-device",
        CreatedAt = ts,
        ModifiedAt = ts,
    };

    private static Calibration MakeCal(DateTime ts) => new()
    {
        Id = Guid.NewGuid(),
        Timestamp = ts,
        Slope = 1000,
        Intercept = 25000,
        Scale = 1,
        Device = "test-cal",
        CreatedAt = ts,
        ModifiedAt = ts,
    };
}
