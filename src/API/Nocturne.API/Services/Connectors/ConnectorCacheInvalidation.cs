using Nocturne.Connectors.Core.Interfaces;

namespace Nocturne.API.Services.Connectors;

internal static class ConnectorCacheInvalidation
{
    /// <summary>
    /// Runs <paramref name="write"/> of a connector's stored configuration, then tells every tenant-keyed cache (auth
    /// tokens, sessions, the pollers' schedules) that it changed, so the next sync reads it afresh, a minute after the
    /// write.
    /// </summary>
    /// <remarks>
    /// They are told however the write ends: a commit can land and still report failure, and a later part of the write
    /// can fail after an earlier one was stored. Telling them of a write that stored nothing costs one early sync with a new sign-in.
    /// </remarks>
    public static async Task<T> InvalidateAfterAsync<T>(
        this IEnumerable<IConnectorCacheInvalidator> caches, string connectorName, Guid tenantId, Func<Task<T>> write)
    {
        try
        {
            return await write();
        }
        finally
        {
            foreach (var cache in caches)
                cache.Invalidate(connectorName, tenantId);
        }
    }
}
