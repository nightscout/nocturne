using Microsoft.AspNetCore.SignalR.Client;
using Nocturne.Core.Models;

namespace Nocturne.Tv.Core.Sites;

/// <summary>Says that the alerts of a site may have changed.</summary>
public interface ISiteSignal : IAsyncDisposable
{
    /// <summary>Returns at a change since the last call, or after <paramref name="atMost"/> without one.</summary>
    Task WaitAsync(TimeSpan atMost, CancellationToken ct);

    /// <summary>Counts as a change, so the alerts are read now.</summary>
    void Change();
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

    /// <summary>The event of the data hub that tells of a new glucose.</summary>
    public const string GlucoseEvent = "dataUpdate";

    /// <summary>The events of the alert hub that can change what shows.</summary>
    public static readonly IReadOnlyList<string> AlertHubEvents =
    [
        "alert_dispatch", "alert_resolved", "alert_acknowledged", "alert_snoozed", "alert_silenced", "alert_released",
        "alert_test_fire",
    ];

    private readonly SemaphoreSlim _changed = new(0, 1);
    private readonly CancellationTokenSource _stopped = new();
    private readonly Task _running;

    /// <param name="client">The site.</param>
    /// <param name="onGlucose">What to do at a new glucose. It is called on any thread.</param>
    public SiteSignal(SiteClient client, Action? onGlucose = null)
    {
        _running = Task.WhenAll(
            KeepAsync(() =>
            {
                var hub = Create(client, "/hubs/data", DataHubEvents);
                On(hub, GlucoseEvent, () => onGlucose?.Invoke());
                return hub;
            }, async (hub, ct) =>
            {
                var token = await client.AccessTokenAsync(ct).ConfigureAwait(false);
                if (!(await hub.InvokeAsync<HubJoined>("Authorize", new { token }, ct).ConfigureAwait(false)).Success)
                    throw new HttpRequestException("The site refused the live connection.");
            }, _stopped.Token),
            KeepAsync(() => Create(client, "/hubs/alerts", AlertHubEvents), (hub, ct) => hub.InvokeAsync("Subscribe", ct), _stopped.Token));
    }

    public async Task WaitAsync(TimeSpan atMost, CancellationToken ct) => await _changed.WaitAsync(atMost, ct).ConfigureAwait(false);

    public async ValueTask DisposeAsync()
    {
        _stopped.Cancel();
        await _running.ConfigureAwait(false);
        _stopped.Dispose();
        _changed.Dispose();
    }

    private HubConnection Create(SiteClient client, string path, IReadOnlyList<string> events)
    {
        var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(client.Link.Address, path), options =>
                options.AccessTokenProvider = async () => await client.AccessTokenAsync(_stopped.Token).ConfigureAwait(false))
            .Build();
        foreach (var name in events)
            On(hub, name, Change);
        return hub;
    }

    private static void On(HubConnection hub, string name, Action action) =>
        hub.On(name, [typeof(object)], _ =>
        {
            action();
            return Task.CompletedTask;
        });

    /// <summary>Keeps one hub connected, for as long as the TV follows the site.</summary>
    private async Task KeepAsync(Func<HubConnection> create, Func<HubConnection, CancellationToken, Task> join, CancellationToken ct)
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

            // A new one each time: this version of the library never starts one again that failed to start.
            var hub = create();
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
            }
            catch (Exception)
            {
                return;
            }
            finally
            {
                // Not DisposeAsync, which does little more: it has another signature in the library of the server, and
                // the integration tests run this class with that one.
                await hub.StopAsync(CancellationToken.None).ConfigureAwait(false);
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

    public void Change()
    {
        try
        {
            _changed.Release();
        }
        catch (Exception ex) when (ex is SemaphoreFullException or ObjectDisposedException)
        {
            // A change that nobody read yet covers this one, or nobody follows the site any more.
        }
    }
}
