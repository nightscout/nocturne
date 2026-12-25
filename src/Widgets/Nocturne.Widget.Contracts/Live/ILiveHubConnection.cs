using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;

namespace Nocturne.Widget.Contracts.Live;

/// <summary>One connection to one hub, used once: after it closes, a new one is made.</summary>
public interface ILiveHubConnection : IAsyncDisposable
{
    /// <summary>Completes when a started connection has ended, with the error that ended it, if any.</summary>
    Task<Exception?> Closed { get; }

    /// <summary>Calls <paramref name="handler"/> with the payload of each <paramref name="eventName"/>.</summary>
    void On(string eventName, Action<JsonElement> handler);

    /// <summary>Connects.</summary>
    Task StartAsync(CancellationToken cancellationToken);

    /// <summary>Calls a hub method and returns its answer.</summary>
    Task<JsonElement> InvokeAsync(string method, object argument, CancellationToken cancellationToken);
}

/// <summary>Makes the connections <see cref="LiveSummary"/> uses.</summary>
public interface ILiveHubConnectionFactory
{
    /// <summary>A connection to <paramref name="url"/>, not started.</summary>
    ILiveHubConnection Create(string url, Func<Task<string?>> accessToken);
}

/// <summary>
/// Makes SignalR connections without automatic reconnect: that gives up after four attempts and does not
/// cover a first start that fails, so <see cref="LiveSummary"/> owns every retry.
/// </summary>
public sealed class SignalRHubConnectionFactory : ILiveHubConnectionFactory
{
    /// <inheritdoc />
    public ILiveHubConnection Create(string url, Func<Task<string?>> accessToken) =>
        new SignalRHubConnection(new HubConnectionBuilder()
            .WithUrl(url, options => options.AccessTokenProvider = accessToken)
            .Build());

    private sealed class SignalRHubConnection : ILiveHubConnection
    {
        private readonly HubConnection _connection;
        private readonly TaskCompletionSource<Exception?> _closed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SignalRHubConnection(HubConnection connection)
        {
            _connection = connection;
            _connection.Closed += error =>
            {
                _closed.TrySetResult(error);
                return Task.CompletedTask;
            };
        }

        public Task<Exception?> Closed => _closed.Task;

        public void On(string eventName, Action<JsonElement> handler) => _connection.On<JsonElement>(eventName, handler);

        public Task StartAsync(CancellationToken cancellationToken) => _connection.StartAsync(cancellationToken);

        public Task<JsonElement> InvokeAsync(string method, object argument, CancellationToken cancellationToken) =>
            _connection.InvokeAsync<JsonElement>(method, argument, cancellationToken);

        public ValueTask DisposeAsync() => _connection.DisposeAsync();
    }
}
