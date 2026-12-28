using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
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
/// <c>PUT /api/v4/profile/settings/{id}</c> hands the stored row to <see cref="IProfileMoveStamper"/> before
/// the update and what it read back after it.
/// </summary>
[Trait("Category", "Unit")]
public class ProfileControllerMoveTests
{
    private static readonly DateTime Stored = new(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Moved = Stored.AddHours(2);

    private readonly Mock<ITherapySettingsRepository> _repo = new();
    private readonly Mock<IProfileMoveStamper> _moves = new();
    private readonly ProfileController _controller;

    public ProfileControllerMoveTests()
    {
        _repo.Setup(r => r.GetStoreIndexAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _repo.Setup(r => r.UpdateAsync(It.IsAny<Guid>(), It.IsAny<TherapySettings>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, TherapySettings m, WriteOrigin _, CancellationToken _) =>
                new TherapySettings { Id = id, ProfileName = m.ProfileName, Timestamp = m.Timestamp });

        _controller = new ProfileController(
            _repo.Object,
            Mock.Of<IBasalScheduleRepository>(),
            Mock.Of<ICarbRatioScheduleRepository>(),
            Mock.Of<ISensitivityScheduleRepository>(),
            Mock.Of<ITargetRangeScheduleRepository>(),
            Mock.Of<IProfileProjectionService>(),
            Mock.Of<IProfileDeletionService>(),
            TempBasalTestDeps.NoReresolution(),
            Mock.Of<ILoopClosedLoopStamper>(),
            Mock.Of<IRawMmolProfileDetector>(),
            _moves.Object,
            HandEnteredProfileTestDeps.NoOrigins(),
            Mock.Of<IHandEnteredProfiles>(),
            HandEnteredProfileTestDeps.App()
        );
    }

    [Fact]
    public async Task Update_OfAStoredRow_ReadsItsDependentsBeforeTheWrite_AndStampsThemAfterIt()
    {
        var stored = new TherapySettings { Id = Guid.NewGuid(), ProfileName = "Night", Timestamp = Stored };
        _repo.Setup(r => r.GetByIdAsync(stored.Id, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        var move = new ProfileMove(Stored, [Guid.NewGuid()]);
        var calls = new List<string>();
        _moves.Setup(m => m.BeforeWriteAsync(stored, Moved, It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("before"))
            .ReturnsAsync(move);
        _repo.Setup(r => r.UpdateAsync(It.IsAny<Guid>(), It.IsAny<TherapySettings>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("update"))
            .ReturnsAsync((Guid id, TherapySettings m, WriteOrigin _, CancellationToken _) =>
                new TherapySettings { Id = id, ProfileName = m.ProfileName, Timestamp = m.Timestamp });
        _moves.Setup(m => m.AfterWriteAsync(It.IsAny<ProfileMove>(), It.IsAny<TherapySettings>(), It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("after"))
            .Returns(Task.CompletedTask);

        var result = await _controller.UpdateTherapySettings(
            stored.Id, new TherapySettings { ProfileName = "Night", Timestamp = Moved });

        result.Result.Should().BeOfType<OkObjectResult>();
        calls.Should().Equal("before", "update", "after");
        _moves.Verify(m => m.AfterWriteAsync(
            move,
            It.Is<TherapySettings>(t => t.Id == stored.Id && t.Timestamp == Moved),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Update_OfAMissingRow_ReadsAndStampsNothing()
    {
        _repo.Setup(r => r.UpdateAsync(It.IsAny<Guid>(), It.IsAny<TherapySettings>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new KeyNotFoundException());

        var result = await _controller.UpdateTherapySettings(
            Guid.NewGuid(), new TherapySettings { ProfileName = "Night", Timestamp = Moved });

        result.Result.Should().BeOfType<NotFoundResult>();
        _moves.VerifyNoOtherCalls();
    }
}
