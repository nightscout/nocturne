using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.ConnectorPublishing;

/// <summary>
///     Names a failure of the database at a site that reads both the raw store and one a connector
///     holds, which <see cref="ConnectorStoreFailures{TStore}"/> translates.
/// </summary>
public static class ConnectorStoreFailure
{
    /// <summary>
    ///     Whether <paramref name="ex"/> is a failure of the database (<see cref="StoreFailure.Is"/>) or
    ///     one a store a connector holds raised in its place (<see cref="ConnectorStoreUnavailableException"/>).
    /// </summary>
    public static bool IsRawOrTranslated(Exception ex) =>
        StoreFailure.Is(ex) || ex is ConnectorStoreUnavailableException;
}
