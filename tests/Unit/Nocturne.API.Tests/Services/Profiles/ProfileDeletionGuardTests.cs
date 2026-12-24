using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Profiles;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Profiles;

/// <summary>
/// Which profiles a delete is refused for, and that the reason the profile page is given is the one the
/// delete answers.
/// </summary>
[Trait("Category", "Unit")]
public class ProfileDeletionGuardTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db =
        TestDbContextFactory.CreateSqliteWithTenant(Guid.Parse("00000000-0000-0000-0000-000000000001"));
    private readonly NocturneDbContext _context;
    private readonly TestNocturneDbContextFactory _factory;
    private readonly TestAuditActor _audit = new() { SubjectName = "tester" };

    public ProfileDeletionGuardTests()
    {
        _context = _db.CreateContext();
        _factory = new TestNocturneDbContextFactory(_context);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private TherapySettingsRepository Settings =>
        new(_factory, _audit, NullLogger<TherapySettingsRepository>.Instance);

    private ProfileActivationRepository Activations => ProfileActivationTestDeps.Repository(_factory);

    /// <summary>One service per call, as each request has its own scope.</summary>
    private ProfileDeletionService Service() => new(
        _factory, new ProfileStoreTimelineSource(Settings), _audit, Mock.Of<ILoopClosedLoopStamper>(),
        new FakeTimeProvider(Now), NullLogger<ProfileDeletionService>.Instance);

    private async Task<Guid> StoreAsync(
        string document, string store, int days, bool isDefault = false, string? documentDefault = null) =>
        (await Settings.CreateAsync(
            new TherapySettings
            {
                LegacyId = $"{document}:{store}",
                ProfileName = store,
                Timestamp = Now.AddDays(days),
                IsDefault = isDefault,
                DocumentDefaultProfile = documentDefault,
            },
            WriteOrigin.Live)).Id;

    private Task SwitchAsync(
        string profile, int startHours, int? endHours = null,
        ProfileActivationPhase phase = ProfileActivationPhase.Requested, bool recordedHere = false) =>
        Activations.CreateAsync(
            new ProfileActivation
            {
                BaseProfileName = profile,
                StartTimestamp = Now.AddHours(startHours),
                EndTimestamp = endHours is { } end ? Now.AddHours(end) : null,
                RequestedDurationMs = endHours is { } until ? (until - startHours) * 3_600_000L : null,
                Phase = phase,
                Origin = recordedHere ? ProfileActivationOrigin.User : ProfileActivationOrigin.Uploader,
                DataSource = recordedHere ? DataSources.ManualEntry : "test-uploader",
            },
            WriteOrigin.Live);

    private async Task<ProfileStanding> StandingOf(string profile) =>
        (await Service().GetStandingsAsync()).Single(s => s.ProfileName == profile);

    /// <summary>The refusal the page is given, once the delete has answered the same.</summary>
    private async Task<ProfileDeletionRefusal> RefusalOf(string profile)
    {
        var shown = await StandingOf(profile);

        var answered = await Service().DeleteByProfileNameAsync(profile);

        answered.Refusal.Should().Be(shown.DeleteRefusal, "the page shows the reason the delete answers");
        answered.DefaultFrom.Should().Be(shown.DefaultFrom);
        (await Settings.GetProfileNamesAsync()).Contains(profile).Should().Be(!answered.Deleted);
        return answered.Refusal;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Missing")]
    public async Task WithNoUsableDocumentDefault_TheProfileTheResolversRead_IsRefused(string? documentDefault)
    {
        await StoreAsync("doc", "Alpha", -1, documentDefault: documentDefault);
        await StoreAsync("doc", "Default", -1, documentDefault: documentDefault);
        var resolver = new ActiveProfileResolver(
            Mock.Of<IProfileActivationResolver>(), Mock.Of<IProfileActivationRepository>(),
            new ProfileStoreTimelineSource(Settings));
        (await resolver.GetDefaultProfileNameAsync(new DateTimeOffset(Now).ToUnixTimeMilliseconds()))
            .Should().Be("Default");

        (await RefusalOf("Default")).Should().Be(ProfileDeletionRefusal.DefaultProfile);
        (await RefusalOf("Alpha")).Should().Be(ProfileDeletionRefusal.None);
    }

    [Fact]
    public async Task AMarkOnAnOlderVersion_StillProtectsTheProfile()
    {
        await StoreAsync("old", "Night", -5, isDefault: true);
        await StoreAsync("new", "Day", -1);
        await StoreAsync("new", "Night", -1);

        (await RefusalOf("Night")).Should().Be(ProfileDeletionRefusal.DefaultProfile);
    }

    [Fact]
    public async Task TheOnlyProfile_IsRefused_AndHasNothingToChoose()
    {
        await StoreAsync("doc", "Solo", -1);

        (await StandingOf("Solo")).CanMakeDefault.Should().BeFalse();
        (await RefusalOf("Solo")).Should().Be(ProfileDeletionRefusal.OnlyProfile);
    }

    [Fact]
    public async Task TheDefaultOfADocumentThatStartsLater_IsRefusedWithItsDate_UntilAnotherIsChosen()
    {
        var day = await StoreAsync("now", "Day", -1, documentDefault: "Day");
        await StoreAsync("now", "Night", -1, documentDefault: "Day");
        await StoreAsync("later", "Day", 2, documentDefault: "Night");
        await StoreAsync("later", "Night", 2, isDefault: true, documentDefault: "Night");

        (await StandingOf("Night")).DefaultFrom.Should().Be(Now.AddDays(2));
        (await RefusalOf("Night")).Should().Be(ProfileDeletionRefusal.DefaultLater);
        (await RefusalOf("Day")).Should().Be(ProfileDeletionRefusal.DefaultProfile);
        (await StandingOf("Day")).CanMakeDefault.Should().BeTrue("the later document has another default");

        await Settings.SetDefaultAsync(day);

        (await StandingOf("Day")).CanMakeDefault.Should().BeFalse();
        (await RefusalOf("Night")).Should().Be(ProfileDeletionRefusal.None);
    }

    [Theory]
    [InlineData(-3, null)]
    [InlineData(-3, 2)]
    [InlineData(4, 6)]
    [InlineData(4, null)]
    public async Task AProfileThatARunningOrPlannedSwitchNames_IsRefused(int startHours, int? endHours)
    {
        await StoreAsync("doc", "Day", -1, isDefault: true);
        await StoreAsync("doc", "Night", -1);
        await SwitchAsync("Night", startHours, endHours);

        (await RefusalOf("Night")).Should().Be(ProfileDeletionRefusal.NamedByProfileSwitch);
    }

    [Fact]
    public async Task APermanentSwitchUnderATemporaryOne_StillProtectsItsProfile()
    {
        await StoreAsync("doc", "Day", -1, isDefault: true);
        await StoreAsync("doc", "Night", -1);
        await StoreAsync("doc", "Sport", -1);
        await SwitchAsync("Night", -10);
        await SwitchAsync("Sport", -1, 1);

        (await RefusalOf("Night")).Should().Be(ProfileDeletionRefusal.NamedByProfileSwitch);
        (await RefusalOf("Sport")).Should().Be(ProfileDeletionRefusal.NamedByProfileSwitch);
    }

    [Fact]
    public async Task AnEndedSwitch_DoesNotProtectItsProfile()
    {
        await StoreAsync("doc", "Day", -1, isDefault: true);
        await StoreAsync("doc", "Night", -1);
        await SwitchAsync("Night", -3, -1);

        (await RefusalOf("Night")).Should().Be(ProfileDeletionRefusal.None);
    }

    [Fact]
    public async Task ARecordedSwitchThatDoesNotApply_DoesNotProtectItsProfile()
    {
        await StoreAsync("doc", "Day", -1, isDefault: true);
        await StoreAsync("doc", "Night", -1);
        await SwitchAsync("Day", -10, phase: ProfileActivationPhase.Effective);
        await SwitchAsync("Night", -3, recordedHere: true);

        (await RefusalOf("Night")).Should().Be(
            ProfileDeletionRefusal.None, "the pump reports its own profile, so the recorded switch is not read");
    }

    [Fact]
    public async Task TheStandingsOfEveryProfile_CostOneReadOfTheStore()
    {
        var settings = new Mock<ITherapySettingsRepository>();
        settings.Setup(r => r.GetStoreIndexAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            new[] { "Day", "Night", "Sport" }.Select(n => new ProfileStoreRow("doc", true, n, Now.AddDays(-1), n == "Day")).ToList());
        var service = new ProfileDeletionService(
            _factory, new ProfileStoreTimelineSource(settings.Object), _audit, Mock.Of<ILoopClosedLoopStamper>(),
            new FakeTimeProvider(Now), NullLogger<ProfileDeletionService>.Instance);

        (await service.GetStandingsAsync()).Select(s => s.ProfileName).Should().Equal("Day", "Night", "Sport");

        settings.Verify(r => r.GetStoreIndexAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WithNoProfile_ThereIsNoStanding()
    {
        (await Service().GetStandingsAsync()).Should().BeEmpty();
        (await Service().DeleteByProfileNameAsync("Default")).Refusal.Should().Be(ProfileDeletionRefusal.NotFound);
    }
}
