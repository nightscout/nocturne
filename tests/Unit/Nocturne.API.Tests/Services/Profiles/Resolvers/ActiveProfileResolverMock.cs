using Moq;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Profiles.Resolvers;

internal static class ActiveProfileResolverMock
{
    /// <summary>
    /// An <see cref="IActiveProfileResolver"/> whose default store is <paramref name="defaultProfile"/> at
    /// every time, with no activation until <see cref="SetupActive"/> gives one.
    /// </summary>
    public static Mock<IActiveProfileResolver> WithDefault(string defaultProfile = "Default")
    {
        var mock = new Mock<IActiveProfileResolver>();
        mock.Setup(r => r.GetDefaultProfileNameAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(defaultProfile);
        mock.Setup(r => r.GetPermanentActiveAtAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActiveProfileAt(defaultProfile, null));
        mock.SetupActiveAt(_ => new ActiveProfileAt(defaultProfile, null));
        mock.Setup(r => r.GetProfileNameAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns(async (long timeMills, CancellationToken ct) =>
                (await mock.Object.GetActiveAtAsync([timeMills], ct))[0].ProfileName);
        return mock;
    }

    /// <summary>One uploaded activation of <paramref name="profileName"/> applies at every time.</summary>
    public static void SetupActive(
        this Mock<IActiveProfileResolver> mock,
        string profileName = "Default",
        CircadianAdjustment? adjustment = null,
        ProfileActivationSnapshot? schedules = null) =>
        mock.SetupActiveAt(_ => Active(profileName, adjustment, schedules));

    public static void SetupActiveAt(this Mock<IActiveProfileResolver> mock, Func<long, ActiveProfileAt> at) =>
        mock.Setup(r => r.GetActiveAtAsync(It.IsAny<IReadOnlyList<long>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<long> times, CancellationToken _) => [.. times.Select(at)]);

    public static ActiveProfileAt Active(
        string profileName = "Default", CircadianAdjustment? adjustment = null, ProfileActivationSnapshot? schedules = null) =>
        new(profileName, new ResolvedProfileActivation(
            new ProfileActivation { BaseProfileName = profileName, Origin = ProfileActivationOrigin.Uploader },
            profileName,
            schedules is null ? ProfileScheduleSource.ProfileStore : ProfileScheduleSource.BaseSnapshot,
            schedules,
            adjustment));
}
