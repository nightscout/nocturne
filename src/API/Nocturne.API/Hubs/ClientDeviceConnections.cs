using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.API.Hubs;

/// <summary>
/// The live <see cref="DataHub"/> connections of each grant, which is how a connection is matched to the
/// client devices paired under it (<see cref="ClientDeviceEntity.GrantId"/>). Installs that share a grant
/// are not told apart: one of them connected counts for all.
/// </summary>
public sealed class ClientDeviceConnections : LiveConnections<Guid>;
