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
    [InlineData(Scope.TherapyRead)]
    [InlineData(Scope.GlucoseReadWrite)]
    public void TheIsfDismiss_IsRefusedWithoutTherapyReadWrite(string scope) =>
        Gate(nameof(ProfileController.DismissRawMmolIsf), scope).Should().BeOfType<ScopeForbiddenResult>();

    [Fact]
    public void TheIsfDismiss_IsAdmittedWithTherapyReadWrite() =>
        Gate(nameof(ProfileController.DismissRawMmolIsf), Scope.TherapyReadWrite).Should().BeNull();

    [Fact]
    public void TheList_IsReadableWithTherapyRead() =>
        Gate(nameof(ProfileController.GetRawMmolSchedules), Scope.TherapyRead).Should().BeNull();

    [Fact]
    public async Task DismissingAScheduleTheDetectorCannotMark_IsNotFound()
    {
        var detector = new Mock<IRawMmolProfileDetector>();
        detector.Setup(d => d.DismissIsfAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var controller = new ProfileController(
            Mock.Of<ITherapySettingsRepository>(),
            Mock.Of<IBasalScheduleRepository>(),
            Mock.Of<ICarbRatioScheduleRepository>(),
            Mock.Of<ISensitivityScheduleRepository>(),
            Mock.Of<ITargetRangeScheduleRepository>(),
            Mock.Of<IProfileProjectionService>(),
            Mock.Of<IProfileDeletionService>(),
            TempBasalTestDeps.NoReresolution(),
            Mock.Of<ILoopClosedLoopStamper>(),
            detector.Object,
            Mock.Of<IProfileMoveStamper>(),
            HandEnteredProfileTestDeps.NoOrigins(),
            Mock.Of<IHandEnteredProfiles>(),
            HandEnteredProfileTestDeps.App());

        (await controller.DismissRawMmolIsf(Guid.CreateVersion7())).Should().BeOfType<NotFoundResult>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APerson_CorrectsAScheduleOfAnUploadedProfile_OnlyWhileItIsListed(bool listed)
    {
        var id = Guid.CreateVersion7();
        var detector = new Mock<IRawMmolProfileDetector>();
        detector.Setup(d => d.DetectAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RawMmolSchedule { Id = listed ? id : Guid.CreateVersion7() }]);
        var sensitivity = new Mock<ISensitivityScheduleRepository>();
        sensitivity.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(new SensitivitySchedule { Id = id });
        sensitivity.Setup(r => r.UpdateAsync(id, It.IsAny<SensitivitySchedule>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SensitivitySchedule { Id = id });
        var targets = new Mock<ITargetRangeScheduleRepository>();
        targets.Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(new TargetRangeSchedule { Id = id });
        targets.Setup(r => r.UpdateAsync(id, It.IsAny<TargetRangeSchedule>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TargetRangeSchedule { Id = id });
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
            detector.Object,
            Mock.Of<IProfileMoveStamper>(),
            HandEnteredProfileTestDeps.NoOrigins(),
            Mock.Of<IHandEnteredProfiles>(),
            new TestAuditActor { AuthType = nameof(AuthType.SessionCookie), TokenId = Guid.NewGuid() });

        var corrected = new SensitivitySchedule();
        var writes = new Func<Task>[]
        {
            () => controller.UpdateSensitivitySchedule(id, corrected),
            () => controller.UpdateTargetRangeSchedule(id, new TargetRangeSchedule()),
        };
        foreach (var write in writes)
        {
            if (listed)
                await write.Should().NotThrowAsync();
            else
                await write.Should().ThrowAsync<ConflictRefusedException>();
        }

        (corrected.AdditionalProperties?.ContainsKey(ProfileOrigins.CorrectedHereKey) ?? false).Should().Be(listed);
    }
}
