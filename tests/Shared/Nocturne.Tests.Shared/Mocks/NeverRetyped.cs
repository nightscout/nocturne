using Moq;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Models;

namespace Nocturne.Tests.Shared.Mocks;

public static class NeverRetyped
{
    /// <summary>Entry keys under which no reading of another type holds any id, and which keep no send.</summary>
    public static IDecomposedEntryKeys Keys()
    {
        var keys = new Mock<IDecomposedEntryKeys>();
        keys.Setup(k => k.GetRetypedAsync(It.IsAny<IReadOnlyCollection<Entry>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string>());
        return keys.Object;
    }
}
