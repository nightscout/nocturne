using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Profiles;
using Nocturne.API.Services.Profiles;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Profiles;

[Trait("Category", "Unit")]
public class ProfileControllerRawMmolTests
{
    private static IActionResult? Gate(string action, params string[] scopes) =>
        ActionGate.Evaluate(
            typeof(ProfileController), action, new HashSet<string>(scopes), new AuthContext { IsAuthenticated = true });

    [Theory]
    [InlineData(nameof(ProfileController.GetRawMmolSchedules))]
    [InlineData(nameof(ProfileController.ConfirmRawMmolSchedule))]
    [InlineData(nameof(ProfileController.CorrectRawMmolSchedule))]
    public void TheListAndTheAnswers_AreForACallerWhoMayWriteTherapySettings(string action)
    {
        Gate(action, Scope.TherapyReadWrite).Should().BeNull();
        Gate(action, Scope.TherapyRead).Should().BeOfType<ScopeForbiddenResult>();
        Gate(action, Scope.GlucoseReadWrite).Should().BeOfType<ScopeForbiddenResult>();
    }

    [Fact]
    public async Task APersonsWriteOfOneScheduleOfAnUploadedProfile_IsRefused()
    {
        var id = Guid.CreateVersion7();
        var sensitivity = new Mock<ISensitivityScheduleRepository>();
        sensitivity.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(new SensitivitySchedule { Id = id });
        var targets = new Mock<ITargetRangeScheduleRepository>();
        targets.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(new TargetRangeSchedule { Id = id });
        var controller = new ProfileController(
            Mock.Of<ITherapySettingsRepository>(),
            Mock.Of<IBasalScheduleRepository>(),
            Mock.Of<ICarbRatioScheduleRepository>(),
            sensitivity.Object,
            targets.Object,
            Mock.Of<IProfileProjectionService>(),
            Mock.Of<IProfileDeletionService>(),
            TempBasalTestDeps.NoReresolution(),
            Mock.Of<ILoopClosedLoopStamper>(),
            Mock.Of<IRawMmolProfileDetector>(),
            Mock.Of<IProfileMoveStamper>(),
            HandEnteredProfileTestDeps.NoOrigins(),
            Mock.Of<IHandEnteredProfiles>(),
            new TestAuditActor { AuthType = nameof(AuthType.SessionCookie), TokenId = Guid.NewGuid() });

        await controller.Awaiting(c => c.UpdateSensitivitySchedule(id, new SensitivitySchedule())).Should().ThrowAsync<ConflictRefusedException>();
        await controller.Awaiting(c => c.UpdateTargetRangeSchedule(id, new TargetRangeSchedule())).Should().ThrowAsync<ConflictRefusedException>();
    }
}
