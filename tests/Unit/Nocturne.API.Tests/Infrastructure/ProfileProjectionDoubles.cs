using Moq;
using Nocturne.Core.Contracts.Profiles;

namespace Nocturne.API.Tests.Infrastructure;

internal static class ProfileProjectionDoubles
{
    /// <summary>A projection that holds no profile and no tombstone, for a v3 create that reads both before it writes.</summary>
    public static IProfileProjectionService Empty()
    {
        var projection = new Mock<IProfileProjectionService>();
        projection
            .Setup(p => p.GetProfileTombstonesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        return projection.Object;
    }
}
