using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Moq;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Profiles.Resolvers;

/// <summary>The versions, changes and lanes <see cref="ProfileHistoryService"/> cuts a window into.</summary>
public sealed class ProfileHistoryServiceTests : IDisposable
{
    private const long Minute = 60_000;
    private const long Hour = 60 * Minute;
    private const long HalfMinute = Minute / 2;

    /// <summary>2024-01-15T00:00:00Z, so times of day read in UTC are hours from here.</summary>
    private const long From = 1_705_276_800_000;
    private const long To = From + 24 * Hour;

    private readonly Mock<IActiveProfileResolver> _activeProfile = new();
    private readonly Mock<IProfileActivationResolver> _activations = new();
    private readonly Mock<IBasalScheduleRepository> _basal = new();
    private readonly Mock<ISensitivityScheduleRepository> _sensitivity = new();
    private readonly Mock<ICarbRatioScheduleRepository> _carbRatio = new();
    private readonly Mock<ITargetRangeScheduleRepository> _targets = new();
    private readonly Mock<ITherapySettingsRepository> _therapySettings = new();
    private readonly Mock<IPatientRecordRepository> _patientRecords = new();
    private readonly Mock<IApsSnapshotRepository> _aps = new();
    private readonly Mock<IStateSpanRepository> _stateSpans = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public ProfileHistoryServiceTests()
    {
        _activations
            .Setup(a => a.GetRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _aps.Setup(a => a.GetLoopCyclesAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        TargetsStored();
    }

    public void Dispose() => _cache.Dispose();

    private ProfileHistoryService Service() => new(
        _activeProfile.Object,
        _activations.Object,
        _basal.Object,
        _carbRatio.Object,
        _sensitivity.Object,
        _targets.Object,
        _therapySettings.Object,
        _patientRecords.Object,
        new ProfileVersionCache(TestTenantCache.Create(_cache)),
        _aps.Object,
        _stateSpans.Object);

    private void Spans(params ProfileSpan[] spans) =>
        _activeProfile
            .Setup(a => a.GetProfileSpansForRangeAsync(From, To, It.IsAny<CancellationToken>()))
            .ReturnsAsync(spans);

    private void Sensitivity(params (int Hour, double Value)[] entries) =>
        _sensitivity.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new SensitivitySchedule
                {
                    Id = Guid.NewGuid(),
                    ProfileName = "Default",
                    Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(From - 24 * Hour).UtcDateTime,
                    Entries = Entries(entries),
                },
            ]);

    private void CarbRatio(long fromMills, double value) => CarbRatio((fromMills, value));

    private void CarbRatio(params (long From, double Value)[] newestFirst) =>
        _carbRatio.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync(newestFirst.Select(v => new CarbRatioSchedule
            {
                ProfileName = "Default",
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(v.From).UtcDateTime,
                Entries = Entries((0, v.Value)),
            }).ToArray());

    private void Targets(params (long From, double Low, double High)[] newestFirst) =>
        _targets.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync(newestFirst.Select(v => new TargetRangeSchedule
            {
                ProfileName = "Default",
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(v.From).UtcDateTime,
                Entries = [new TargetRangeEntry { TimeAsSeconds = 0, Low = v.Low, High = v.High }],
            }).ToArray());

