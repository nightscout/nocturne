using Microsoft.AspNetCore.SignalR.Client;
using Nocturne.Core.Models;

namespace Nocturne.Tv.Core.Sites;

/// <summary>Says that the alerts of a site may have changed.</summary>
public interface ISiteSignal : IAsyncDisposable
{
    /// <summary>Returns at a change since the last call, or after <paramref name="atMost"/> without one.</summary>
    Task WaitAsync(TimeSpan atMost, CancellationToken ct);
}

/// <summary>
/// The live connection to a site. It carries no alert to the screen: each event only makes the TV read the
/// alerts again, so one that is lost or comes twice does no harm.
/// </summary>
/// <remarks>
/// The data hub makes the site count this TV as connected. The alert hub tells of every alert, also of one
/// whose rule does not name the TV.
/// </remarks>
public sealed class SiteSignal : ISiteSignal
{
    /// <summary>The events of the data hub, by their names on the wire, that can change what shows.</summary>
    public static readonly IReadOnlyList<string> DataHubEvents = ["device_action"];

    /// <summary>The events of the alert hub that can change what shows.</summary>
    public static readonly IReadOnlyList<string> AlertHubEvents =
    [
        "alert_dispatch", "alert_resolved", "alert_acknowledged", "alert_snoozed", "alert_silenced", "alert_released",
        "alert_test_fire",
    ];

    private readonly SemaphoreSlim _changed = new(0, 1);
    private readonly CancellationTokenSource _stopped = new();
    private readonly (HubConnection Hub, Func<HubConnection, CancellationToken, Task> Join)[] _hubs;
    private readonly Task _running;

    public SiteSignal(SiteClient client)
    {
        _hubs =
        [
            (Connect(client, "/hubs/data", DataHubEvents), async (hub, ct) =>
                await hub.InvokeAsync<object>("Authorize", new { token = await client.AccessTokenAsync(ct).ConfigureAwait(false) }, ct)
                    .ConfigureAwait(false)),
            (Connect(client, "/hubs/alerts", AlertHubEvents), (hub, ct) => hub.InvokeAsync("Subscribe", ct)),
        ];
        _running = Task.WhenAll(_hubs.Select(h => KeepAsync(h.Hub, h.Join, _stopped.Token)));
    }

    public async Task WaitAsync(TimeSpan atMost, CancellationToken ct) => await _changed.WaitAsync(atMost, ct).ConfigureAwait(false);

    public async ValueTask DisposeAsync()
    {
        _stopped.Cancel();
        await _running.ConfigureAwait(false);
        // Not DisposeAsync, which does little more: it has another signature in the library of the server, and the
        // integration tests run this class with that one.
        foreach (var (hub, _) in _hubs)
            await hub.StopAsync(CancellationToken.None).ConfigureAwait(false);
        _stopped.Dispose();
        _changed.Dispose();
    }

    private HubConnection Connect(SiteClient client, string path, IReadOnlyList<string> events)
    {
        var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(client.Link.Address, path), options =>
                options.AccessTokenProvider = async () => await client.AccessTokenAsync(_stopped.Token).ConfigureAwait(false))
            .Build();
        foreach (var name in events)
            hub.On(name, [typeof(object)], _ =>
            {
                Change();
                return Task.CompletedTask;
            });
        return hub;
    }

    /// <summary>Keeps one hub connected, for as long as the TV follows the site.</summary>
    private async Task KeepAsync(HubConnection hub, Func<HubConnection, CancellationToken, Task> join, CancellationToken ct)
    {
        var pause = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task OnClosed(Exception? _)
            {
                closed.TrySetResult(true);
                return Task.CompletedTask;
            }

            hub.Closed += OnClosed;
            try
            {
                await hub.StartAsync(ct).ConfigureAwait(false);
                await join(hub, ct).ConfigureAwait(false);
                pause = TimeSpan.FromSeconds(1);
                // What happened while it was away is not sent again.
                Change();
                using (ct.Register(() => closed.TrySetResult(true)))
                    await closed.Task.ConfigureAwait(false);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                // The reads go on without it, less often. They also find out when the link ended.
                await hub.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }
            finally
            {
                hub.Closed -= OnClosed;
            }

            try
            {
                await Task.Delay(pause, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            pause = TimeSpan.FromSeconds(Math.Min(pause.TotalSeconds * 2, 60));
        }
    }

    private void Change()
    {
        try
        {
            _changed.Release();
        }
        catch (SemaphoreFullException)
        {
            // A change that nobody read yet covers this one.
        }
    }
}
