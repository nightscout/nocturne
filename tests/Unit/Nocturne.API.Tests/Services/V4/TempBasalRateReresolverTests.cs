using Nocturne.API.Tests.TestDoubles;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.V4;

public class TempBasalRateReresolverTests
{
    private static readonly DateTime VersionStart = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime NextVersionStart = VersionStart.AddDays(10);

    private readonly Mock<IBasalRateResolver> _basalRates = new();
    private readonly Mock<ITempBasalRepository> _tempBasals = new();
    private readonly Mock<IBasalScheduleRepository> _basalSchedules = new();
    private readonly Mock<ITherapySettingsRepository> _therapySettings = new();
    private readonly Mock<ITenantCache> _cache = new();
    private readonly ITenantCache _tenantCache = TestTenantCache.Create();

    public TempBasalRateReresolverTests()
    {
        _basalSchedules
            .Setup(r => r.GetByProfileNameAsync("Day", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new BasalSchedule { Timestamp = VersionStart }, new BasalSchedule { Timestamp = NextVersionStart }]);
        _therapySettings
            .Setup(r => r.GetByProfileNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _tempBasals
            .Setup(r => r.GetScheduleDerivedAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<(DateTime, Guid)?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(([], null));
        _tempBasals.Setup(r => r.HasScheduleDerivedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
    }

    private TempBasalRateReresolver Reresolver(
        IProfileActivationRepository? activations = null,
        Func<ProfileVersionCache, IBasalRateResolver>? basalRates = null)
    {
        var services = new ServiceCollection();
        services.AddScoped<ITenantAccessor>(_ => new SettableTenantAccessor());
        services.AddScoped(_ => Mock.Of<ICategoryReadContext>());
        services.AddScoped(_ => new ProfileVersionCache(_tenantCache));
        services.AddScoped(_ => _basalSchedules.Object);
        services.AddScoped(_ => _therapySettings.Object);
        services.AddScoped(_ => _tempBasals.Object);
        services.AddScoped(_ => activations ?? Mock.Of<IProfileActivationRepository>());
        services.AddScoped(_ => _cache.Object);
        services.AddScoped(sp => TempBasalTestDeps.Rates(
            basalRates?.Invoke(sp.GetRequiredService<ProfileVersionCache>()) ?? _basalRates.Object));

        var request = services.BuildServiceProvider().CreateScope().ServiceProvider;
        request.GetRequiredService<ITenantAccessor>().SetTenant(new TenantContext(Guid.CreateVersion7(), "t", "T", true, false));

        return new TempBasalRateReresolver(request, NullLogger<TempBasalRateReresolver>.Instance);
    }

    private static TempBasal Derived(DateTime start, double? rate, double percent = -50) => new()
    {
        Id = Guid.CreateVersion7(),
        StartTimestamp = start,
        Percent = percent,
        Rate = rate,
        ScheduledRate = rate is null ? null : rate * 2,
        RateFromSchedule = rate is not null,
    };

    private static BasalSchedule ScheduleOf(double rate) => new()
    {
        ProfileName = "Day",
        Timestamp = VersionStart,
        Entries = [new ScheduleEntry { TimeAsSeconds = 0, Value = rate }],
    };

    [Fact]
    public async Task TheReresolverLoadsEachProfileOnceFromTheRepositoryAndNotFromTheCache()
    {
        _basalSchedules
            .Setup(r => r.GetByProfileNameAsync("Day", It.IsAny<CancellationToken>()))
            .ReturnsAsync([ScheduleOf(2.0)]);
        await new ProfileVersionCache(_tenantCache).GetVersionsAsync(_basalSchedules.Object, "Day", default);
        _basalSchedules
            .Setup(r => r.GetByProfileNameAsync("Day", It.IsAny<CancellationToken>()))
            .ReturnsAsync([ScheduleOf(1.0)]);
        _basalSchedules.Invocations.Clear();

        var temps = Enumerable.Range(1, 4).Select(i => Derived(VersionStart.AddDays(i), 1.0)).ToList();
        _tempBasals
            .Setup(r => r.GetScheduleDerivedAsync(null, null, null, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((temps, null));
        var active = new Mock<IActiveProfileResolver>();
        active
            .Setup(r => r.GetActiveAtAsync(It.IsAny<IReadOnlyList<long>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<long> times, CancellationToken _) =>
                (IReadOnlyList<ActiveProfileAt>)times.Select(_ => new ActiveProfileAt("Day", null)).ToList());
        IBasalRateResolver RealRates(ProfileVersionCache versions) => new BasalRateResolver(
            _basalSchedules.Object, _therapySettings.Object, Mock.Of<IPatientRecordRepository>(),
            active.Object, versions, NullLogger<BasalRateResolver>.Instance);
        _tempBasals
            .Setup(r => r.SetScheduleDerivedRateAsync(It.IsAny<Guid>(), -50, It.IsAny<double?>(), It.IsAny<double?>(), It.IsAny<double?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        await Reresolver(basalRates: RealRates).AfterProfilesChangedAsync(CancellationToken.None);

        _basalSchedules.Verify(r => r.GetByProfileNameAsync("Day", It.IsAny<CancellationToken>()), Times.Once);
        _therapySettings.Verify(r => r.GetByProfileNameAsync("Day", It.IsAny<CancellationToken>()), Times.Once);
        foreach (var temp in temps)
            _tempBasals.Verify(r => r.SetScheduleDerivedRateAsync(temp.Id, -50, 1.0, 0.5, 1.0, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AfterSchedulesWritten_ReresolvesTheDerivedRatesTheVersionGoverns()
    {
        var stale = Derived(VersionStart.AddDays(1), 0.4);
        var unknown = Derived(VersionStart.AddDays(2), null);
        var current = Derived(VersionStart.AddDays(3), 0.5);
        _tempBasals
            .Setup(r => r.GetScheduleDerivedAsync(VersionStart, NextVersionStart, null, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(([stale, unknown, current], null));
        _basalRates.AnswersBasalRates(_ => 1.0);
        _tempBasals
            .Setup(r => r.SetScheduleDerivedRateAsync(It.IsAny<Guid>(), -50, It.IsAny<double?>(), 0.5, 1.0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var writtenBeforeClear = new List<int>();
        _cache
            .Setup(c => c.RemoveFamilyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => writtenBeforeClear.Add(_tempBasals.Invocations.Count(
                i => i.Method.Name == nameof(ITempBasalRepository.SetScheduleDerivedRateAsync))))
            .Returns(Task.CompletedTask);

        await Reresolver().AfterSchedulesWrittenAsync([("Day", VersionStart)], CancellationToken.None);

        writtenBeforeClear.Should().NotBeEmpty().And.OnlyContain(written => written == 2);
        _tempBasals.Verify(r => r.SetScheduleDerivedRateAsync(stale.Id, -50, 0.4, 0.5, 1.0, It.IsAny<CancellationToken>()), Times.Once);
        _tempBasals.Verify(r => r.SetScheduleDerivedRateAsync(unknown.Id, -50, null, 0.5, 1.0, It.IsAny<CancellationToken>()), Times.Once);
        _tempBasals.Verify(r => r.SetScheduleDerivedRateAsync(current.Id, It.IsAny<double>(), It.IsAny<double?>(),
            It.IsAny<double?>(), It.IsAny<double?>(), It.IsAny<CancellationToken>()), Times.Never);
        _cache.Verify(c => c.RemoveFamilyAsync(TenantCacheFamily.Statistics, It.IsAny<CancellationToken>()), Times.Once);
        _cache.Verify(c => c.RemoveFamilyAsync(TenantCacheFamily.Wrapped, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AfterSchedulesWritten_TheNewestVersionAlsoCoversTheTimeBeforeTheFirst()
    {
        await Reresolver().AfterSchedulesWrittenAsync([("Day", NextVersionStart)], CancellationToken.None);

        _tempBasals.Verify(r => r.GetScheduleDerivedAsync(null, VersionStart, null, It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        _tempBasals.Verify(r => r.GetScheduleDerivedAsync(NextVersionStart, null, null, It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AVersionMovedToAnotherTime_ReresolvesTheTempsOfBothTimes()
    {
        var (first, movedTo, second, movedFrom, third) = (
            VersionStart, VersionStart.AddDays(4), VersionStart.AddDays(9), VersionStart.AddDays(19), VersionStart.AddDays(29));
        _basalSchedules
            .Setup(r => r.GetByProfileNameAsync("Day", It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. new[] { first, movedTo, second, third }.Select(at => new BasalSchedule { Timestamp = at })]);

        await Reresolver().AfterSchedulesWrittenAsync([("Day", movedFrom), ("Day", movedTo)], CancellationToken.None);

        _tempBasals.Verify(r => r.GetScheduleDerivedAsync(movedTo, second, null, It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        _tempBasals.Verify(r => r.GetScheduleDerivedAsync(movedFrom, third, null, It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TheFirstVersionOfAProfile_CoversEveryTime()
    {
        _basalSchedules
            .Setup(r => r.GetByProfileNameAsync("New", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new BasalSchedule { Timestamp = VersionStart }]);

        await Reresolver().AfterSchedulesWrittenAsync([("New", VersionStart)], CancellationToken.None);

        _tempBasals.Verify(r => r.GetScheduleDerivedAsync(null, null, null, It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ASwitchInsideAnother_LeavesTheTimeAfterItCovered()
    {
        var start = VersionStart.AddDays(1);

        await Reresolver().AfterActivationsChangedAsync(
            [(start, start.AddHours(12)), (start.AddHours(1), start.AddHours(2))], CancellationToken.None);

        _tempBasals.Verify(r => r.GetScheduleDerivedAsync(
            start, start.AddHours(12), null, It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AZeroTemp_StillFollowsTheScheduledRateItWithholds()
    {
        var zero = Derived(VersionStart.AddDays(1), 0, percent: -100);
        zero.ScheduledRate = 1.0;
        _tempBasals
            .Setup(r => r.GetScheduleDerivedAsync(VersionStart, NextVersionStart, null, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(([zero], null));
        _basalRates.AnswersBasalRates(_ => 1.2);

        await Reresolver().AfterSchedulesWrittenAsync([("Day", VersionStart)], CancellationToken.None);

        _tempBasals.Verify(r => r.SetScheduleDerivedRateAsync(zero.Id, -100, 0, 0, 1.2, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task MoreTempsThanOnePageHolds_AreAllReresolved()
    {
        var temps = Enumerable.Range(1, 1000).Select(i => Derived(VersionStart.AddMinutes(i), 0.4)).ToList();
        var pages = 0;
        var written = new List<Guid>();
        _tempBasals
            .Setup(r => r.GetScheduleDerivedAsync(VersionStart, NextVersionStart, It.IsAny<(DateTime, Guid)?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback(() => pages++)
            .ReturnsAsync((DateTime? _, DateTime? _, (DateTime Start, Guid)? after, int _, CancellationToken _) =>
            {
                var page = temps.Where(t => after is null || t.StartTimestamp > after.Value.Start).Take(400).ToList();
                return (page, page.Count < 400 ? null : (page[^1].StartTimestamp, page[^1].Id));
            });
        _tempBasals
            .Setup(r => r.SetScheduleDerivedRateAsync(It.IsAny<Guid>(), -50, 0.4, 0.5, 1.0, It.IsAny<CancellationToken>()))
            .Callback((Guid id, double _, double? _, double? _, double? _, CancellationToken _) => written.Add(id))
            .ReturnsAsync(true);
        _basalRates.AnswersBasalRates(_ => 1.0);

        await Reresolver().AfterSchedulesWrittenAsync([("Day", VersionStart)], CancellationToken.None);

        pages.Should().BeGreaterThan(1);
        written.Should().Equal(temps.Select(t => t.Id));
    }

    [Fact]
    public async Task AFailureWhileReresolving_DoesNotFailTheWrite()
    {
        _tempBasals
            .Setup(r => r.GetScheduleDerivedAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<(DateTime, Guid)?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database went away"));

        var act = () => Reresolver().AfterSchedulesWrittenAsync([("Day", VersionStart)], CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task AnActivationWithNoEnd_IsOpenEnded()
    {
        var start = VersionStart.AddDays(1);

        await Reresolver().AfterActivationsChangedAsync([(start, null)], CancellationToken.None);

        _tempBasals.Verify(r => r.GetScheduleDerivedAsync(start, null, null, It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// A permanent activation P applies again after a temporary one T ends, so writing P re-resolves
    /// the temps after T as well, not only those before T starts.
    /// </summary>
    [Fact]
    public async Task APermanentActivationWrittenBeforeATemporaryOne_CoversTheTimeAfterItEnds()
    {
        var permanentStart = VersionStart.AddDays(1);
        var temporaryStart = permanentStart.AddHours(2);
        var afterTemporary = temporaryStart.AddHours(3);
        var tempAfter = Derived(afterTemporary, 0.4);
        _tempBasals
            .Setup(r => r.GetScheduleDerivedAsync(permanentStart, null, null, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(([tempAfter], null));
        _basalRates.AnswersBasalRates(_ => 1.5);
        _tempBasals
            .Setup(r => r.SetScheduleDerivedRateAsync(tempAfter.Id, -50, 0.4, 0.75, 1.5, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        await Reresolver().AfterActivationsChangedAsync(
            [(permanentStart, null), (temporaryStart, temporaryStart.AddHours(1))], CancellationToken.None);

        _tempBasals.Verify(r => r.SetScheduleDerivedRateAsync(tempAfter.Id, -50, 0.4, 0.75, 1.5, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ATenantWithNoScheduleDerivedRates_ReadsNoVersionsOrWindows()
    {
        _tempBasals.Setup(r => r.HasScheduleDerivedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);

        await Reresolver().AfterSchedulesWrittenAsync([("Day", VersionStart)], CancellationToken.None);

        _basalSchedules.Verify(r => r.GetByProfileNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _tempBasals.Verify(r => r.GetScheduleDerivedAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
            It.IsAny<(DateTime, Guid)?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DeletingTheLastVersion_CoversEveryTime()
    {
        _basalSchedules
            .Setup(r => r.GetByProfileNameAsync("Gone", It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        await Reresolver().AfterSchedulesWrittenAsync([("Gone", VersionStart)], CancellationToken.None);

        _tempBasals.Verify(r => r.GetScheduleDerivedAsync(null, null, null, It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}