    private void Cycles(params ApsLoopCycle[] cycles) =>
        _aps.Setup(a => a.GetLoopCyclesAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(cycles);

    private void BasalVersions(string profileName, params BasalSchedule[] newestFirst) =>
        _basal.Setup(r => r.GetByProfileNameAsync(profileName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(newestFirst);

    private static List<ScheduleEntry> Entries(params (int Hour, double Value)[] entries) =>
        [.. entries.Select(e => new ScheduleEntry { TimeAsSeconds = e.Hour * 3600, Value = e.Value })];

    private static BasalSchedule Basal(string profileName, long fromMills, params (int Hour, double Value)[] entries) => new()
    {
        Id = Guid.NewGuid(),
        ProfileName = profileName,
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(fromMills).UtcDateTime,
        Entries = Entries(entries),
    };

    [Fact]
    public async Task OneProfileUnchanged_IsOneVersionAndNoChange()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        BasalVersions("Default", Basal("Default", From - 24 * Hour, (0, 0.8), (6, 1.0)));

        var history = await Service().GetHistoryAsync(From, To);

        var only = history.Versions.Should().ContainSingle().Subject;
        only.StartMills.Should().Be(From);
        only.EndMills.Should().Be(To);
        only.Basal.Select(e => (e.TimeAsSeconds, e.Value)).Should().Equal((0, 0.8), (6 * 3600, 1.0));
        history.Changes.Should().BeEmpty();
    }

    [Fact]
    public async Task AnEditMidWindow_CutsAVersion_AndDiffsOnlyTheScheduleThatChanged()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        BasalVersions(
            "Default",
            Basal("Default", From + 10 * Hour, (0, 0.8), (6, 1.2)),
            Basal("Default", From - 24 * Hour, (0, 0.8), (6, 1.0)));

        var history = await Service().GetHistoryAsync(From, To);

        history.Versions.Select(v => (v.StartMills, v.EndMills)).Should().Equal((From, From + 10 * Hour), (From + 10 * Hour, To));
        var change = history.Changes.Should().ContainSingle().Subject;
        change.Mills.Should().Be(From + 10 * Hour);
        change.Activation.Should().BeNull();
        var basal = change.Attributes.Should().ContainSingle().Subject;
        basal.Attribute.Should().Be(ProfileAttribute.Basal);
        basal.Rows.Select(r => (r.TimeAsSeconds, r.Before, r.After, r.Changed))
            .Should().Equal((0, 0.8, 0.8, false), (6 * 3600, 1.0, 1.2, true));
    }

    [Fact]
    public async Task AReuploadOfTheSameSchedule_IsNotAChange()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        BasalVersions(
            "Default",
            Basal("Default", From + 10 * Hour, (0, 0.8)),
            Basal("Default", From - 24 * Hour, (0, 0.8)));

        var history = await Service().GetHistoryAsync(From, To);

        history.Versions.Should().ContainSingle().Which.EndMills.Should().Be(To);
        history.Changes.Should().BeEmpty();
    }

    [Fact]
    public async Task ASwitchAapsNamedAfterAnother_IsShownByTheNameBothHave()
    {
        const string first = "Base@@@@@1700000000000";
        const string second = "Base@@@@@1700000900000";
        const string third = "Base@@@@@1700001800000";
        Spans(
            new ProfileSpan(first, From, From + 6 * Hour, null),
            new ProfileSpan(second, From + 6 * Hour, From + 12 * Hour, null),
            new ProfileSpan(third, From + 12 * Hour, To, null));
        BasalVersions(first, Basal(first, From - 24 * Hour, (0, 1.0)));
        BasalVersions(second, Basal(second, From - 24 * Hour, (0, 1.0)));
        BasalVersions(third, Basal(third, From - 24 * Hour, (0, 1.2)));

        var history = await Service().GetHistoryAsync(From, To);

        history.Versions.Select(v => (v.ProfileName, v.StartMills)).Should().Equal(("Base", From), ("Base", From + 12 * Hour));
        var change = history.Changes.Should().ContainSingle("a new name for the same values changes nothing a person can see").Subject;
        (change.PreviousProfileName, change.ProfileName).Should().Be(("Base", "Base"));
    }

