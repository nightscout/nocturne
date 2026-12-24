using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Moq;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Profiles.Resolvers;

/// <summary>The profiles and schedule versions <see cref="ActiveProfileSchedulesService"/> reports for a window.</summary>
public sealed class ActiveProfileSchedulesServiceTests : IDisposable
{
    private const long Hour = 3_600_000;
    private const long From = 1_705_320_000_000;
    private const long To = From + 4 * Hour;

    private readonly Mock<IActiveProfileResolver> _activeProfile = new();
    private readonly Mock<IBasalScheduleRepository> _basal = new();
    private readonly Mock<ICarbRatioScheduleRepository> _carbRatio = new();
    private readonly Mock<ISensitivityScheduleRepository> _sensitivity = new();
    private readonly Mock<ITargetRangeScheduleRepository> _targetRange = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public void Dispose() => _cache.Dispose();

    private ActiveProfileSchedulesService Service() => new(
        _activeProfile.Object,
        _basal.Object,
        _carbRatio.Object,
        _sensitivity.Object,
        _targetRange.Object,
        new ProfileVersionCache(TestTenantCache.Create(_cache)));

    private void Spans(params ProfileSpan[] spans) =>
        _activeProfile
            .Setup(a => a.GetProfileSpansForRangeAsync(From, To, It.IsAny<CancellationToken>()))
            .ReturnsAsync(spans);

    private void BasalVersions(string profileName, params BasalSchedule[] newestFirst) =>
        _basal.Setup(r => r.GetByProfileNameAsync(profileName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(newestFirst);

    private static BasalSchedule Version(string profileName, long fromMills, double rate) => new()
    {
        Id = Guid.NewGuid(),
        ProfileName = profileName,
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(fromMills).UtcDateTime,
        Entries = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = rate }],
    };

    [Fact]
    public async Task OneProfileAllWindow_IsOneEntryWithTheWholeShare()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        BasalVersions("Default", Version("Default", From - 24 * Hour, 0.8));

        var profiles = await Service().GetForRangeAsync(From, To);

