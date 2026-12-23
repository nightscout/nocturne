using Moq;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Profiles.Resolvers;

internal static class ActiveProfileResolverMock
{
    /// <summary>
    /// An <see cref="IActiveProfileResolver"/> whose default store is <paramref name="defaultProfile"/> at
    /// every time, and whose store read is the one the mocked active profile names, else the default. Schedules
    /// mocked at one time belong to an uploaded activation.
    /// </summary>
    public static Mock<IActiveProfileResolver> WithDefault(string defaultProfile = "Default")
    {
        var mock = new Mock<IActiveProfileResolver>();
        mock.Setup(r => r.GetDefaultProfileNameAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(defaultProfile);
        mock.Setup(r => r.GetPermanentActiveAtAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActiveProfileAt(defaultProfile, null));
        mock.Setup(r => r.GetProfileNameAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns(async (long timeMills, CancellationToken ct) =>
                await mock.Object.GetActiveProfileNameAsync(timeMills, ct) ?? defaultProfile);
        mock.Setup(r => r.GetActiveAtAsync(It.IsAny<IReadOnlyList<long>>(), It.IsAny<CancellationToken>()))
            .Returns(async (IReadOnlyList<long> times, CancellationToken ct) =>
            {
                var active = new List<ActiveProfileAt>();
                foreach (var t in times)
                {
                    var name = await mock.Object.GetProfileNameAsync(t, ct);
                    active.Add(new ActiveProfileAt(name, await mock.Object.GetActiveSchedulesAsync(t, ct) is { } schedules
                        ? new ResolvedProfileActivation(
                            new ProfileActivation { BaseProfileName = name, Origin = ProfileActivationOrigin.Uploader },
                            name, ProfileScheduleSource.CustomizedSnapshot, schedules, null)
                        : null));
                }
                return active;
            });
        return mock;
    }
}
