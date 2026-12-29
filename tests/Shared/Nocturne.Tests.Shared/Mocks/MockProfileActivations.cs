using Moq;
using Nocturne.Core.Contracts.Profiles.Resolvers;

namespace Nocturne.Tests.Shared.Mocks;

public static class MockProfileActivations
{
    /// <summary>A tenant with no profile switch: no stretch for any range. A bare double gives null there, which no caller can read.</summary>
    public static Mock<IProfileActivationResolver> None()
    {
        var activations = new Mock<IProfileActivationResolver>();
        activations
            .Setup(a => a.GetRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns(AsyncEnumerable.Empty<ResolvedProfileSegment>());
        return activations;
    }
}
