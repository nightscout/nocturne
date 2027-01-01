namespace Nocturne.API.Hubs;

/// <summary>
/// The live hub connections of each client a delivery can be addressed to, so an alert is recorded as
/// delivered only when a connection exists to receive it. Held by the process that holds the connections.
/// </summary>
/// <typeparam name="TClient">What names one client within a tenant.</typeparam>
public abstract class LiveConnections<TClient> where TClient : notnull
{
    private readonly Dictionary<(Guid Tenant, TClient Client), HashSet<string>> _connections = new();
    private readonly Lock _gate = new();

    /// <summary>Records <paramref name="connectionId"/> as a live connection of the client.</summary>
    public void Add(Guid tenantId, TClient client, string connectionId)
    {
        lock (_gate)
        {
            var key = (tenantId, client);
            if (!_connections.TryGetValue(key, out var ids))
                _connections[key] = ids = [];
            ids.Add(connectionId);
        }
    }

    /// <summary>Forgets a connection of the client that has closed.</summary>
    public void Remove(Guid tenantId, TClient client, string connectionId)
    {
        lock (_gate)
        {
            var key = (tenantId, client);
            if (_connections.TryGetValue(key, out var ids) && ids.Remove(connectionId) && ids.Count == 0)
                _connections.Remove(key);
        }
    }

    /// <summary>Whether the client has at least one live connection.</summary>
    public bool IsConnected(Guid tenantId, TClient client)
    {
        lock (_gate)
            return _connections.ContainsKey((tenantId, client));
    }
}
