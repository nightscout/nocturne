using Nocturne.API.Models;
using Nocturne.API.Services.Connectors;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>A tenant whose connectors read everything.</summary>
internal sealed class NoUnreadRecords : IConnectorUnreadRecords
{
    public static readonly NoUnreadRecords Instance = new();

    public Task<IReadOnlyDictionary<string, ConnectorUnreadRecordsDto>> GetNotesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<string, ConnectorUnreadRecordsDto>>(new Dictionary<string, ConnectorUnreadRecordsDto>());

    public Task DismissAsync(string connectorName, DateTime through, CancellationToken ct = default) => Task.CompletedTask;

    public Task UpdateNotificationsAsync(string connectorName, CancellationToken ct = default) => Task.CompletedTask;
}
