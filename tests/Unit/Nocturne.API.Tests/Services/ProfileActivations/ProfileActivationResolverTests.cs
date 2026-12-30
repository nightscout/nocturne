using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.ProfileActivations;

/// <summary>
/// Which <see cref="ProfileActivation"/> applies at a time and where its schedules come from, through
/// <see cref="ProfileActivationResolver"/> and the point resolvers that read it.
/// </summary>
public sealed class ProfileActivationResolverTests : IDisposable
{
    private const long Hour = 3_600_000;
    private const long T0 = 1_705_320_000_000;

    private readonly List<ProfileActivation> _stored = [];
    private readonly Mock<IProfileActivationRepository> _repository = new();
    private readonly Mock<ITherapySettingsRepository> _therapy = new();
    private readonly Mock<IBasalScheduleRepository> _basal = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly ScheduleConvention _convention = new();

    public ProfileActivationResolverTests()
    {
        _repository
            .Setup(r => r.GetOverlappingWithoutSnapshotsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, DateTime to, int _, CancellationToken _) => _stored
                .Where(a => a.StartTimestamp <= to && (a.EndTimestamp is null || a.EndTimestamp > from))
                .OrderBy(a => a.StartTimestamp)
                .Select(WithoutSnapshot)
                .ToList());
        _repository
            .Setup(r => r.GetByIdsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) => _stored.Where(a => ids.Contains(a.Id)).ToList());
        _repository
            .Setup(r => r.GetEffectiveSourcesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _stored
                .Where(a => a.Phase == ProfileActivationPhase.Effective)
                .GroupBy(a => (a.DataSource, a.App, a.EnteredBy))
                .Select(g => (g.Key.DataSource, g.Key.App, g.Key.EnteredBy, g.Min(a => a.StartTimestamp)))
                .ToList());

        _therapy.Setup(r => r.GetByProfileNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _therapy.Setup(r => r.GetDefaultsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _therapy.Setup(r => r.GetStoreIndexAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new ProfileStoreRow("document", true, "Default", At(-24 * Hour), false),
            new ProfileStoreRow("document", true, "Rhys", At(-24 * Hour), false),
        ]);
        _therapy.Setup(r => r.GetByProfileNameAsync("Rhys", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TherapySettings { ProfileName = "Rhys", Timestamp = At(-24 * Hour) }]);
        _basal.Setup(r => r.GetByProfileNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _basal.Setup(r => r.GetByProfileNameAsync("Rhys", It.IsAny<CancellationToken>()))
            .ReturnsAsync([Basal("Rhys", 1.0)]);
        _basal.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([Basal("Default", 0.5)]);
    }

    public void Dispose() => _cache.Dispose();

    private static ProfileActivation WithoutSnapshot(ProfileActivation stored) => new()
    {
        Id = stored.Id,
        StartTimestamp = stored.StartTimestamp,
        EndTimestamp = stored.EndTimestamp,
        RequestedDurationMs = stored.RequestedDurationMs,
        Phase = stored.Phase,
        BaseProfileName = stored.BaseProfileName,
        Percentage = stored.Percentage,
        TimeshiftMs = stored.TimeshiftMs,
        EnteredBy = stored.EnteredBy,
        App = stored.App,
        LegacyId = stored.LegacyId,
        SnapshotIsCustomized = stored.SnapshotIsCustomized,
        Origin = stored.Origin,
        DataSource = stored.DataSource,
        RequestedActivationId = stored.RequestedActivationId,
    };

    private static DateTime At(long offset) => DateTimeOffset.FromUnixTimeMilliseconds(T0 + offset).UtcDateTime;

    private static BasalSchedule Basal(string profile, double rate) => new()
    {
        ProfileName = profile,
        Timestamp = At(-24 * Hour),
        Entries = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = rate }],
    };

    private ProfileActivation Store(
        long start,
        string profile = "Rhys",
        ProfileActivationPhase phase = ProfileActivationPhase.Requested,
        long? durationMs = null,
        long? end = null,
        int percentage = 100,
        string? enteredBy = "careportal",
        ProfileActivationSnapshot? snapshot = null,
        bool customized = false,
        ProfileActivationOrigin origin = ProfileActivationOrigin.Uploader,
        string? dataSource = null)
    {
        var activation = new ProfileActivation
        {
            Id = Guid.CreateVersion7(),
            StartTimestamp = At(start),
            EndTimestamp = end is { } e ? At(e) : durationMs is { } d ? At(start + d) : null,
            RequestedDurationMs = durationMs,
            Phase = phase,
            BaseProfileName = profile,
            Percentage = percentage,
            EnteredBy = enteredBy,
            Snapshot = snapshot,
            SnapshotIsCustomized = customized,
            Origin = origin,
            DataSource = dataSource,
        };
        _stored.Add(activation);
        return activation;
    }

    private ProfileActivationResolver Resolver(
        Nocturne.API.Services.Caching.ITenantCache? cache = null, ScheduleConvention? convention = null)
    {
        cache ??= TestTenantCache.Create(_cache);
        return new ProfileActivationResolver(
            _repository.Object, new ProfileStoreTimelineSource(_therapy.Object), cache, convention ?? _convention);
    }

    private BasalRateResolver BasalRates(IProfileActivationResolver resolver) => new(
        _basal.Object,
        _therapy.Object,
        Mock.Of<IPatientRecordRepository>(),
        new ActiveProfileResolver(resolver, _repository.Object, new ProfileStoreTimelineSource(_therapy.Object)),
        new ProfileVersionCache(TestTenantCache.Create(_cache)),
        NullLogger<BasalRateResolver>.Instance);

    /// <summary>
    /// A reader without a cache partition, as a history-limited member is, reads the database for each lookup of
    /// the activations, so a point resolution makes one.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("Default")]
    public async Task AReaderWithoutACache_ReadsTheActivationsOncePerPointResolution(string? specProfile)
    {
        Store(-Hour, percentage: 150);
        var uncached = TestTenantCache.Create(_cache, partition: null);
        var stores = new ProfileStoreTimelineSource(_therapy.Object);
        var active = new ActiveProfileResolver(
            new ProfileActivationResolver(_repository.Object, stores, uncached, new ScheduleConvention()), _repository.Object, stores);
        var versions = new ProfileVersionCache(uncached);
        var patient = Mock.Of<IPatientRecordRepository>();
        var settings = new TherapySettingsResolver(
            _therapy.Object, Mock.Of<IPatientInsulinRepository>(), patient, active, versions, TimeProvider.System,
            NullLogger<TherapySettingsResolver>.Instance);
        var basal = new BasalRateResolver(
            _basal.Object, _therapy.Object, patient, active, versions, NullLogger<BasalRateResolver>.Instance);
        var timeline = new TherapyTimelineResolver(
            settings, active, _therapy.Object, patient, Mock.Of<ISensitivityScheduleRepository>(),
            Mock.Of<ICarbRatioScheduleRepository>(), versions, NullLogger<TherapyTimelineResolver>.Instance);

        async Task<int> ReadsOf(Func<Task> resolve)
        {
            _repository.Invocations.Clear();
            await resolve();
            return _repository.Invocations.Count(i => i.Method.Name == nameof(IProfileActivationRepository.GetOverlappingWithoutSnapshotsAsync));
        }

        (await ReadsOf(async () => (await basal.GetBasalRateAsync(T0, specProfile))
            .Should().Be(specProfile is null ? 1.5 : 0.75))).Should().Be(1);
        (await ReadsOf(() => timeline.GetSnapshotAtAsync(T0, specProfile))).Should().Be(1);

        var named = specProfile is null ? 1 : 0;
        (await ReadsOf(() => settings.GetDIAAsync(T0, specProfile))).Should().Be(named);
        (await ReadsOf(() => settings.GetCarbAbsorptionRateAsync(T0, specProfile))).Should().Be(named);
        (await ReadsOf(() => settings.GetTimezoneAsync(specProfile))).Should().Be(named);
    }

    private static ProfileActivationSnapshot Snapshot(double basal, bool everyKind = true) => new()
    {
        Basal = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = basal }],
        CarbRatio = everyKind ? [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 10 }] : null,
        Sensitivity = everyKind ? [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 50 }] : null,
        Targets = everyKind ? [new TargetRangeEntry { Time = "00:00", TimeAsSeconds = 0, Low = 90, High = 110 }] : null,
    };

    private void CapEachRead() =>
        _repository
            .Setup(r => r.GetOverlappingWithoutSnapshotsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, DateTime to, int limit, CancellationToken _) => _stored
                .Where(a => a.StartTimestamp <= to && (a.EndTimestamp is null || a.EndTimestamp > from))
                .OrderByDescending(a => a.StartTimestamp)
                .Take(limit)
                .Reverse()
                .Select(WithoutSnapshot)
                .ToList());

    /// <summary>
    /// The oldest switch runs under every other one, and each part of the range that is read has to find it again. What
    /// the parts say together is what one read of everything says.
    /// </summary>
    [Fact]
    public async Task ARangeWithMoreActivationsThanSomeReadsHold_IsGivenWhole()
    {
        CapEachRead();
        const long Minute = 60_000;
        const long Stored = Hour + 60_037 * Minute;
        _therapy.Setup(r => r.GetStoreIndexAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ProfileStoreRow("document", true, "Under", At(Stored), false)]);
        Store(0, "Under", origin: ProfileActivationOrigin.User, dataSource: "manual", enteredBy: null, snapshot: Snapshot(1, everyKind: false));
        for (var i = 0; i < 12_000; i++)
            Store(Hour + i * 10 * Minute, "Brief", i % 3 == 0 ? ProfileActivationPhase.Effective : ProfileActivationPhase.Requested,
                durationMs: i % 5 == 0 ? 25 * Minute : 5 * Minute, enteredBy: i % 3 == 0 ? "openaps://AndroidAPS" : "careportal");
        var to = T0 + Hour + 12_000 * 10 * Minute;
        using var held = new MemoryCache(new MemoryCacheOptions { TrackStatistics = true });

        var segments = await Resolver(TestTenantCache.Create(held)).GetRangeAsync(0, to).ToListAsync();

        segments.Select(s => (s.StartMills, s.EndMills, s.Active.Activation.Id)).Should().Equal(
            ProfileActivationSelection.Segments(_stored, 0, to).SelectMany(s => s.Active.BaseProfileName == "Under" && s.Start < T0 + Stored && T0 + Stored < s.End
                ? new[] { (s.Start, T0 + Stored, s.Active.Id), (T0 + Stored, s.End, s.Active.Id) }
                : [(s.Start, s.End, s.Active.Id)]));
        _repository.Invocations.Count(i => i.Method.Name == nameof(IProfileActivationRepository.GetOverlappingWithoutSnapshotsAsync))
            .Should().BeLessThan(12, "a part is split only while it is too long");
        held.Count.Should().BeLessThan(5, "the parts of a long history are not all held");
        _repository.Verify(
            r => r.GetByIdsAsync(It.Is<IReadOnlyCollection<Guid>>(ids => ids.Count > 500), It.IsAny<CancellationToken>()),
            Times.Never, "a page of a part is read whole at a time");
    }

    /// <summary>Splitting finds no part with fewer, so it has to end.</summary>
    [Fact]
    public async Task ARangeThatMoreActivationsCoverWhollyThanOneReadHolds_IsAnsweredFromTheNewest()
    {
        CapEachRead();
        for (var i = 0; i < 5_100; i++)
            Store(-Hour + i, "Rhys");

        var segment = (await Resolver().GetRangeAsync(T0, T0 + 24 * Hour).ToListAsync()).Should().ContainSingle().Subject;

        (segment.StartMills, segment.EndMills, segment.Active.Activation.Id).Should().Be((T0, T0 + 24 * Hour, _stored[^1].Id));
        _repository.Invocations.Count(i => i.Method.Name == nameof(IProfileActivationRepository.GetOverlappingWithoutSnapshotsAsync)).Should().Be(2);
    }

    /// <summary>
    /// A read of the activations spanning many times holds at most its cap, newest first; times whose
    /// read would reach it are read apart, so the oldest still resolve to the activation running then.
    /// </summary>
    [Fact]
    public async Task TimesSpanningMoreActivationsThanOneReadHoldsEachResolveToTheirOwn()
    {
        CapEachRead();
        var running = Store(0, "Rhys");
        const long Minute = 60_000;
        for (var i = 0; i < 5_001; i++)
            Store(Hour + i * Minute, "Brief", durationMs: Minute / 2);

        var resolved = await Resolver().GetAtAsync([T0 + Hour / 2, T0 + Hour + 5_000 * Minute + 1]);

        resolved[0]!.Activation.Id.Should().Be(running.Id);
        resolved[1]!.ProfileName.Should().Be("Brief");
    }

    [Fact]
    public async Task TheNewestStartWinsAmongTheActivationsRunning()
    {
        Store(0, "Weekday");
        var newer = Store(Hour, "Weekend");

        (await Resolver().GetAtAsync(T0 + 2 * Hour))!.Activation.Id.Should().Be(newer.Id);
    }

    [Fact]
    public async Task APermanentActivationAppliesUnderATemporaryOneAndAgainOnceItEnds()
    {
        var permanent = Store(0, "Weekday");
        var temporary = Store(Hour, "Sick", durationMs: Hour);

        var resolver = Resolver();
        (await resolver.GetAtAsync(T0 + Hour + Hour / 2))!.Activation.Id.Should().Be(temporary.Id);
        (await resolver.GetAtAsync(T0 + 3 * Hour))!.Activation.Id.Should().Be(permanent.Id);
    }

    [Fact]
    public async Task ThePermanentReadSkipsATemporaryActivationAndReadsTheOneItRunsOver()
    {
        var permanent = Store(0, "Weekday");
        var temporary = Store(Hour, "Sick", durationMs: Hour);
        var resolver = Resolver();

        (await resolver.GetAtAsync(T0 + Hour + Hour / 2))!.Activation.Id.Should().Be(temporary.Id);
        (await resolver.GetPermanentAtAsync(T0 + Hour + Hour / 2))!.Activation.Id.Should().Be(permanent.Id);
        (await resolver.GetPermanentAtAsync(T0 - Hour)).Should().BeNull("no permanent activation has started");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OfTwoActivationsAtOneInstant_TheOneRecordedLastApplies(bool lastIsReadFirst)
    {
        var first = Store(0, "Rhys");
        var last = Store(0, "Default");
        (first.Id, last.Id) = (Guid.Parse("00000000-0000-7000-8000-000000000001"), Guid.Parse("00000000-0000-7000-8000-000000000002"));
        if (lastIsReadFirst)
            _stored.Reverse();

        (await Resolver().GetAtAsync(T0 + Hour))!.Activation.Id.Should().Be(last.Id);
    }

    [Fact]
    public async Task APermanentActivationStartedDuringATemporaryOneWins()
    {
        Store(0, "Sick", durationMs: 3 * Hour);
        var permanent = Store(Hour, "Weekday");

        var resolver = Resolver();
        (await resolver.GetAtAsync(T0 + 2 * Hour))!.Activation.Id.Should().Be(permanent.Id);
        (await resolver.GetAtAsync(T0 + 4 * Hour))!.Activation.Id.Should().Be(permanent.Id);
    }

    [Fact]
    public async Task ASourceThatReportsWhatItsPumpRunsIsReadOnlyFromThoseReports()
    {
        var effective = Store(0, "Rhys", ProfileActivationPhase.Effective, enteredBy: "openaps://AndroidAPS");
        Store(Hour, "Weekend", ProfileActivationPhase.Requested, enteredBy: "openaps://AndroidAPS");

        (await Resolver().GetAtAsync(T0 + 2 * Hour))!.Activation.Id.Should().Be(effective.Id,
            "a switch the pump has not confirmed is not what it runs");
    }

    [Fact]
    public async Task ASourcesRequestsFromBeforeItFirstReportedWhatItsPumpRunsStillApply()
    {
        var before = Store(0, "Weekday", enteredBy: "openaps://AndroidAPS");
        var sick = Store(Hour, "Sick", durationMs: Hour, enteredBy: "openaps://AndroidAPS");
        var effective = Store(10 * Hour, "Rhys", ProfileActivationPhase.Effective, enteredBy: "openaps://AndroidAPS");
        Store(11 * Hour, "Weekend", enteredBy: "openaps://AndroidAPS");

        var resolver = Resolver();
        (await resolver.GetAtAsync(T0 + Hour / 2))!.Activation.Id.Should().Be(before.Id);
        (await resolver.GetAtAsync(T0 + Hour + Hour / 2))!.Activation.Id.Should().Be(sick.Id);
        (await resolver.GetAtAsync(T0 + 5 * Hour))!.Activation.Id.Should().Be(before.Id,
            "the source reported nothing yet, so its requests are what it ran");
        (await resolver.GetAtAsync(T0 + 12 * Hour))!.Activation.Id.Should().Be(effective.Id,
            "a request after its first report waits to be reported");
    }

    [Fact]
    public async Task ASourceThatNeverReportsWhatItsPumpRunsAppliesItsRequestsAtOnce()
    {
        Store(0, "Rhys", ProfileActivationPhase.Effective, enteredBy: "openaps://AndroidAPS");
        var careportal = Store(Hour, "Weekend", ProfileActivationPhase.Requested, enteredBy: "careportal");

        (await Resolver().GetAtAsync(T0 + 2 * Hour))!.Activation.Id.Should().Be(careportal.Id);
    }

    [Fact]
    public async Task ACustomizedSnapshotThatLacksAScheduleKind_OfAProfileTheStoreDoesNotHold_IsReadAndNotScaledAgain()
    {
        Store(0, "Holiday", ProfileActivationPhase.Effective, percentage: 150, snapshot: Snapshot(1.5, everyKind: false), customized: true);

        (await Resolver().GetAtAsync(T0 + Hour))!.Source.Should().Be(ProfileScheduleSource.CustomizedSnapshot);
        (await BasalRates(Resolver()).GetBasalRateAsync(T0 + Hour)).Should().Be(1.5);
    }

    [Fact]
    public async Task ASourceKnownByTwoNames_ReportsFromTheFirstOfThemOn()
    {
        var first = Store(0, "Rhys", ProfileActivationPhase.Effective, enteredBy: "openaps://AndroidAPS");
        Store(Hour, "Weekend", ProfileActivationPhase.Requested, enteredBy: "openaps://AndroidAPS");
        Store(5 * Hour, "Rhys", ProfileActivationPhase.Effective, enteredBy: null).App = "AAPS";

        (await Resolver().GetAtAsync(T0 + 2 * Hour))!.Activation.Id.Should().Be(first.Id);
    }

    [Fact]
    public async Task NoActivationLeavesTheProfileStoresDefault()
    {
        Store(Hour, "Rhys");

        (await Resolver().GetAtAsync(T0)).Should().BeNull();
        (await BasalRates(Resolver()).GetBasalRateAsync(T0)).Should().Be(0.5);
    }

    [Fact]
    public async Task NoActivationReadsTheTenantsDefaultStore_WhateverItIsNamed()
    {
        _therapy.Setup(r => r.GetStoreIndexAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ProfileStoreRow("document", true, "Loop Profile", At(-24 * Hour), true)]);
        _basal.Setup(r => r.GetByProfileNameAsync("Loop Profile", It.IsAny<CancellationToken>()))
            .ReturnsAsync([Basal("Loop Profile", 0.75)]);
        Store(Hour, "Weekend");

        (await BasalRates(Resolver()).GetBasalRateAsync(T0)).Should().Be(0.75);
        var batch = await BasalRates(Resolver()).BuildResolverAsync(T0, T0 + 2 * Hour);
        batch(T0).Should().Be(0.75, "the time before the activation is the default store's");
        batch(T0 + Hour + Hour / 2).Should().Be(0.75, "the store holds no Weekend, so the activation reads the default");
    }

    /// <summary>
    /// A document that arrives during a switch and changes whether the store holds the profile it names moves the
    /// switch between the stored schedules and those it was sent with, at the same moment for a range as for a time.
    /// </summary>
    [Theory]
    [InlineData("Default", "Rhys", false, 1.4, 2.0)]
    [InlineData("Rhys", "Default", false, 2.0, 1.4)]
    [InlineData("Rhys", "Default", true, 2.0, 0.7)]
    [InlineData("Rhys", "Rhys", false, 2.0, 2.0)]
    public async Task ADocumentThatArrivesDuringASwitch_ChangesARangeWhereItChangesTheLookup(
        string before, string after, bool customized, double rateBefore, double rateAfter)
    {
        _therapy.Setup(r => r.GetStoreIndexAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new ProfileStoreRow("first", true, before, At(-24 * Hour), false),
            new ProfileStoreRow("second", true, after, At(4 * Hour), true),
        ]);
        Store(0, "Rhys", percentage: 200, snapshot: Snapshot(0.7, everyKind: !customized), customized: customized);
        var rates = BasalRates(Resolver());
        var range = await rates.BuildResolverAsync(T0, T0 + 8 * Hour);
        var active = new ActiveProfileResolver(
            Resolver(), _repository.Object, new ProfileStoreTimelineSource(_therapy.Object));

        var spans = await active.GetProfileSpansForRangeAsync(T0, T0 + 8 * Hour);

        for (var t = T0; t < T0 + 8 * Hour; t += Hour)
        {
            var expected = t < T0 + 4 * Hour ? rateBefore : rateAfter;
            (await rates.GetBasalRateAsync(t)).Should().Be(expected);
            range(t).Should().Be(expected);

            var lookup = (await active.GetActiveAtAsync([t])).Single();
            var span = spans.Single(s => s.StartMills <= t && t < s.EndMills);
            span.ProfileName.Should().Be(lookup.ProfileName);
            span.Schedules.Should().BeSameAs(lookup.Active!.Schedules);
            span.Adjustment.Should().Be(lookup.Active.Scaling);
        }

        spans.Should().HaveCount(before == after ? 1 : 2);
    }

    [Fact]
    public async Task AStoreTheDocumentInForceDroppedIsReadFromTheBaseSnapshotScaled()
    {
        _therapy.Setup(r => r.GetStoreIndexAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new ProfileStoreRow("older", true, "Rhys", At(-48 * Hour), false),
            new ProfileStoreRow("newer", true, "Default", At(-24 * Hour), true),
        ]);
        Store(0, "Rhys", percentage: 200, snapshot: Snapshot(0.7));

        var active = (await Resolver().GetAtAsync(T0 + Hour))!;
        active.Source.Should().Be(ProfileScheduleSource.BaseSnapshot,
            "Nightscout reads a switch's own profile when the document in force does not hold its store");
        (await BasalRates(Resolver()).GetBasalRateAsync(T0 + Hour)).Should().BeApproximately(1.4, 1e-9);
    }

    [Fact]
    public async Task ASwitchFromBeforeTheFirstDocumentIsReadFromItsOwnSnapshot()
    {
        _therapy.Setup(r => r.GetStoreIndexAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ProfileStoreRow("document", true, "Rhys", At(2 * Hour), true)]);
        Store(0, "Rhys", percentage: 200, snapshot: Snapshot(0.7));

        var active = (await Resolver().GetAtAsync(T0 + Hour))!;
        active.Source.Should().Be(ProfileScheduleSource.BaseSnapshot,
            "no document holds Rhys yet, and the store's values are from after the switch");
        (await BasalRates(Resolver()).GetBasalRateAsync(T0 + Hour)).Should().BeApproximately(1.4, 1e-9);
    }

    [Fact]
    public async Task ACustomizedSnapshotIsReadAsUploadedAndNotScaledAgain()
    {
        Store(0, "Rhys", ProfileActivationPhase.Effective, percentage: 150, snapshot: Snapshot(1.5), customized: true,
            enteredBy: "openaps://AndroidAPS");

        var active = (await Resolver().GetAtAsync(T0 + Hour))!;
        active.Source.Should().Be(ProfileScheduleSource.CustomizedSnapshot);
        active.Scaling.Should().BeNull();
        (await BasalRates(Resolver()).GetBasalRateAsync(T0 + Hour)).Should().Be(1.5,
            "150% is already applied to the snapshot, so 2.25 would apply it twice");
    }

    /// <summary>
    /// The basal rates of many times read what the rate at each time reads, on both sides of a schedule
    /// boundary and of an activation boundary: a customized snapshot as uploaded, its timeshift already
    /// applied, then the store's schedule shifted and scaled by the activation after it.
    /// </summary>
    [Fact]
    public async Task TheRatesOfManyTimesAreTheRateAtEachTime()
    {
        _basal.Setup(r => r.GetByProfileNameAsync("Rhys", It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new BasalSchedule
            {
                ProfileName = "Rhys",
                Timestamp = At(-24 * Hour),
                Entries =
                [
                    new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 1.0 },
                    new ScheduleEntry { Time = "14:00", TimeAsSeconds = 14 * 3600, Value = 2.0 },
                ],
            },
        ]);
        var customized = Snapshot(0);
        customized.Basal =
        [
            new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 0.6 },
            new ScheduleEntry { Time = "10:00", TimeAsSeconds = 10 * 3600, Value = 0.9 },
        ];
        Store(-4 * Hour, "Rhys", ProfileActivationPhase.Effective, end: 0, percentage: 150, snapshot: customized,
            customized: true, enteredBy: "openaps://AndroidAPS").TimeshiftMs = 3 * Hour;
        Store(0, "Rhys", ProfileActivationPhase.Effective, percentage: 150, enteredBy: "openaps://AndroidAPS")
            .TimeshiftMs = 2 * Hour;
        long[] times = [T0 - 6 * Hour, T0 - 3 * Hour, T0 - Hour, T0 + Hour, T0 + 3 * Hour, T0 + 11 * Hour];
        var rates = BasalRates(Resolver());

        var many = await rates.FindBasalRatesAsync(times);
        var each = new List<double?>();
        foreach (var time in times)
            each.Add(await rates.GetBasalRateAsync(time));

        double?[] expected = [0.5, 0.6, 0.9, 1.5, 1.5, 3.0];
        many.Should().Equal(expected, (a, b) => a is { } x && b is { } y && Math.Abs(x - y) < 1e-9);
        each.Should().Equal(expected, (a, b) => a is { } x && b is { } y && Math.Abs(x - y) < 1e-9);
    }

    [Fact]
    public async Task ASpanOfACustomizedSnapshotCarriesThePercentageItWasUploadedWith()
    {
        Store(0, "Rhys", ProfileActivationPhase.Effective, percentage: 150, snapshot: Snapshot(1.5), customized: true,
            enteredBy: "openaps://AndroidAPS");

        var spans = await new ActiveProfileResolver(Resolver(), _repository.Object, new ProfileStoreTimelineSource(_therapy.Object))
            .GetProfileSpansForRangeAsync(T0 + Hour, T0 + 2 * Hour);

        var span = spans.Should().ContainSingle().Subject;
        span.Adjustment.Should().BeNull();
        span.AppliedAdjustment.Should().Be(new CircadianAdjustment(150, 0));
    }

    [Fact]
    public async Task ACustomizedSnapshotMissingAKindOfScheduleGivesWayToTheStoredProfileScaled()
    {
        Store(0, "Rhys", ProfileActivationPhase.Effective, percentage: 150, snapshot: Snapshot(9.9, everyKind: false),
            customized: true, enteredBy: "openaps://AndroidAPS");

        var active = (await Resolver().GetAtAsync(T0 + Hour))!;
        active.Source.Should().Be(ProfileScheduleSource.ProfileStore,
            "a snapshot of basal alone would leave the other schedules at the hard default");
        active.Scaling!.Percentage.Should().Be(150);
        (await BasalRates(Resolver()).GetBasalRateAsync(T0 + Hour)).Should().BeApproximately(1.5, 1e-9);
    }

    [Fact]
    public async Task AStoredProfileIsScaledByTheActivationsPercentage()
    {
        Store(0, "Rhys", percentage: 110, snapshot: Snapshot(9.9));

        var active = (await Resolver().GetAtAsync(T0 + Hour))!;
        active.Source.Should().Be(ProfileScheduleSource.ProfileStore, "the store holds Rhys, so its own snapshot is not read");
        (await BasalRates(Resolver()).GetBasalRateAsync(T0 + Hour)).Should().BeApproximately(1.1, 1e-9);
    }

    [Fact]
    public async Task AMissingStoredProfileIsReadFromTheBaseSnapshotScaled()
    {
        Store(0, "Holiday", percentage: 200, snapshot: Snapshot(0.7));

        var active = (await Resolver().GetAtAsync(T0 + Hour))!;
        active.Source.Should().Be(ProfileScheduleSource.BaseSnapshot);
        active.Scaling!.Percentage.Should().Be(200);
        (await BasalRates(Resolver()).GetBasalRateAsync(T0 + Hour)).Should().BeApproximately(1.4, 1e-9);
    }

    [Fact]
    public async Task ASwitchRecordedInNocturneReadsTheProfileAsItWasWhenRecorded()
    {
        Store(0, "Rhys", percentage: 110, snapshot: Snapshot(0.8),
            origin: ProfileActivationOrigin.User, dataSource: "manual", enteredBy: null);

        var active = (await Resolver().GetAtAsync(T0 + Hour))!;
        active.Source.Should().Be(ProfileScheduleSource.BaseSnapshot, "a later edit to Rhys must not rewrite the switch");
        (await BasalRates(Resolver()).GetBasalRateAsync(T0 + Hour)).Should().BeApproximately(0.88, 1e-9);
    }

    [Fact]
    public async Task ASwitchRecordedInNocturneIsIgnoredWhileAnAidSystemReportsWhatItsPumpRuns()
    {
        var reported = Store(0, "Rhys", ProfileActivationPhase.Effective, end: 3 * Hour, enteredBy: "openaps://AndroidAPS");
        var recorded = Store(Hour, "Rhys", percentage: 120,
            origin: ProfileActivationOrigin.User, dataSource: "manual", enteredBy: null);

        (await Resolver().GetAtAsync(T0 + 2 * Hour))!.Activation.Id.Should().Be(reported.Id,
            "the pump runs what it reports, however recent the recorded switch");
        (await Resolver().GetAtAsync(T0 + 4 * Hour))!.Activation.Id.Should().Be(recorded.Id,
            "once nothing reports, the recorded switch applies");
    }

    [Fact]
    public async Task ASwitchRecordedInNocturneAppliesBeforeAnAidSystemFirstReports()
    {
        var recorded = Store(0, "Rhys", percentage: 120,
            origin: ProfileActivationOrigin.User, dataSource: "manual", enteredBy: null);
        var reported = Store(2 * Hour, "Rhys", ProfileActivationPhase.Effective, enteredBy: "openaps://AndroidAPS");

        (await Resolver().GetAtAsync(T0 + Hour))!.Activation.Id.Should().Be(recorded.Id);
        (await Resolver().GetAtAsync(T0 + 3 * Hour))!.Activation.Id.Should().Be(reported.Id);
        (await Resolver().GetRangeAsync(T0, T0 + 3 * Hour).ToListAsync()).Select(s => (s.StartMills, s.Active.Activation.Id))
            .Should().Equal((T0, recorded.Id), (T0 + 2 * Hour, reported.Id));
    }

    [Fact]
    public async Task APersonsRequestIsNeverTakenForTheRequestOfASourceThatReportsWhatItsPumpRuns()
    {
        Store(0, "Rhys", ProfileActivationPhase.Effective, end: Hour, dataSource: "manual");
        var recorded = Store(2 * Hour, "Rhys", origin: ProfileActivationOrigin.User, dataSource: "manual");

        (await Resolver().GetAtAsync(T0 + 3 * Hour))!.Activation.Id.Should().Be(recorded.Id);
    }

    [Fact]
    public async Task ANewerProfileStoreDocumentDoesNotEndAPermanentActivation()
    {
        Store(0, "Rhys", percentage: 120);
        _therapy.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TherapySettings { ProfileName = "Default", Timestamp = At(Hour), IsDefault = true }]);

        (await Resolver().GetAtAsync(T0 + 2 * Hour))!.ProfileName.Should().Be("Rhys");
    }

    [Fact]
    public async Task ARecordedSwitchThatDoesNotApply_DoesNotCutWhatThePumpReports()
    {
        var reported = Store(Hour, "Rhys", ProfileActivationPhase.Effective, percentage: 150, enteredBy: "openaps://AndroidAPS");
        Store(3 * Hour, "Rhys", origin: ProfileActivationOrigin.User, dataSource: "manual", enteredBy: null);

        (await Resolver().GetRangeAsync(T0, T0 + 6 * Hour).ToListAsync()).Select(s => (s.StartMills - T0, s.EndMills - T0, s.Active.Activation.Id))
            .Should().Equal((Hour, 6 * Hour, reported.Id));
    }

    /// <summary>The schedules a segment names are read at its start, which is in the range and not where the switch began.</summary>
    [Fact]
    public async Task ASwitchRunningIntoTheRange_ReadsTheSchedulesOfTheRange()
    {
        _therapy.Setup(r => r.GetStoreIndexAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ProfileStoreRow("document", true, "Rhys", At(6 * Hour), false)]);
        Store(0, "Rhys", percentage: 200, snapshot: new ProfileActivationSnapshot { Basal = [new ScheduleEntry { Time = "00:00", Value = 0.7 }] });

        var segment = (await Resolver().GetRangeAsync(T0 + 8 * Hour, T0 + 10 * Hour).ToListAsync()).Should().ContainSingle().Subject;

        (segment.StartMills - T0, segment.EndMills - T0).Should().Be((8 * Hour, 10 * Hour));
        segment.Active.Source.Should().Be(ProfileScheduleSource.ProfileStore, "the store holds the profile by then");
    }

    [Fact]
    public async Task ARecordedSwitchWhoseSnapshotLacksASchedule_ReadsTheStoredProfile()
    {
        Store(0, "Rhys", origin: ProfileActivationOrigin.User, dataSource: "manual", enteredBy: null,
            snapshot: new ProfileActivationSnapshot { Basal = [new ScheduleEntry { Time = "00:00", Value = 0.7 }] });

        (await Resolver().GetAtAsync(T0 + Hour))!.Source.Should().Be(ProfileScheduleSource.ProfileStore);
    }

    [Fact]
    public async Task TheRangeIsCutAtEachChangeOfActivationAndLeavesGapsOut()
    {
        var weekday = Store(Hour, "Weekday");
        var sick = Store(2 * Hour, "Sick", durationMs: Hour);

        var segments = await Resolver().GetRangeAsync(T0, T0 + 5 * Hour).ToListAsync();

        segments.Select(s => (s.StartMills - T0, s.EndMills - T0, s.Active.Activation.Id)).Should().Equal(
            (Hour, 2 * Hour, weekday.Id),
            (2 * Hour, 3 * Hour, sick.Id),
            (3 * Hour, 5 * Hour, weekday.Id));
    }

    [Fact]
    public async Task ASwitchMidMinuteSplitsTheMinuteForAnEarlyThenALateLookup()
    {
        var old = Store(-Hour, "Old", end: 30_000);
        var switched = Store(30_000, "New");
        var resolver = Resolver();

        (await resolver.GetAtAsync(T0 + 10_000))!.Activation.Id.Should().Be(old.Id);
        (await resolver.GetAtAsync(T0 + 45_000))!.Activation.Id.Should().Be(switched.Id);
    }

    [Fact]
    public async Task ASwitchMidMinuteSplitsTheMinuteForALateThenAnEarlyLookup()
    {
        var old = Store(-Hour, "Old", end: 30_000);
        var switched = Store(30_000, "New");
        var resolver = Resolver();

        (await resolver.GetAtAsync(T0 + 45_000))!.Activation.Id.Should().Be(switched.Id);
        (await resolver.GetAtAsync(T0 + 10_000))!.Activation.Id.Should().Be(old.Id,
            "the minute's cached read starts at the minute, not at the first lookup");
    }

    [Fact]
    public async Task WithNoActivationBeforeASwitchMidMinuteALateLookupDoesNotLeakIntoAnEarlyOne()
    {
        var switched = Store(30_000, "New");
        var resolver = Resolver();

        (await resolver.GetAtAsync(T0 + 45_000))!.Activation.Id.Should().Be(switched.Id);
        (await resolver.GetAtAsync(T0 + 10_000)).Should().BeNull();
    }

    [Fact]
    public async Task WithNoActivationBeforeASwitchMidMinuteAnEarlyLookupDoesNotHideIt()
    {
        var switched = Store(30_000, "New");
        var resolver = Resolver();

        (await resolver.GetAtAsync(T0 + 10_000)).Should().BeNull();
        (await resolver.GetAtAsync(T0 + 45_000))!.Activation.Id.Should().Be(switched.Id);
    }

    [Fact]
    public async Task LookupsWithinOneMinuteShareOneRead()
    {
        Store(0, "Rhys");
        var resolver = Resolver();

        await resolver.GetAtAsync(T0 + 1_000);
        await resolver.GetAtAsync(T0 + 59_000);

        _repository.Verify(
            r => r.GetOverlappingWithoutSnapshotsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task AWriteClearsTheCachedActivations()
    {
        var cache = TestTenantCache.Create(_cache);
        var resolver = Resolver(cache);
        await resolver.GetAtAsync(T0 + Hour);

        var written = Store(0, "Rhys");
        await new LegacyReadCacheInvalidation(cache, NullLogger<LegacyReadCacheInvalidation>.Instance)
            .WrittenAsync([typeof(ProfileActivation)]);

        (await Resolver(cache).GetAtAsync(T0 + Hour))!.Activation.Id.Should().Be(written.Id);
    }

    [Theory]
    [MemberData(nameof(NarrowedReaders.All), MemberType = typeof(NarrowedReaders))]
    public async Task ANarrowedReaderNeverReadsTheOwnersCachedActivations(string reader)
    {
        Store(0, "Rhys");

        await Resolver().GetAtAsync(T0 + Hour);
        await Resolver(NarrowedReaders.Cache(reader, _cache)).GetAtAsync(T0 + Hour);

        _repository.Verify(
            r => r.GetOverlappingWithoutSnapshotsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task AnEffectiveActivationWithoutInsulinFallsBackToTheRequestItConfirms()
    {
        var requested = Store(0, "Rhys", enteredBy: "openaps://AndroidAPS",
            snapshot: new ProfileActivationSnapshot { Insulin = new TreatmentInsulinContext { InsulinName = "Fiasp", Dia = 5, Peak = 55 } });
        var effective = Store(Hour, "Rhys", ProfileActivationPhase.Effective, enteredBy: "openaps://AndroidAPS");
        effective.RequestedActivationId = requested.Id;
        _repository.Setup(r => r.GetByIdsAsync(It.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(requested.Id)), It.IsAny<CancellationToken>()))
            .ReturnsAsync([requested]);

        var insulin = await new ActiveProfileResolver(Resolver(), _repository.Object, new ProfileStoreTimelineSource(_therapy.Object)).GetActiveInsulinContextsAsync([T0 + 2 * Hour]);

        insulin[0]!.InsulinName.Should().Be("Fiasp");
    }

    private const long Midnight = T0 - 12 * Hour;
    private const long Minute = 60_000;

    private static List<ScheduleEntry> ChangesAtSix() =>
    [
        new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 0.8 },
        new ScheduleEntry { Time = "06:00", TimeAsSeconds = 6 * 3600, Value = 1.0 },
    ];

    private void RhysBasalChangesAtSix() =>
        _basal.Setup(r => r.GetByProfileNameAsync("Rhys", It.IsAny<CancellationToken>())).ReturnsAsync(
            [new BasalSchedule { ProfileName = "Rhys", Timestamp = At(-24 * Hour), Entries = ChangesAtSix() }]);

    private ProfileActivation Shifted(ProfileActivation activation, long timeshiftMs)
    {
        activation.TimeshiftMs = timeshiftMs;
        return activation;
    }

    /// <summary>A switch that arrived as a Nightscout treatment.</summary>
    private ProfileActivation Uploaded(ProfileActivation activation, long timeshiftMs)
    {
        activation.LegacyId = "65cf81bc436037528ec75fa5";
        return Shifted(activation, timeshiftMs);
    }

    /// <summary>An AAPS 3.x Profile Switch, uploaded with its profile in <c>profileJson</c>.</summary>
    private ProfileActivation AapsSwitch(int percentage, long timeshiftMs) =>
        Uploaded(Store(-24 * Hour, "Rhys", percentage: percentage, snapshot: Snapshot(9.9), enteredBy: "openaps://AndroidAPS"),
            timeshiftMs);

    /// <summary>A Profile Switch uploaded without <c>profileJson</c>, as the careportal sends one.</summary>
    private ProfileActivation PlainSwitch(int percentage, long timeshiftMs) =>
        Uploaded(Store(-24 * Hour, "Rhys", percentage: percentage), timeshiftMs);

    private void ReadAsNightscout() => _convention.Reading = ScheduleReading.Nightscout;

    private Task<double?> RateAt(long mills, string? profile = null) =>
        BasalRates(Resolver()).GetBasalRateAsync(mills, profile);

    [Fact]
    public async Task APlusTwoHourShiftStartsTheSixOClockBasalAtEight_InEveryV4BasalRead()
    {
        RhysBasalChangesAtSix();
        AapsSwitch(100, 2 * Hour);
        long[] times = [Midnight + 8 * Hour - Minute, Midnight + 8 * Hour];

        (await RateAt(times[0])).Should().Be(0.8);
        (await RateAt(times[1])).Should().Be(1.0);
        (await BasalRates(Resolver()).FindBasalRatesAsync(times)).Should().Equal(0.8, 1.0);
        var resolve = await BasalRates(Resolver()).BuildResolverAsync(Midnight, T0);
        times.Select(resolve).Should().Equal(0.8, 1.0);
        (await Segments(Resolver()).GetSegmentsAsync(times[0], times[1] + Minute).ToListAsync())
            .Select(s => (s.EndMills, s.UnitsPerHour))
            .Should().Equal((Midnight + 8 * Hour - 30_000, 0.8), (times[1] + Minute, 1.0));
    }

    [Fact]
    public async Task ABasalLookupIsAtTheNearestMinute()
    {
        RhysBasalChangesAtSix();
        AapsSwitch(100, 2 * Hour);

        (await RateAt(Midnight + 8 * Hour - 30_001)).Should().Be(0.8);
        (await RateAt(Midnight + 8 * Hour - 30_000)).Should().Be(1.0);
    }

    [Fact]
    public async Task AsNightscoutReadsIt_AnAapsSwitchWithItsProfileIsShiftedAndScaled()
    {
        ReadAsNightscout();
        RhysBasalChangesAtSix();
        AapsSwitch(150, 2 * Hour);

        (await RateAt(Midnight + 8 * Hour - Minute)).Should().BeApproximately(1.2, 1e-9);
        (await RateAt(Midnight + 8 * Hour)).Should().BeApproximately(1.5, 1e-9);
    }

    [Fact]
    public async Task AsNightscoutReadsIt_ACircadianPercentageSwitchIsScaledButNotShifted()
    {
        ReadAsNightscout();
        RhysBasalChangesAtSix();
        PlainSwitch(150, 2 * Hour).AdditionalProperties = new Dictionary<string, object?>
        {
            [Nocturne.Core.Models.ProfileSpanMetadata.CircadianPercentageProfileKey] = true,
        };

        (await RateAt(Midnight + 6 * Hour - Minute)).Should().BeApproximately(1.2, 1e-9);
        (await RateAt(Midnight + 6 * Hour)).Should().BeApproximately(1.5, 1e-9);
    }

    [Fact]
    public async Task AsAapsReadsIt_ACircadianPercentageSwitchIsShiftedToo()
    {
        RhysBasalChangesAtSix();
        PlainSwitch(150, 2 * Hour).AdditionalProperties = new Dictionary<string, object?>
        {
            [Nocturne.Core.Models.ProfileSpanMetadata.CircadianPercentageProfileKey] = true,
        };

        (await RateAt(Midnight + 6 * Hour)).Should().BeApproximately(1.2, 1e-9);
        (await RateAt(Midnight + 8 * Hour)).Should().BeApproximately(1.5, 1e-9);
    }

    [Fact]
    public async Task AsNightscoutReadsIt_ASwitchWithoutItsProfileKeepsTheScheduleAsStored()
    {
        ReadAsNightscout();
        RhysBasalChangesAtSix();
        PlainSwitch(150, 2 * Hour);

        (await RateAt(Midnight + 6 * Hour - Minute)).Should().Be(0.8);
        (await RateAt(Midnight + 6 * Hour)).Should().Be(1.0);
    }

    [Fact]
    public async Task AsAapsReadsIt_ASwitchWithoutItsProfileIsShiftedAndScaled()
    {
        RhysBasalChangesAtSix();
        PlainSwitch(150, 2 * Hour);

        (await RateAt(Midnight + 6 * Hour)).Should().BeApproximately(1.2, 1e-9);
        (await RateAt(Midnight + 8 * Hour)).Should().BeApproximately(1.5, 1e-9);
    }

    [Fact]
    public async Task AsNightscoutReadsIt_ASwitchUploadedWithoutAPercentageKeepsTheScheduleAsStored()
    {
        ReadAsNightscout();
        RhysBasalChangesAtSix();
        AapsSwitch(100, 2 * Hour).AdditionalProperties = new Dictionary<string, object?>
        {
            [ProfileActivationLegacyFields.PercentageOmittedKey] = true,
        };

        (await RateAt(Midnight + 6 * Hour)).Should().Be(1.0);
    }

    [Fact]
    public async Task AsNightscoutReadsIt_ASwitchWithOnlyItsInsulinKeepsTheScheduleAsStored()
    {
        ReadAsNightscout();
        RhysBasalChangesAtSix();
        PlainSwitch(150, 2 * Hour).Snapshot = new ProfileActivationSnapshot { Insulin = new TreatmentInsulinContext() };

        (await RateAt(Midnight + 6 * Hour)).Should().Be(1.0);
    }

    [Theory]
    [InlineData(ProfileActivationOrigin.Uploader)]
    [InlineData(ProfileActivationOrigin.Connector)]
    public async Task AsNightscoutReadsIt_ASwitchThatWasNeverATreatmentIsShiftedAndScaled(ProfileActivationOrigin origin)
    {
        ReadAsNightscout();
        RhysBasalChangesAtSix();
        Shifted(Store(-24 * Hour, "Rhys", percentage: 150, origin: origin), 2 * Hour);

        (await RateAt(Midnight + 8 * Hour - Minute)).Should().BeApproximately(1.2, 1e-9);
        (await RateAt(Midnight + 8 * Hour)).Should().BeApproximately(1.5, 1e-9);
    }

    [Fact]
    public async Task AsNightscoutReadsIt_ASwitchRecordedInNocturneIsShiftedAndScaled()
    {
        ReadAsNightscout();
        var snapshot = Snapshot(9.9);
        snapshot.Basal = ChangesAtSix();
        Shifted(Store(-24 * Hour, "Rhys", percentage: 150, enteredBy: null, snapshot: snapshot,
            origin: ProfileActivationOrigin.User, dataSource: "manual"), 2 * Hour);

        (await RateAt(Midnight + 8 * Hour - Minute)).Should().BeApproximately(1.2, 1e-9);
        (await RateAt(Midnight + 8 * Hour)).Should().BeApproximately(1.5, 1e-9);
    }

    [Fact]
    public async Task ABasalReadAsNightscoutReadsItIsNeverServedToAReadAsAapsReadsIt()
    {
        RhysBasalChangesAtSix();
        PlainSwitch(150, 2 * Hour);
        var cache = TestTenantCache.Create(_cache);
        var v1 = new ScheduleConvention { Reading = ScheduleReading.Nightscout };
        var v4 = new ScheduleConvention();

        async Task<double> RateAsync(ScheduleConvention convention) =>
            (await Segments(Resolver(cache, convention), cache)
                .GetSegmentsAsync(Midnight + 7 * Hour, Midnight + 7 * Hour + Minute).ToListAsync())
            .Single().UnitsPerHour;

        (await RateAsync(v1)).Should().Be(1.0);
        (await RateAsync(v4)).Should().BeApproximately(1.2, 1e-9);
        (await RateAsync(v1)).Should().Be(1.0);
    }

    private BasalSegmentService Segments(
        IProfileActivationResolver resolver,
        Nocturne.API.Services.Caching.ITenantCache? cache = null) => new(
        new ActiveProfileResolver(resolver, _repository.Object, new ProfileStoreTimelineSource(_therapy.Object)),
        _basal.Object,
        _therapy.Object,
        Mock.Of<IPatientRecordRepository>(),
        new ProfileVersionCache(cache ?? TestTenantCache.Create(new MemoryCache(new MemoryCacheOptions()))));

    [Fact]
    public async Task OfManyActivationsRunningAtOnce_OnlyTheOneInForceIsReadWhole()
    {
        for (var i = 0; i < 50; i++)
            Store(i * 1_000, "Rhys", snapshot: Snapshot(1 + i));

        var active = await Resolver().GetAtAsync(T0 + Hour);

        active!.Activation.Snapshot!.Basal!.Single().Value.Should().Be(50);
        _repository.Verify(
            r => r.GetByIdsAsync(It.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 1), It.IsAny<CancellationToken>()), Times.Once);
        _repository.Verify(
            r => r.GetByIdsAsync(It.Is<IReadOnlyCollection<Guid>>(ids => ids.Count != 1), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ARange_IsReadWholeOnceForEachRequest_AndLeavesNothingInTheSharedCache()
    {
        for (var i = 0; i < 3; i++)
            Store(i * 60_000L, "Rhys", snapshot: Snapshot(1 + i));

        var first = Resolver();
        (await first.GetRangeAsync(T0, T0 + Hour).ToListAsync()).Should().HaveCount(3);
        await first.GetRangeAsync(T0, T0 + Hour).ToListAsync();
        VerifyReadsWhole(1);
        await Resolver().GetRangeAsync(T0, T0 + Hour).ToListAsync();
        VerifyReadsWhole(2);
    }

    [Theory]
    [InlineData(1_000, 48, 1)]
    [InlineData(20_000, 288, 1)]
    [InlineData(ProfileActivationResolver.MaxCachedSize, 1, 2)]
    [InlineData(0, 2_000, 2)]
    public async Task OneActivation_IsSharedBetweenRequestsUpToItsSize(int textLength, int entries, int reads)
    {
        List<ScheduleEntry> schedule = [.. Enumerable.Range(0, entries).Select(i => new ScheduleEntry { TimeAsSeconds = i, Value = 1 })];
        var stored = Store(0, "Rhys", snapshot: new ProfileActivationSnapshot { Basal = schedule, CarbRatio = schedule, Sensitivity = schedule });
        stored.AdditionalProperties = new Dictionary<string, object?> { ["profileJson"] = new string('x', textLength) };

        for (var i = 0; i < 2; i++)
            (await Resolver().GetAtAsync(T0 + Hour))!.Activation.Snapshot!.Basal.Should().HaveCount(entries);

        VerifyReadsWhole(reads);
    }

    [Fact]
    public async Task AnActivationWrittenDuringARequest_IsReadAgainInIt()
    {
        var stored = Store(0, "Rhys", snapshot: Snapshot(1));
        var other = Store(60_000, "Rhys", snapshot: Snapshot(2));
        var resolver = Resolver();
        await resolver.GetRangeAsync(T0, T0 + Hour).ToListAsync();

        stored.Snapshot = Snapshot(3);
        stored.ModifiedAt = other.ModifiedAt.AddSeconds(1);

        (await resolver.GetRangeAsync(T0, T0 + Hour).ToListAsync())[0].Active.Activation.Snapshot!.Basal!.Single().Value.Should().Be(3);
    }

    private void VerifyReadsWhole(int times) => _repository.Verify(
        r => r.GetByIdsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()), Times.Exactly(times));
}
