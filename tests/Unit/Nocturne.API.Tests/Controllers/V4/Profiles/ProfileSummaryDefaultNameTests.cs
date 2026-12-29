using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Controllers.V4.Profiles;
using Nocturne.API.Services.Profiles;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Profiles;

/// <summary>
/// The default profile <c>GET /api/v4/profile/summary</c> names is the one the resolvers read now,
/// whatever row is marked and whatever profile switch is active.
/// </summary>
[Trait("Category", "Unit")]
public class ProfileSummaryDefaultNameTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly Mock<ITherapySettingsRepository> _therapy = new();

    private static TherapySettings Row(
        string document, string store, int daysOld, bool isDefault = false, string? documentDefault = null) => new()
        {
            Id = Guid.NewGuid(),
            LegacyId = $"{document}:{store}",
            ProfileName = store,
            Timestamp = Now.UtcDateTime.AddDays(-daysOld),
            IsDefault = isDefault,
            DocumentDefaultProfile = documentDefault,
        };

    private async Task<ProfileSummary> SummaryAsync(params TherapySettings[] rows)
    {
        _therapy
            .Setup(r => r.GetAsync(null, null, null, null, 1000, 0, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(rows);
        _therapy
            .Setup(r => r.GetStoreIndexAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(rows
                .Select(r => new ProfileStoreRow(
                    TherapySettings.DocumentIdOf(r), r.LegacyId is not null, r.ProfileName, r.Timestamp,
                    r.IsDefault, r.DocumentDefaultProfile))
                .ToList());

        var controller = new ProfileController(
            _therapy.Object,
            Mock.Of<IBasalScheduleRepository>(),
            Mock.Of<ICarbRatioScheduleRepository>(),
            Mock.Of<ISensitivityScheduleRepository>(),
            Mock.Of<ITargetRangeScheduleRepository>(),
            Mock.Of<IProfileProjectionService>(),
            Mock.Of<IProfileDeletionService>(),
            TempBasalTestDeps.NoReresolution(),
            Mock.Of<ILoopClosedLoopStamper>(),
            Mock.Of<IRawMmolProfileDetector>(),
            Mock.Of<IProfileMoveStamper>(),
            HandEnteredProfileTestDeps.NoOrigins(),
            Mock.Of<IHandEnteredProfiles>(),
            HandEnteredProfileTestDeps.App())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        // Strict: the default does not depend on a profile switch, so none is read.
        var resolver = new ActiveProfileResolver(
            new Mock<IProfileActivationResolver>(MockBehavior.Strict).Object,
            new Mock<IProfileActivationRepository>(MockBehavior.Strict).Object,
            new ProfileStoreTimelineSource(_therapy.Object));

        var result = await controller.GetProfileSummary(
            resolver, Mock.Of<ITherapySettingsResolver>(), new FakeTimeProvider(Now));
        return result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<ProfileSummary>().Subject;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Missing")]
    public async Task WithNoMarkedRow_TheStoreNamedDefaultIsNamed_NotTheFirstListed(string? documentDefault)
    {
        var summary = await SummaryAsync(
            Row("doc", "Alpha", 1, documentDefault: documentDefault),
            Row("doc", "Default", 1, documentDefault: documentDefault));

        summary.DefaultProfileName.Should().Be("Default");
    }

    [Fact]
    public async Task WithNoMarkedRow_TheDefaultOfTheDocumentBeforeIsNamed()
    {
        var summary = await SummaryAsync(
            Row("new", "Default", 1, documentDefault: "Missing"),
            Row("new", "Night", 1, documentDefault: "Missing"),
            Row("old", "Default", 5, documentDefault: "Night"),
            Row("old", "Night", 5, documentDefault: "Night"));

        summary.DefaultProfileName.Should().Be("Night");
    }

    [Fact]
    public async Task AMarkOnAnOlderRowOfAStoreHeldTwice_NamesThatStore()
    {
        var summary = await SummaryAsync(
            Row("new", "Day", 1),
            Row("new", "Night", 1),
            Row("old", "Night", 5, isDefault: true));

        summary.DefaultProfileName.Should().Be("Night");
    }

    [Theory]
    [InlineData("Default")]
    [InlineData("default")]
    public async Task OfTwoNamesThatDifferOnlyByCase_TheMarkedOneIsNamedExactly(string marked)
    {
        var summary = await SummaryAsync(
            Row("doc", "Default", 1, isDefault: marked == "Default"),
            Row("doc", "default", 1, isDefault: marked == "default"));

        summary.DefaultProfileName.Should().Be(marked);
    }

    [Fact]
    public async Task ADocumentThatStartsLater_DoesNotNameTheDefaultYet()
    {
        var summary = await SummaryAsync(
            Row("later", "Night", -1, isDefault: true, documentDefault: "Night"),
            Row("now", "Day", 1, documentDefault: "Day"));

        summary.DefaultProfileName.Should().Be("Day");
    }

    [Fact]
    public async Task WithNoProfile_NoneIsNamed()
    {
        var summary = await SummaryAsync();

        summary.DefaultProfileName.Should().BeNull();
    }

    [Fact]
    public async Task TheNameCostsOneReadOfTheStoreIndex()
    {
        await SummaryAsync(Row("doc", "Day", 1, isDefault: true));

        _therapy.Verify(r => r.GetStoreIndexAsync(It.IsAny<CancellationToken>()), Times.Once);
        _therapy.Verify(
            r => r.GetAsync(null, null, null, null, 1000, 0, true, It.IsAny<CancellationToken>()), Times.Once);
    }
}
