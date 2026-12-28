using Nocturne.Core.Models;
using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Sites;

namespace Nocturne.Tv.Core;

/// <summary>
/// Follows every linked site: brings its alerts to the screen, and the screen's reports back to it.
/// </summary>
/// <param name="screen">Decides what shows. It is touched only through <paramref name="post"/>.</param>
/// <param name="store">Forgets a link that ended.</param>
/// <param name="clock">The time now.</param>
/// <param name="post">Runs an action on the thread that draws.</param>
public sealed class AlertFollower(
    AlertScreen screen, ISiteLinkStore store, Func<DateTimeOffset> clock, Action<Action> post) : IAsyncDisposable
{
    /// <summary>How often the alerts are read when no live event asks for it.</summary>
    public static readonly TimeSpan ReadEvery = TimeSpan.FromSeconds(15);

    private const int ReportAttempts = 3;

    private readonly Dictionary<Guid, Followed> _followed = [];

    /// <summary>Raised, on the thread that draws, with the person whose site ended its link to this TV.</summary>
    public event Action<Guid>? LinkEnded;

    /// <summary>Starts following a site. Called on the thread that draws, as is every other method here.</summary>
    public void Follow(SiteClient client, ISiteSignal signal)
    {
        var person = client.Link.Person;
        if (_followed.ContainsKey(person))
            throw new InvalidOperationException("The TV follows this person already.");
        screen.Follow(person, client.Link.Name, clock());
        var stop = new CancellationTokenSource();
        _followed[person] = new Followed(client, signal, stop, Task.Run(() => ReadAsync(client, signal, stop.Token)));
    }

    /// <summary>Changes the name the TV shows a person with.</summary>
    public Task RenameAsync(Guid person, string name)
    {
        if (!_followed.TryGetValue(person, out var followed))
            return Task.CompletedTask;
        screen.Follow(person, name, clock());
        return followed.Client.RenameAsync(name);
    }

    /// <summary>The addresses of the sites the TV follows.</summary>
    public IEnumerable<Uri> Addresses => _followed.Values.Select(f => f.Client.Link.Address);

    /// <summary>Stops following a person and removes everything the TV keeps about them.</summary>
    public async Task DisconnectAsync(Guid person)
    {
        store.Remove(person);
        screen.Unfollow(person);
        if (_followed.TryGetValue(person, out var followed))
        {
            _followed.Remove(person);
            await followed.StopAsync().ConfigureAwait(false);
            await followed.Client.ForgetAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Carries out what the screen asked of a site. A sound is the host's to play.</summary>
    public Task DoAsync(ScreenRequest request)
    {
        if (!_followed.TryGetValue(request.Alert.Person, out var followed))
            return Task.CompletedTask;
        var (client, ct, alert) = (followed.Client, followed.Stop.Token, request.Alert.Alert);
        return request switch
        {
            ReportShown shown => TryReportAsync(() => client.ReportShownAsync(alert, shown.SoundPlayed, ct), ct),
            ReportSeen => TryReportAsync(() => client.ReportSeenAsync(alert, ct), ct),
            Acknowledge => AcknowledgeAsync(client, request.Alert, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(request), request, "The host does this itself."),
        };
    }

    public async ValueTask DisposeAsync()
    {
        await Task.WhenAll(_followed.Values.Select(f => f.StopAsync())).ConfigureAwait(false);
        _followed.Clear();
    }

    private async Task ReadAsync(SiteClient client, ISiteSignal signal, CancellationToken ct)
    {
        var person = client.Link.Person;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var askedAt = clock();
                var alerts = await client.ActiveAsync(ct).ConfigureAwait(false);
                post(() =>
                {
                    if (!ct.IsCancellationRequested)
                        screen.Update(person, alerts, clock(), askedAt);
                });
            }
            catch (SiteLinkEndedException)
            {
                post(() =>
                {
                    store.Remove(person);
                    screen.Unfollow(person);
                    if (_followed.TryGetValue(person, out var ended) && ended.Client == client)
                    {
                        _followed.Remove(person);
                        _ = ended.StopAsync();
                    }

                    LinkEnded?.Invoke(person);
                });
                return;
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                // The screen marks what it shows as out of date once it has heard nothing for a while.
            }
            catch (Exception)
            {
                return;
            }

            try
            {
                await signal.WaitAsync(ReadEvery, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task AcknowledgeAsync(SiteClient client, AlertKey alert, CancellationToken ct)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            await client.AcknowledgeAsync(alert.Alert, limit.Token).ConfigureAwait(false);
            post(() => screen.Acknowledged(alert, clock()));
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            // Nobody may believe that an alert was stopped when it was not.
            post(() => screen.AcknowledgeFailed(alert));
        }
    }

    private static async Task TryReportAsync(Func<Task> report, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await report().ConfigureAwait(false);
                return;
            }
            catch (Exception) when (attempt < ReportAttempts && !ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt * 2), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A report only fills in the history. The alert itself does not depend on it.
                return;
            }
        }
    }

    private sealed record Followed(SiteClient Client, ISiteSignal Signal, CancellationTokenSource Stop, Task Reading)
    {
        public async Task StopAsync()
        {
            Stop.Cancel();
            await Reading.ConfigureAwait(false);
            await Signal.DisposeAsync().ConfigureAwait(false);
            Stop.Dispose();
        }
    }
}