    [Fact]
    public async Task APercentageSwitch_ScalesBasalForwardAndSensitivityInverse()
    {
        Spans(
            new ProfileSpan("Default", From, From + 12 * Hour, null),
            new ProfileSpan("Default", From + 12 * Hour, To, new CircadianAdjustment(80, 0)));
        BasalVersions("Default", Basal("Default", From - 24 * Hour, (0, 1.0)));
        _sensitivity.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new SensitivitySchedule
                {
                    Id = Guid.NewGuid(),
                    ProfileName = "Default",
                    Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(From - 24 * Hour).UtcDateTime,
                    Entries = Entries((0, 40)),
                },
            ]);

        var history = await Service().GetHistoryAsync(From, To);

        history.Versions.Should().HaveCount(2);
        history.Versions[1].Percentage.Should().Be(80);
        history.Versions[1].Basal.Single().Value.Should().Be(0.8);
        history.Versions[1].Sensitivity.Single().Value.Should().Be(50);
        var change = history.Changes.Single();
        change.PreviousPercentage.Should().BeNull();
        change.Percentage.Should().Be(80);
        change.Attributes.Select(a => a.Attribute).Should().Equal(ProfileAttribute.Basal, ProfileAttribute.Sensitivity);
    }

    [Fact]
    public async Task APercentageSwitch_ScalesTheCarbRatioInverse_AndTheLanesOnlyWhileItRuns()
    {
        Spans(
            new ProfileSpan("Default", From, From + 12 * Hour, new CircadianAdjustment(80, 0)),
            new ProfileSpan("Default", From + 12 * Hour, To, null));
        BasalVersions("Default", Basal("Default", From - 24 * Hour, (0, 1.0)));
        Sensitivity((0, 40));
        CarbRatio(From - 24 * Hour, 10);

        var history = await Service().GetHistoryAsync(From, To);
        var lanes = await Service().GetLanesAsync(From, To, loop: true, temporaryTargets: true);

        history.Versions.Select(v => v.CarbRatio.Single().Value).Should().Equal(12.5, 10);
        lanes.Basal.Select(s => (s.EndMills, s.Value, s.High)).Should().Equal((From + 12 * Hour, 0.8, null), (To, 1.0, null));
        lanes.Sensitivity.Select(s => (s.EndMills, s.Value)).Should().Equal((From + 12 * Hour, 50), (To, 40));
        lanes.CarbRatio.Select(s => (s.EndMills, s.Value)).Should().Equal((From + 12 * Hour, 12.5), (To, 10));
    }

    [Fact]
    public async Task EditsOfDifferentSchedules_EachCutAVersion_InOrder()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        BasalVersions("Default", Basal("Default", From + 18 * Hour, (0, 1.2)), Basal("Default", From - 24 * Hour, (0, 1.0)));
        CarbRatio((From + 15 * Hour, 12), (From - 24 * Hour, 10));
        Targets((From + 5 * Hour, 100, 120), (From - 24 * Hour, 90, 110));

        var versions = (await Service().GetHistoryAsync(From, To)).Versions;

        versions.Select(v => (v.StartMills - From) / Hour).Should().Equal(0, 5, 15, 18);
        versions.Select(v => (v.Basal.Single().Value, v.CarbRatio.Single().Value, v.Targets.Single().Value, v.Targets.Single().High))
            .Should().Equal((1.0, 10, 90, 110), (1.0, 10, 100, 120), (1.0, 12, 100, 120), (1.2, 12, 100, 120));
    }

    [Fact]
    public async Task ATargetWhoseHighAloneMoves_IsAChangeAndANewStep()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        Targets((From + 12 * Hour, 100, 140), (From - 24 * Hour, 100, 120));

        var change = (await Service().GetHistoryAsync(From, To)).Changes.Should().ContainSingle().Subject;
        var lanes = await Service().GetLanesAsync(From, To, loop: false, temporaryTargets: false);

        change.Attributes.Should().ContainSingle().Which.Attribute.Should().Be(ProfileAttribute.TargetRange);
        change.Attributes[0].Rows.Single().Should().BeEquivalentTo(new { BeforeHigh = 120.0, AfterHigh = 140.0, Changed = true });
        lanes.Targets.Select(s => (s.StartMills, s.EndMills, s.High)).Should().Equal(
            (From, From + 12 * Hour, 120), (From + 12 * Hour, To, 140));
    }

    [Fact]
    public async Task AChangeAtASwitch_CarriesTheSwitch()
    {
        var weekend = new ProfileActivation
        {
            Id = Guid.CreateVersion7(),
            BaseProfileName = "Default",
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(From + 12 * Hour).UtcDateTime,
            Percentage = 120,
        };
        _activations
            .Setup(a => a.GetRangeAsync(From, To, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ResolvedProfileSegment(From + 12 * Hour, To, new ResolvedProfileActivation(
                    weekend, "Default", ProfileScheduleSource.ProfileStore, null, new CircadianAdjustment(120, 0))),
            ]);
        Spans(
            new ProfileSpan("Default", From, From + 12 * Hour, null),
            new ProfileSpan("Default", From + 12 * Hour, To, new CircadianAdjustment(120, 0)));
        BasalVersions("Default", Basal("Default", From - 24 * Hour, (0, 1.0)));

        var change = (await Service().GetHistoryAsync(From, To)).Changes.Should().ContainSingle().Subject;

        change.Activation!.Id.Should().Be(weekend.Id);
    }

    [Fact]
    public async Task ATimeshift_AddsNothingToAScheduleTheProfileDoesNotHave()
    {
        Spans(new ProfileSpan("Default", From, To, new CircadianAdjustment(100, 2 * Hour)));
        BasalVersions("Default", Basal("Default", From - 24 * Hour, (0, 0.8)));

        var version = (await Service().GetHistoryAsync(From, To)).Versions.Single();

        version.Basal.Should().NotBeEmpty();
        version.Sensitivity.Should().BeEmpty();
        version.CarbRatio.Should().BeEmpty();
    }

    [Fact]
    public async Task ALoopCycleOfAProfileWithNoSensitivity_IsNoPoint()
    {
        Cycles(Cycle(From + 6 * Hour, 0.8));
        Spans(new ProfileSpan("Default", From, To, null));
        BasalVersions("Default", Basal("Default", From - 24 * Hour, (0, 1.0)));

        (await Service().GetLanesAsync(From, To, loop: true, temporaryTargets: false)).Loop.Should().BeEmpty();
    }

    [Fact]
    public async Task ALoopCycleBeforeTheFirstSensitivity_IsNoPoint()
    {
        Cycles(Cycle(From + 6 * Hour, 0.8));
        var without = new ProfileActivationSnapshot { Basal = Entries((0, 0.5)) };
        Spans(
            new ProfileSpan("Default", From, From + 12 * Hour, null, without),
            new ProfileSpan("Default", From + 12 * Hour, To, null));
        Sensitivity((0, 40));

        (await Service().GetLanesAsync(From, To, loop: true, temporaryTargets: false)).Loop.Should().BeEmpty();
    }

    [Fact]
    public async Task ALane_IsNotDrawnAcrossTheTimeWithNoSchedule()
    {
        var without = new ProfileActivationSnapshot { Basal = Entries((0, 0.5)) };
        Spans(
            new ProfileSpan("Default", From, From + 10 * Hour, null),
            new ProfileSpan("Default", From + 10 * Hour, From + 12 * Hour, null, without),
            new ProfileSpan("Default", From + 12 * Hour, To, null));
        Sensitivity((0, 40));

        var lanes = await Service().GetLanesAsync(From, To, loop: false, temporaryTargets: false);

        lanes.Sensitivity.Select(s => (s.StartMills, s.EndMills)).Should().Equal(
            (From, From + 10 * Hour), (From + 12 * Hour, To));
    }

    [Fact]
    public async Task ALaneOfTargets_CarriesTheLowAndTheHigh()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        Targets((From - 24 * Hour, 90, 110));

        var lanes = await Service().GetLanesAsync(From, To, loop: true, temporaryTargets: true);

        lanes.Targets.Select(s => (s.StartMills, s.EndMills, s.Value, s.High)).Should().Equal((From, To, 90, 110));
    }

    [Fact]
    public async Task ATemporaryTargetWithOneBound_IsThatBound()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        TargetsStored(OneBound(2, "targetTop"), OneBound(4, "targetBottom"));

        var lanes = await Service().GetLanesAsync(From, To, loop: true, temporaryTargets: true);

        lanes.TemporaryTargets!.Select(s => (s.Value, s.High)).Should().Equal((150, 150), (150, 150));

        static StateSpan OneBound(int hour, string bound) => new()
        {
            Id = Guid.NewGuid().ToString(),
            Category = StateSpanCategory.TemporaryTarget,
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(From + hour * Hour).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(From + (hour + 1) * Hour).UtcDateTime,
            Metadata = new Dictionary<string, object> { [bound] = 150.0 },
        };
    }

    [Fact]
    public async Task ATimeshift_StartsEachEntryThatManyHoursLater()
    {
        Spans(new ProfileSpan("Default", From, To, new CircadianAdjustment(100, 2 * Hour)));
        BasalVersions("Default", Basal("Default", From - 24 * Hour, (0, 0.8), (6, 1.0)));

        var version = (await Service().GetHistoryAsync(From, To)).Versions.Single();

        version.TimeshiftHours.Should().Be(2);
        version.Basal.Select(e => (e.TimeAsSeconds, e.Value)).Should().Equal((0, 1.0), (2 * 3600, 0.8), (8 * 3600, 1.0));
    }

    [Fact]
    public async Task AShiftAlone_KeepsEachValueAsStored()
    {
        Spans(new ProfileSpan("Default", From, To, new CircadianAdjustment(100, 2 * Hour)));
        BasalVersions("Default", Basal("Default", From - 24 * Hour, (0, 0.123456)));

        var version = (await Service().GetHistoryAsync(From, To)).Versions.Single();

        version.Basal.Select(e => e.Value).Should().AllBeEquivalentTo(0.123456);
    }

    [Fact]
    public async Task AnActivationSnapshot_IsReadInPlaceOfTheStore()
    {
        var snapshot = new ProfileActivationSnapshot { Basal = Entries((0, 0.5)) };
        Spans(new ProfileSpan("Default", From, To, null, snapshot, new CircadianAdjustment(50, 0)));
        BasalVersions("Default", Basal("Default", From - 24 * Hour, (0, 1.0)));

        var version = (await Service().GetHistoryAsync(From, To)).Versions.Single();

        version.Basal.Single().Value.Should().Be(0.5);
        version.Percentage.Should().Be(50);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-10)]
    public async Task AStoredPercentageAtOrBelowZero_LeavesTheSchedulesUnscaled_AndKeepsTheTimeshift(int percentage)
    {
        Spans(new ProfileSpan(
            "Default", From, To, CircadianAdjustment.Of(new ProfileActivation { Percentage = percentage, TimeshiftMs = 2 * Hour })));
        BasalVersions("Default", Basal("Default", From - 24 * Hour, (0, 0.8), (6, 1.0)));

        var version = (await Service().GetHistoryAsync(From, To)).Versions.Single();
        var lanes = await Service().GetLanesAsync(From, To, loop: false, temporaryTargets: false);

        version.Percentage.Should().Be(100);
        version.TimeshiftHours.Should().Be(2);
        version.Basal.Select(e => (e.TimeAsSeconds, e.Value)).Should().Equal((0, 1.0), (2 * 3600, 0.8), (8 * 3600, 1.0));
        lanes.Basal.Select(s => (s.StartMills, s.EndMills, s.Value))
            .Should().Equal(
                (From, From + 2 * Hour - HalfMinute, 1.0),
                (From + 2 * Hour - HalfMinute, From + 8 * Hour - HalfMinute, 0.8),
                (From + 8 * Hour - HalfMinute, To, 1.0));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-10)]
    public async Task AStoredPercentageAtOrBelowZero_WithNoTimeshift_IsNoAdjustment(int percentage)
    {
        Spans(new ProfileSpan("Default", From, To, CircadianAdjustment.Of(new ProfileActivation { Percentage = percentage })));
        BasalVersions("Default", Basal("Default", From - 24 * Hour, (0, 0.8)));

        var version = (await Service().GetHistoryAsync(From, To)).Versions.Single();

        version.Percentage.Should().BeNull();
        version.Basal.Single().Value.Should().Be(0.8);
    }

    [Fact]
    public async Task ASettingsTimezoneChange_CutsAnActivationSnapshot()
    {
        var snapshot = new ProfileActivationSnapshot { Basal = Entries((0, 0.5)) };
        Spans(new ProfileSpan("Default", From, To, null, snapshot));
        _therapySettings.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new TherapySettings { ProfileName = "Default", Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(From + 12 * Hour).UtcDateTime, Timezone = "Etc/GMT-3" },
                new TherapySettings { ProfileName = "Default", Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(From - 24 * Hour).UtcDateTime, Timezone = "UTC" },
            ]);

        var history = await Service().GetHistoryAsync(From, To);

        history.Versions.Select(v => (v.StartMills, v.EndMills, v.Timezone))
            .Should().Equal((From, From + 12 * Hour, "UTC"), (From + 12 * Hour, To, "Etc/GMT-3"));
    }

    [Fact]
    public async Task Lanes_FollowTheScheduleInRealTime_AndMergeAcrossMidnightlessRepeats()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        BasalVersions("Default", Basal("Default", From - 24 * Hour, (0, 0.8), (6, 1.0)));

        var lanes = await Service().GetLanesAsync(From, To, loop: true, temporaryTargets: true);

        lanes.Basal.Select(s => (s.StartMills, s.EndMills, s.Value))
            .Should().Equal(
                (From, From + 6 * Hour - HalfMinute, 0.8),
                (From + 6 * Hour - HalfMinute, To - HalfMinute, 1.0),
                (To - HalfMinute, To, 0.8));
        lanes.Sensitivity.Should().BeEmpty();
    }

    /// <summary>
    /// Before the first entry a schedule reads its earliest, the first listed of two at one time, while the
    /// last listed is in force from then on.
    /// </summary>
    [Fact]
    public async Task HoursBeforeTheFirstEntry_ReadTheEarliestOne_InTheLaneAndTheVersion()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        BasalVersions("Default", Basal("Default", From - 24 * Hour, (6, 1.0), (6, 1.2), (22, 0.5)));

        var history = await Service().GetHistoryAsync(From, To);
        var lanes = await Service().GetLanesAsync(From, To, loop: true, temporaryTargets: true);

        lanes.Basal.Select(s => (s.StartMills, s.EndMills, s.Value)).Should().Equal(
            (From, From + 6 * Hour - HalfMinute, 1.0),
            (From + 6 * Hour - HalfMinute, From + 22 * Hour - HalfMinute, 1.2),
            (From + 22 * Hour - HalfMinute, To - HalfMinute, 0.5),
            (To - HalfMinute, To, 1.0));
        history.Versions.Single().Basal.Select(e => (e.TimeAsSeconds / 3600, e.Value))
            .Should().Equal((0, 1.0), (6, 1.2), (22, 0.5));
    }

    [Fact]
    public async Task Lanes_DivideTheScheduledSensitivityByTheLoopRatio()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        Sensitivity((0, 40), (12, 60));
        Cycles(
            Cycle(From - Hour, 1.5),
            Cycle(From + Hour, 0.8),
            Cycle(From + 2 * Hour, null),
            Cycle(From + 13 * Hour, 1.2));

        var lanes = await Service().GetLanesAsync(From, To, loop: true, temporaryTargets: true);

        lanes.Loop!.Select(p => (p.Mills, p.SensitivityRatio, p.Sensitivity))
            .Should().Equal((From + Hour, 0.8, 50), (From + 13 * Hour, 1.2, 50));
    }

    [Fact]
    public async Task Lanes_GiveNoLoopPointToACycleOutsideEverySensitivityStep()
    {
        var basalOnly = new ProfileActivationSnapshot { Basal = Entries((0, 0.8)) };
        Spans(
            new ProfileSpan("Default", From, From + 3 * Hour, null, basalOnly),
            new ProfileSpan("Default", From + 3 * Hour, From + 6 * Hour, null),
            new ProfileSpan("Default", From + 6 * Hour, From + 9 * Hour, null, basalOnly),
            new ProfileSpan("Default", From + 9 * Hour, From + 12 * Hour, null),
            new ProfileSpan("Default", From + 12 * Hour, To, null, basalOnly));
        Sensitivity((0, 40));
        Cycles([.. new[] { 1, 4, 7, 10, 12, 18 }.Select(h => Cycle(From + h * Hour, 0.8))]);

        var lanes = await Service().GetLanesAsync(From, To, loop: true, temporaryTargets: false);

        lanes.Loop!.Select(p => ((p.Mills - From) / Hour, p.Sensitivity)).Should().Equal((4, 50), (10, 50));
    }

    [Fact]
    public async Task Lanes_StartANewRunOfLoopPoints_OnlyWhereTwoAreFurtherApartThanTheLoopGap()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        Sensitivity((0, 40));
        var second = From + Hour + LoopHealthCalculator.LoopGapMs;
        var third = second + LoopHealthCalculator.LoopGapMs + 1;
        Cycles(Cycle(From + Hour, 1), Cycle(second, 1), Cycle(third, 1));

        var lanes = await Service().GetLanesAsync(From, To, loop: true, temporaryTargets: true);

        lanes.Loop!.Select(p => (p.Mills, p.StartsRun))
            .Should().Equal((From + Hour, false), (second, false), (third, true));
    }

    [Fact]
    public async Task Lanes_StartANewRunAfterCyclesThatReportNoRatio()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        Sensitivity((0, 40));
        Cycles(
            Cycle(From + 10 * Minute, 1),
            Cycle(From + 20 * Minute, null),
            Cycle(From + 30 * Minute, 1));

        var lanes = await Service().GetLanesAsync(From, To, loop: true, temporaryTargets: true);

        lanes.Loop!.Select(p => p.StartsRun).Should().Equal(false, true);
    }

    [Fact]
    public async Task Lanes_DoNotStartARunAtTheFirstLoopPoint_WhateverCycleIsBeforeTheWindow()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        Sensitivity((0, 40));
        Cycles(Cycle(From - 5 * Hour, 1), Cycle(From + Hour, 1));

        var lanes = await Service().GetLanesAsync(From, To, loop: true, temporaryTargets: true);

        lanes.Loop.Should().ContainSingle().Which.StartsRun.Should().BeFalse();
    }

    [Fact]
    public async Task Lanes_ReadTemporaryTargetsInMgdl_ClippedToTheWindow_WithoutCancelledOnes()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        TargetsStored(
            Target(From + 2 * Hour, From + 3 * Hour, nameof(TemporaryTargetState.Cancelled), 100, 100, null),
            Target(From - Hour, From + Hour, nameof(TemporaryTargetState.Active), 8, 7, "mmol"));

        var lanes = await Service().GetLanesAsync(From, To, loop: true, temporaryTargets: true);

        var only = lanes.TemporaryTargets.Should().ContainSingle().Subject;
        only.StartMills.Should().Be(From);
        only.EndMills.Should().Be(From + Hour);
        only.Value.Should().BeApproximately(126, 0.5);
        only.High.Should().BeApproximately(144, 0.5);
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("CaNcElLeD")]
    public async Task Lanes_LeaveOutACancelledTemporaryTargetInAnyCase(string state)
    {
        Spans(new ProfileSpan("Default", From, To, null));
        TargetsStored(Target(From + 2 * Hour, From + 3 * Hour, state, 100, 100, null));

        var lanes = await Service().GetLanesAsync(From, To, loop: true, temporaryTargets: true);

        lanes.TemporaryTargets.Should().BeEmpty();
    }

    [Fact]
    public async Task Lanes_EndATemporaryTargetAtItsCancel()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        TargetsStored(
            Target(From + Hour, From + 3 * Hour, nameof(TemporaryTargetState.Active), 140, 140, null),
            Target(From + 2 * Hour, null, nameof(TemporaryTargetState.Cancelled), 0, 0, null));

        var lanes = await Service().GetLanesAsync(From, To, loop: true, temporaryTargets: true);

        lanes.TemporaryTargets!.Select(t => (t.StartMills, t.EndMills)).Should().Equal((From + Hour, From + 2 * Hour));
    }

    [Fact]
    public async Task Lanes_LeaveOutWhatTheCallerMayNotRead()
    {
        Spans(new ProfileSpan("Default", From, To, null));

        var lanes = await Service().GetLanesAsync(From, To, loop: false, temporaryTargets: false);

        lanes.Loop.Should().BeNull();
        lanes.TemporaryTargets.Should().BeNull();
        _aps.Verify(
            a => a.GetLoopCyclesAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _stateSpans.Verify(
            s => s.GetByCategories(
                It.IsAny<IEnumerable<StateSpanCategory>>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private static ApsLoopCycle Cycle(long mills, double? ratio) => new()
    {
        Id = Guid.NewGuid(),
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(mills).UtcDateTime,
        SensitivityRatio = ratio,
    };

    private void TargetsStored(params StateSpan[] targets) => _stateSpans
        .Setup(s => s.GetByCategories(
            It.Is<IEnumerable<StateSpanCategory>>(c => c.Single() == StateSpanCategory.TemporaryTarget), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync(new Dictionary<StateSpanCategory, List<StateSpan>> { [StateSpanCategory.TemporaryTarget] = [.. targets] });

    private static StateSpan Target(long start, long? end, string state, double top, double bottom, string? units)
    {
        var metadata = new Dictionary<string, object> { ["targetTop"] = top, ["targetBottom"] = bottom };
        if (units is not null)
            metadata["units"] = units;
        return new StateSpan
        {
            Category = StateSpanCategory.TemporaryTarget,
            State = state,
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(start).UtcDateTime,
            EndTimestamp = end is { } e ? DateTimeOffset.FromUnixTimeMilliseconds(e).UtcDateTime : null,
            Metadata = metadata,
        };
    }

    [Fact]
    public async Task AnEditThatAddsATimeOfDay_ShowsTheRowItAdds()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        BasalVersions(
            "Default",
            Basal("Default", From + 10 * Hour, (0, 0.8), (6, 1.2)),
            Basal("Default", From - 24 * Hour, (0, 0.8)));

        var history = await Service().GetHistoryAsync(From, To);

        history.Changes.Single().Attributes.Single().Rows.Select(r => (r.TimeAsSeconds, r.Before, r.After, r.Changed))
            .Should().Equal((0, 0.8, 0.8, false), (6 * 3600, 0.8, 1.2, true));
    }

    [Fact]
    public async Task ALaneOfTargets_StepsWhereOnlyTheHighChanges()
    {
        Spans(new ProfileSpan("Default", From, To, null));
        _targets.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new TargetRangeSchedule
            {
                ProfileName = "Default",
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(From - Hour).UtcDateTime,
                Entries =
                [
                    new TargetRangeEntry { TimeAsSeconds = 0, Low = 90, High = 110 },
                    new TargetRangeEntry { TimeAsSeconds = 12 * 3600, Low = 90, High = 140 },
                ],
            },
        ]);

        var lanes = await Service().GetLanesAsync(From, To, loop: false, temporaryTargets: false);

        lanes.Targets.Select(t => (t.StartMills, t.EndMills, t.Value, t.High)).Should().Equal(
            (From, From + 12 * Hour - HalfMinute, 90, 110), (From + 12 * Hour - HalfMinute, To - HalfMinute, 90, 140),
            (To - HalfMinute, To, 90, 110));
    }

    [Fact]
    public async Task TwoLongVersions_AreComparedInOneWalkOverTheirRows()
    {
        const int Entries = 16_000;
        BasalSchedule Version(long from, double value) => new()
        {
            ProfileName = "Default",
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(from).UtcDateTime,
            Entries = [.. Enumerable.Range(0, Entries).Select(i => new ScheduleEntry { TimeAsSeconds = i * 5, Value = value + i % 2 })],
        };
        BasalVersions("Default", Version(From + 12 * Hour, 2), Version(From - Hour, 1));
        Spans(new ProfileSpan("Default", From, To, null));
        var service = Service();
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var history = await service.GetHistoryAsync(From, To);

        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        var rows = history.Changes.Should().ContainSingle().Subject.Attributes.Should().ContainSingle().Subject.Rows;
        rows.Should().HaveCount(Entries);
        rows[^1].Should().BeEquivalentTo(new { TimeAsSeconds = (Entries - 1) * 5, Before = 2.0, After = 3.0, Changed = true });
    }
}
