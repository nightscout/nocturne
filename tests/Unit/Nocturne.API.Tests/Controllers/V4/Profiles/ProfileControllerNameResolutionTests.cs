using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Controllers.V4.Profiles;
using Nocturne.API.Services.Profiles;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Profiles;

/// <summary>
/// How <c>set-default</c> resolves a caller-supplied profile name. Names are stored
/// case-sensitively, so a lenient match has to stop short of guessing between two profiles that
/// differ only by case.
/// </summary>
[Trait("Category", "Unit")]
public class ProfileControllerNameResolutionTests
{
    private readonly Mock<ITherapySettingsRepository> _therapyRepo = new();
    private readonly Mock<IProfileDeletionService> _deletionService = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly ProfileController _sut;

    public ProfileControllerNameResolutionTests()
    {
        _therapyRepo.Setup(r => r.SetDefaultAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _sut = new ProfileController(
            _therapyRepo.Object,
            Mock.Of<IBasalScheduleRepository>(),
            Mock.Of<ICarbRatioScheduleRepository>(),
            Mock.Of<ISensitivityScheduleRepository>(),
            Mock.Of<ITargetRangeScheduleRepository>(),
            Mock.Of<IProfileProjectionService>(),
            _deletionService.Object,
            TempBasalTestDeps.NoReresolution(),
            Mock.Of<ILoopClosedLoopStamper>(),
            Mock.Of<IRawMmolProfileDetector>(),
            Mock.Of<IProfileMoveStamper>(),
            HandEnteredProfileTestDeps.NoOrigins(),
            Mock.Of<IHandEnteredProfiles>(),
            HandEnteredProfileTestDeps.App());
    }

    private void Stored(params TherapySettings[] settings) =>
        _therapyRepo
            .Setup(r => r.GetAsync(null, null, null, null, 1000, 0, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(settings);

    private static TherapySettings Profile(string name, bool isDefault = false, int minutesOld = 0) => new()
    {
        Id = Guid.NewGuid(),
        ProfileName = name,
        IsDefault = isDefault,
        Timestamp = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc).AddMinutes(-minutesOld),
    };

    [Fact]
    public async Task SetDefault_PrefersAnExactMatch_OverADifferentlyCasedOne()
    {
        var lower = Profile("default", minutesOld: 10);
        var upper = Profile("Default", isDefault: true, minutesOld: 0);
        Stored(upper, lower);

        var result = await _sut.SetDefaultProfile("default", _time);

        result.Should().BeOfType<NoContentResult>();
        _therapyRepo.Verify(
            r => r.SetDefaultAsync(lower.Id, It.IsAny<CancellationToken>()),
            Times.Once,
            "the exactly-named profile is the one activated, not the newer differently-cased row");
    }

    [Fact]
    public async Task SetDefault_AcceptsADifferentCase_WhenOnlyOneProfileCouldBeMeant()
    {
        var stored = Profile("Default");
        Stored(stored);

        var result = await _sut.SetDefaultProfile("DEFAULT", _time);

        result.Should().BeOfType<NoContentResult>();
        _therapyRepo.Verify(
            r => r.SetDefaultAsync(stored.Id, It.IsAny<CancellationToken>()),
            Times.Once,
            "a lone candidate is unambiguous, so the lenient calls this endpoint has always served still work");
    }

    /// <summary>
    /// The pair that motivated this: <c>Default</c> relayed from an uploader beside the
    /// <c>default</c> a pump writes. Neither is the obvious intent, so neither is chosen.
    /// </summary>
    [Fact]
    public async Task SetDefault_RefusesToGuess_WhenTwoProfilesDifferOnlyByCase()
    {
        Stored(Profile("Default"), Profile("default", minutesOld: 10));

        var result = await _sut.SetDefaultProfile("DEFAULT", _time);

        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        problem.Value.Should().BeOfType<ProblemDetails>()
            .Which.Detail.Should().Contain("Default").And.Contain("default");

        _therapyRepo.Verify(
            r => r.SetDefaultAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task SetDefault_MarksTheVersionInForceNow_NotOneThatStartsLater()
    {
        var later = Profile("Night", minutesOld: -60);
        var now = Profile("Night", minutesOld: 60);
        Stored(later, now, Profile("Night", minutesOld: 120));

        (await _sut.SetDefaultProfile("Night", _time)).Should().BeOfType<NoContentResult>();

        _therapyRepo.Verify(r => r.SetDefaultAsync(now.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SetDefault_OfAProfileThatOnlyStartsLater_MarksThatVersion()
    {
        var later = Profile("Night", minutesOld: -60);
        Stored(later, Profile("Day", minutesOld: 60));

        (await _sut.SetDefaultProfile("Night", _time)).Should().BeOfType<NoContentResult>();

        _therapyRepo.Verify(r => r.SetDefaultAsync(later.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SetDefault_OfAProfileDeletedMeanwhile_IsNotFound()
    {
        Stored(Profile("Night"));
        _therapyRepo.Setup(r => r.SetDefaultAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        (await _sut.SetDefaultProfile("Night", _time)).Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task SetDefault_ReportsAnUnknownNameAsNotFound()
    {
        Stored(Profile("Default"));

        var result = await _sut.SetDefaultProfile("Nonexistent", _time);

        result.Should().BeOfType<NotFoundResult>();
    }

    [Theory]
    [InlineData(ProfileDeletionRefusal.DefaultProfile)]
    [InlineData(ProfileDeletionRefusal.DefaultLater)]
    [InlineData(ProfileDeletionRefusal.DefaultPlanned)]
    [InlineData(ProfileDeletionRefusal.OnlyProfile)]
    public async Task Delete_TranslatesARefusalIntoAConflictNamingTheProfile(ProfileDeletionRefusal refusal)
    {
        _deletionService
            .Setup(s => s.DeleteByProfileNameAsync("Default@@@@@1700000000000 (90%)", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProfileDeletionResult(refusal, 0));

        var result = await _sut.DeleteProfileByName("Default@@@@@1700000000000 (90%)");

        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        problem.Value.Should().BeOfType<ProblemDetails>()
            .Which.Detail.Should().Contain("'Default' ").And.NotContain("@@@@@");
    }

    [Fact]
    public async Task Delete_OfAProfileThatBecomesTheDefault_SaysWhenAndWhatToDo()
    {
        _deletionService
            .Setup(s => s.DeleteByProfileNameAsync("Night", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProfileDeletionResult(
                ProfileDeletionRefusal.DefaultLater, 0, new DateTime(2026, 5, 3, 8, 30, 0, DateTimeKind.Utc)));

        var result = await _sut.DeleteProfileByName("Night");

        result.Should().BeOfType<ObjectResult>().Which.Value.Should().BeOfType<ProblemDetails>()
            .Which.Detail.Should().Be(
                "'Night' becomes the default profile at 2026-05-03 08:30 UTC. "
                + "Make another profile the default first, then delete this one.");
    }

    [Fact]
    public async Task Delete_OfAPlannedDefault_SaysUntilWhenItStays()
    {
        _deletionService
            .Setup(s => s.DeleteByProfileNameAsync("Night", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProfileDeletionResult(
                ProfileDeletionRefusal.DefaultPlanned, 0, DefaultUntil: new DateTime(2026, 5, 6, 7, 0, 0, DateTimeKind.Utc)));

        var result = await _sut.DeleteProfileByName("Night");

        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Be(
            "A profile upload with a later start date has 'Night' as its default. "
            + "The profile cannot be deleted before 2026-05-06 07:00 UTC.");
    }

    [Fact]
    public async Task Delete_ReportsAnUnknownNameAsNotFound()
    {
        _deletionService
            .Setup(s => s.DeleteByProfileNameAsync("Nope", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProfileDeletionResult(ProfileDeletionRefusal.NotFound, 0));

        var result = await _sut.DeleteProfileByName("Nope");

        result.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task Delete_PassesTheNameThroughUntouched()
    {
        _deletionService
            .Setup(s => s.DeleteByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProfileDeletionResult(ProfileDeletionRefusal.None, 5));

        var result = await _sut.DeleteProfileByName("Default");

        result.Should().BeOfType<NoContentResult>();
        _deletionService.Verify(
            s => s.DeleteByProfileNameAsync("Default", It.IsAny<CancellationToken>()), Times.Once,
            "the delete never falls back to a case-insensitive match");
    }
}
