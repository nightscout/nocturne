using Moq;
using Nocturne.API.Services.Profiles;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Infrastructure;

public static class MoveStamperTestDeps
{
    /// <summary>A stamper that reads no dependents, for writes whose moves a test does not follow.</summary>
    public static Mock<IProfileMoveStamper> Inert()
    {
        var stamper = new Mock<IProfileMoveStamper>();
        stamper
            .Setup(s => s.BeforeWriteAsync(It.IsAny<TherapySettings>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProfileMove.None);
        return stamper;
    }
}
