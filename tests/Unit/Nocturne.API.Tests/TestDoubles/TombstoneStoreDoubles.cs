using Nocturne.Core.Contracts.Legacy;

namespace Nocturne.API.Tests.TestDoubles;

internal static class TombstoneStoreDoubles
{
    /// <summary>
    /// A store over a collection with no tombstones: a delete is the live delete alone, for a test of a
    /// controller over mocked services.
    /// </summary>
    public static ITombstoneStore LiveOnly()
    {
        var store = new Mock<ITombstoneStore>();
        store.Setup(s => s.DeleteAsync(
                It.IsAny<V3Collection>(),
                It.IsAny<bool>(),
                It.IsAny<Func<CancellationToken, Task<bool>>>(),
                It.IsAny<Func<CancellationToken, Task<IReadOnlyList<StoredTombstone>>>>(),
                It.IsAny<CancellationToken>()))
            .Returns((V3Collection _, bool _, Func<CancellationToken, Task<bool>> deleteLive,
                Func<CancellationToken, Task<IReadOnlyList<StoredTombstone>>> _, CancellationToken ct) => deleteLive(ct));
        return store.Object;
    }
}
