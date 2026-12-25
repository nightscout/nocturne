using Nocturne.API.Services.Connectors;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>What a run asked of <see cref="IConnectorSignInNotices"/>, in order.</summary>
internal sealed class RecordingSignInNotices : IConnectorSignInNotices
{
    public List<(string Connector, bool Sent)> Calls { get; } = [];

    /// <summary>The end of the sign-in that each <see cref="EndAsync"/> named.</summary>
    public List<DateTime?> Expiries { get; } = [];

    public Task SendAsync(
        IServiceProvider services, ConnectorNoticeName connector, DateTimeOffset runStartedAt, CancellationToken ct)
    {
        Calls.Add((connector.Name, true));
        return Task.CompletedTask;
    }

    public Task EndAsync(
        IServiceProvider services, ConnectorNoticeName connector, CancellationToken ct, DateTime? signInExpiresAt = null)
    {
        Expiries.Add(signInExpiresAt);
        Calls.Add((connector.Name, false));
        return Task.CompletedTask;
    }
}
