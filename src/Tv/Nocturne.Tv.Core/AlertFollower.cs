using Nocturne.Core.Models;
using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Sites;

namespace Nocturne.Tv.Core;

/// <summary>
/// Follows every linked site: brings its alerts to the screen, and the screen's reports back to it.
/// </summary>
/// <param name="screen">Decides what shows. It is touched only through <paramref name="post"/>.</param>
/// <param name="store">Forgets a link that ended, and keeps which alerts were hidden.</param>
/// <param name="clock">The time now.</param>
/// <param name="post">Runs an action on the thread that draws.</param>
public sealed class AlertFollower(
    AlertScreen screen, ISiteLinkStore store, Func<DateTimeOffset> clock, Action<Action> post) : IAsyncDisposable
{
    /// <summary>How often the alerts are read when no live event asks for it.</summary>
    public static readonly TimeSpan ReadEvery = TimeSpan.FromSeconds(15);

    /// <summary>How soon after a read that failed the first new one follows.</summary>
    public static readonly TimeSpan ReadAgainAfter = TimeSpan.FromSeconds(5);

    private const int ReportAttempts = 3;

    private readonly Dictionary<Guid, Followed> _followed = [];

    /// <summary>Starts following a site. Called on the thread that draws, as is every other method here.</summary>
    public void Follow(SiteClient client, ISiteSignal signal)
    {
        var person = client.Link.Person;
        if (_followed.ContainsKey(person))
            throw new InvalidOperationException("The TV follows this person already.");
        screen.Follow(person, client.Link.Name, clock(), store.HiddenOf(person));
        var stop = new CancellationTokenSource();
        _followed[person] = new Followed(client, signal, stop, Task.Run(() => ReadAsync(client, signal, stop.Token)));
    }

    /// <summary>
    /// Follows a person through a new link to their site, which lets the TV do more, and ends the old one. The new one
    /// is stored in its place only once the old one can no longer store itself.
    /// </summary>
    /// <param name="link">The new link, for a person the TV follows.</param>
    /// <param name="connect">Makes what talks to the site.</param>
    public async Task ReplaceAsync(SiteLink link, Func<SiteLink, (SiteClient Client, ISiteSignal Signal)> connect)
    {
        if (!_followed.TryGetValue(link.Person, out var old))
            return;
        _followed.Remove(link.Person);
        await old.StopAsync().ConfigureAwait(false);
        await old.Client.LetGoAsync(() => { }).ConfigureAwait(false);
        post(() =>
        {
            // Someone at the TV may have disconnected the person in the meantime.
            if (!screen.Follows(link.Person))
            {
                _ = connect(link).Client.ForgetAsync();
                return;
            }

            store.Save(link);
            var (client, signal) = connect(link);
            Follow(client, signal);
        });
        await old.Client.LeaveAsync().ConfigureAwait(false);
    }

    /// <summary>Changes the name the TV shows a person with.</summary>
    public Task RenameAsync(Guid person, string name)
    {
        if (!_followed.TryGetValue(person, out var followed))
            return Task.CompletedTask;
        screen.Follow(person, name, clock());
        return followed.Client.RenameAsync(name);
    }

    /// <summary>The link to the site of a person, or null when the TV does not follow them.</summary>
    public SiteLink? LinkOf(Guid person) => _followed.TryGetValue(person, out var followed) ? followed.Client.Link : null;

    /// <summary>The addresses of the sites the TV follows.</summary>
    public IEnumerable<Uri> Addresses => _followed.Values.Select(f => f.Client.Link.Address);

    /// <summary>Reads the alerts of every site now.</summary>
    public void ReadNow()
    {
        foreach (var followed in _followed.Values)
            followed.Signal.Change();
    }

    /// <summary>Reads the glucose of everyone. One that fails leaves the last one, which goes when it is too old.</summary>
    /// <param name="charted">Whose insulin and carbs to read too, as only one full chart shows at a time.</param>
    public Task ReadGlucoseAsync(Guid? charted) =>
        Task.WhenAll(_followed.Select(f => ReadGlucoseAsync(f.Key, f.Value.Client, f.Key == charted, f.Value.Stop.Token)));

    private async Task ReadGlucoseAsync(Guid person, SiteClient client, bool withChart, CancellationToken ct)
    {
        try
        {
            var askedAt = clock();
            var glucose = await client.GlucoseAsync(withChart, ct).ConfigureAwait(false);
            post(() =>
            {
                if (!ct.IsCancellationRequested)
                    screen.UpdateGlucose(person, glucose, askedAt);
            });
        }
        catch (Exception)
        {
            // Whether the site answers at all, and whether the link ended, is for the read of the alerts to say.
        }
    }

    /// <summary>Stops following a person and removes everything the TV keeps about them.</summary>
    public async Task DisconnectAsync(Guid person)
    {
        store.Remove(person);
        screen.Unfollow(person);
        if (_followed.TryGetValue(person, out var followed))
        {
            _followed.Remove(person);
            await EndAsync(followed).ConfigureAwait(false);
        }
    }

    private static async Task EndAsync(Followed followed)
    {
        await followed.StopAsync().ConfigureAwait(false);
        await followed.Client.ForgetAsync().ConfigureAwait(false);
    }

    /// <summary>Carries out what the screen asked of a site. A sound is the host's to play.</summary>
    public Task DoAsync(ScreenRequest request)
    {
        if (!_followed.TryGetValue(request.Alert.Person, out var followed))
            return Task.CompletedTask;
        var (client, ct, alert) = (followed.Client, followed.Stop.Token, request.Alert.Alert);
        if (request is ReportSeen)
            KeepHidden(request.Alert.Person);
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
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var askedAt = clock();
                var alerts = await client.ActiveAsync(ct).ConfigureAwait(false);
                failures = 0;
                post(() =>
                {
                    if (ct.IsCancellationRequested)
                        return;
                    screen.Update(person, alerts, clock(), askedAt);
                    KeepHidden(person);
                });
            }
            catch (SiteLinkEndedException)
            {
                post(() =>
                {
                    // Someone at the TV may have disconnected it in the meantime.
                    if (!_followed.TryGetValue(person, out var ended) || ended.Client != client)
                        return;
                    _followed.Remove(person);
                    store.Remove(person);
                    screen.LinkEnded(person);
                    _ = EndAsync(ended);
                });
                return;
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                // The screen marks what it shows as out of date once it has heard nothing for a while.
                failures++;
            }
            catch (Exception)
            {
                return;
            }

            try
            {
                await signal.WaitAsync(failures == 1 ? ReadAgainAfter : ReadEvery, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void KeepHidden(Guid person) => store.KeepHidden(person, screen.HiddenOf(person));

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
