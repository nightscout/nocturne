using Moq;
using Nocturne.API.Services.Profiles;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Infrastructure;

public static class HandEnteredProfileTestDeps
{
    /// <summary>An app's own credential, which may write single profile records.</summary>
    public static IAuditContext App() =>
        new TestAuditActor { AuthType = nameof(AuthType.OAuthAccessToken), TokenId = Guid.NewGuid() };

    /// <summary>Origins of no stored profile, for a test that does not read them.</summary>
    public static IProfileOrigins NoOrigins()
    {
        var origins = new Mock<IProfileOrigins>();
        origins.Setup(o => o.ReadAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, ProfileOrigin>());
        return origins.Object;
    }

    /// <summary>The writer over a store, reading the default profile off <paramref name="settings"/>.</summary>
    internal static HandEnteredProfiles Writer(
        INocturneDbContextFactory contexts,
        ITherapySettingsRepository settings,
        TimeProvider time,
        IRawMmolProfileDetector? rawMmol = null)
    {
        if (rawMmol is null)
        {
            var none = new Mock<IRawMmolProfileDetector>();
            none.Setup(d => d.DetectAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
            rawMmol = none.Object;
        }

        return new HandEnteredProfiles(
            contexts,
            new ProfileOrigins(contexts, time),
            rawMmol,
            new ActiveProfileResolver(
                Mock.Of<IProfileActivationResolver>(), Mock.Of<IProfileActivationRepository>(),
                new ProfileStoreTimelineSource(settings)),
            TempBasalTestDeps.NoReresolution(),
            Mock.Of<ILoopClosedLoopStamper>(),
            time);
    }
}