        var only = profiles.Should().ContainSingle().Subject;
        only.ProfileName.Should().Be("Default");
        only.ActiveMs.Should().Be(To - From);
        only.Share.Should().Be(1);
        only.Basal.Should().ContainSingle().Which.Value.Should().Be(0.8);
        only.BasalChanges.ChangedDuringPeriod.Should().BeFalse();
    }

    [Fact]
    public async Task SwitchMidWindow_IsOneEntryPerProfile_LongestFirst_SharesSummingToOne()
    {
        Spans(
            new ProfileSpan("Exercise", From, From + Hour, new CircadianAdjustment(80, 2 * Hour)),
            new ProfileSpan("Default", From + Hour, To, null));
        BasalVersions("Default", Version("Default", From - 24 * Hour, 0.8));
        BasalVersions("Exercise", Version("Exercise", From - 24 * Hour, 0.5));

        var profiles = await Service().GetForRangeAsync(From, To);

        profiles.Select(p => p.ProfileName).Should().Equal("Default", "Exercise");
        profiles[0].Share.Should().BeApproximately(0.75, 1e-9);
        profiles[1].Share.Should().BeApproximately(0.25, 1e-9);
        profiles.Sum(p => p.Share).Should().BeApproximately(1, 1e-9);
        profiles[0].Basal.Single().Value.Should().Be(0.8);
        profiles[1].Basal.Single().Value.Should().Be(0.5);
        profiles[0].Percentage.Should().BeNull();
        profiles[1].Percentage.Should().Be(80);
        profiles[1].TimeshiftHours.Should().Be(2);
        profiles[1].AdjustmentApplied.Should().BeFalse();
    }

    [Theory]
    [InlineData(0, 0, null, null)]
    [InlineData(-10, 0, null, null)]
    [InlineData(0, 2 * Hour, 100.0, 2.0)]
    [InlineData(-10, 2 * Hour, 100.0, 2.0)]
    public async Task AStoredPercentageAtOrBelowZero_IsReportedAsNoAdjustment(
        int percentage, long timeshiftMs, double? reportedPercentage, double? reportedShift)
    {
        Spans(new ProfileSpan(
            "Default", From, To,
            CircadianAdjustment.Of(new ProfileActivation { Percentage = percentage, TimeshiftMs = timeshiftMs })));
        BasalVersions("Default", Version("Default", From - 24 * Hour, 0.8));

        var only = (await Service().GetForRangeAsync(From, To)).Single();

        only.Percentage.Should().Be(reportedPercentage);
        only.TimeshiftHours.Should().Be(reportedShift);
        only.Basal.Single().Value.Should().Be(0.8);
    }

    [Fact]
    public async Task TheScheduleReported_IsTheOneInForceLongestInAll()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        BasalVersions(
            "Default",
            Version("Default", From + 11 * Hour / 4, 0.8), Version("Default", From + Hour, 1.5), Version("Default", From - 24 * Hour, 0.8));

        var only = (await Service().GetForRangeAsync(From, To)).Single();

        only.Basal.Single().Value.Should().Be(0.8, "it ran for 2 h 15 min in two stretches, and 1.5 for 1 h 45 min in one");
        only.BasalChanges.ChangeCount.Should().Be(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASwitchsOwnSchedule_CountsOnlyForTheTimeTheSwitchRan(bool switchFirst)
    {
        var own = new ProfileActivationSnapshot { Basal = [new ScheduleEntry { TimeAsSeconds = 0, Value = 0.5 }] };
        var change = switchFirst ? From + Hour : To - Hour;
        Spans(
            new ProfileSpan("Default", From, change, null, switchFirst ? own : null),
            new ProfileSpan("Default", change, To, null, switchFirst ? null : own));
        BasalVersions("Default", Version("Default", From - 24 * Hour, 0.8));

        (await Service().GetForRangeAsync(From, To)).Single().Basal.Single().Value.Should().Be(0.8);
    }

    [Fact]
    public async Task AnEditAfterTheWindow_LeavesTheVersionInForce()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        BasalVersions("Default", Version("Default", To + Hour, 1.5), Version("Default", From - 24 * Hour, 0.8));

        var only = (await Service().GetForRangeAsync(From, To)).Single();

        only.Basal.Single().Value.Should().Be(0.8);
        only.BasalChanges.ChangedDuringPeriod.Should().BeFalse();
    }

    [Fact]
    public async Task AnEditMidWindow_ReadsTheVersionInForceLongest_AndCountsTheChange()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        BasalVersions("Default", Version("Default", From + Hour, 1.5), Version("Default", From - 24 * Hour, 0.8));

        var only = (await Service().GetForRangeAsync(From, To)).Single();

        only.Basal.Single().Value.Should().Be(1.5);
        only.BasalChanges.ChangedDuringPeriod.Should().BeTrue();
        only.BasalChanges.ChangeCount.Should().Be(1);
        only.BasalChanges.LastChangedAt.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(From + Hour).UtcDateTime);
    }

    [Fact]
    public async Task AnActivationCarryingSchedules_IsReadInPlaceOfTheStore()
    {
        var snapshot = new ProfileActivationSnapshot
        {
            Basal = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 0.6 }],
        };
        Spans(new ProfileSpan("Default", From, To, null, snapshot));
        BasalVersions("Default", Version("Default", From - 24 * Hour, 0.8));

        var only = (await Service().GetForRangeAsync(From, To)).Single();

        only.Basal.Single().Value.Should().Be(0.6);
    }

    [Fact]
    public async Task AProfileReadInSeveralStretches_IsOneEntry_SharesSummingToOne()
    {
        Spans(
            new ProfileSpan("Default", From, From + Hour, null),
            new ProfileSpan("Exercise", From + Hour, From + 2 * Hour, null),
            new ProfileSpan("Default", From + 2 * Hour, To, null));
        BasalVersions("Default", Version("Default", From - 24 * Hour, 0.8));
        BasalVersions("Exercise", Version("Exercise", From - 24 * Hour, 0.5));

        var profiles = await Service().GetForRangeAsync(From, To);

        profiles.Select(p => p.ProfileName).Should().Equal("Default", "Exercise");
        profiles[0].ActiveMs.Should().Be(3 * Hour);
        profiles[0].Share.Should().BeApproximately(0.75, 1e-9);
        profiles.Sum(p => p.Share).Should().BeApproximately(1, 1e-9);
        profiles[0].BasalChanges.ChangedDuringPeriod.Should().BeFalse();
    }

    [Fact]
    public async Task AWindowOpeningBeforeTheFirstVersion_ReadsTheNewestUntilIt_AsTheCalculationsDo()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        BasalVersions("Default", Version("Default", To + Hour, 1.5), Version("Default", From + Hour, 0.8));

        var only = (await Service().GetForRangeAsync(From, To)).Single();

        only.Basal.Single().Value.Should().Be(0.8, "it ran for the three hours from its start");
        only.BasalChanges.LastChangedAt.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(From + Hour).UtcDateTime);
    }

    [Fact]
    public async Task AWindowBeforeEveryVersion_ReadsTheNewest_AsTheCalculationsDo()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        BasalVersions("Default", Version("Default", To + 2 * Hour, 1.5), Version("Default", To + Hour, 0.8));

        var only = (await Service().GetForRangeAsync(From, To)).Single();

        only.Basal.Single().Value.Should().Be(1.5);
        only.BasalChanges.ChangedDuringPeriod.Should().BeFalse();
    }

    [Fact]
    public async Task AVersionWrittenWithTheSameTimesAndValues_IsNotAChange()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        BasalVersions(
            "Default",
            new BasalSchedule
            {
                ProfileName = "Default",
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(From + Hour).UtcDateTime,
                Entries = [new ScheduleEntry { Time = "00:00:00", TimeAsSeconds = null, Value = 0.8 }],
            },
            Version("Default", From - 24 * Hour, 0.8));

        var only = (await Service().GetForRangeAsync(From, To)).Single();

        only.BasalChanges.ChangedDuringPeriod.Should().BeFalse();
    }

    [Fact]
    public async Task AHundredPercentWithNoShift_CountsAsNoAdjustment()
    {
        Spans(
            new ProfileSpan("Default", From, From + 3 * Hour / 2, new CircadianAdjustment(120, 0)),
            new ProfileSpan("Default", From + 3 * Hour / 2, From + 11 * Hour / 4, null),
            new ProfileSpan("Default", From + 11 * Hour / 4, To, new CircadianAdjustment(100, 0)));

        var only = (await Service().GetForRangeAsync(From, To)).Single();

        only.Percentage.Should().BeNull();
        only.TimeshiftHours.Should().BeNull();
    }

    [Fact]
    public async Task ASnapshotUploadedWithItsPercentageApplied_IsLabelledApplied()
    {
        var snapshot = new ProfileActivationSnapshot
        {
            Basal = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 0.64 }],
        };
        Spans(new ProfileSpan("Default", From, To, null, snapshot, new CircadianAdjustment(80, 0)));

        var only = (await Service().GetForRangeAsync(From, To)).Single();

        only.Percentage.Should().Be(80);
        only.AdjustmentApplied.Should().BeTrue();
        only.Basal.Single().Value.Should().Be(0.64, "the snapshot already carries the percentage");
    }

    [Fact]
    public async Task ASnapshotMissingAKindOfSchedule_LeavesItEmpty_RatherThanReadingTheStore()
    {
        var snapshot = new ProfileActivationSnapshot
        {
            Basal = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 0.6 }],
        };
        Spans(new ProfileSpan("Default", From, To, null, snapshot));
        _carbRatio.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CarbRatioSchedule
            {
                ProfileName = "Default",
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(From - 24 * Hour).UtcDateTime,
                Entries = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 10 }],
            }]);

        var only = (await Service().GetForRangeAsync(From, To)).Single();

        only.Basal.Single().Value.Should().Be(0.6);
        only.CarbRatio.Should().BeEmpty();
    }

    [Fact]
    public async Task AScheduleWithNoMidnightEntry_IsServedFromMidnight_InOrder_ReadingItsEarliestEntryUntilThen()
    {
        ScheduleEntry[] entries =
        [
            new() { Time = "22:00", TimeAsSeconds = 79_200, Value = 0.5 },
            new() { Time = "06:00", TimeAsSeconds = null, Value = 0.9 },
        ];
        Spans(new ProfileSpan("Default", From, To, null, new ProfileActivationSnapshot
        {
            Basal = [.. entries],
            CarbRatio = [.. entries],
            Sensitivity = [.. entries],
            Targets =
            [
                new() { Time = "22:00", TimeAsSeconds = 79_200, Low = 100, High = 120 },
                new() { Time = "06:00", TimeAsSeconds = 21_600, Low = 80, High = 110, VeryLow = 50 },
            ],
        }));

        var only = (await Service().GetForRangeAsync(From, To)).Single();

        foreach (var schedule in new[] { only.Basal, only.CarbRatio, only.Sensitivity })
        {
            schedule.Select(e => (e.Time, e.TimeAsSeconds, e.Value))
                .Should().Equal(("00:00", 0, 0.9), ("06:00", 21_600, 0.9), ("22:00", 79_200, 0.5));
        }

        only.Targets.Select(e => (e.Time, e.TimeAsSeconds, e.Low, e.High, e.VeryLow))
            .Should().Equal(
                ("00:00", 0, 80, 110, (short?)50), ("06:00", 21_600, 80, 110, (short?)50), ("22:00", 79_200, 100, 120, null));
    }

    [Fact]
    public async Task AnEditThatOnlyWritesTheMidnightEntryOut_IsNotAChange()
    {
        static BasalSchedule Written(long from, params ScheduleEntry[] entries) => new()
        {
            ProfileName = "Default",
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(from).UtcDateTime,
            Entries = [.. entries],
        };
        ScheduleEntry morning = new() { TimeAsSeconds = 21_600, Value = 0.9 };
        Spans(new ProfileSpan("Default", From, To, null));
        BasalVersions(
            "Default",
            Written(From + Hour, new ScheduleEntry { TimeAsSeconds = 0, Value = 0.9 }, morning),
            Written(From - 24 * Hour, morning));

        var only = (await Service().GetForRangeAsync(From, To)).Single();

        only.BasalChanges.ChangedDuringPeriod.Should().BeFalse();
    }
}
