using System.Collections.Concurrent;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Auth.RefusedKeys;

/// <summary>Who sent a refused key, and which key it was: what one line of the notice stands for.</summary>
/// <param name="Address">The address it came from; null when the connection has none.</param>
/// <param name="App">The app as its user agent names it; null when it sent none.</param>
/// <param name="Kind">What the key is to the site.</param>
/// <param name="GrantId">The key's grant, so that two old keys with one label stay two lines.</param>
/// <param name="Label">What the owner called the key.</param>
public sealed record RefusedKeySource(string? Address, string? App, RefusedKeyKind Kind, Guid? GrantId, string? Label);

/// <summary>A <see cref="RefusedKeySource"/> and how many of its requests were refused.</summary>
public sealed record RefusedKeyLine(RefusedKeySource Source, int Count);

/// <summary>An open notice of a site.</summary>
/// <param name="Count">Every request refused since the notice opened, those with no line included.</param>
/// <param name="LastRefusedAt">The latest of them.</param>
/// <param name="Lines">The latest first.</param>
public sealed record RefusedKeyNotice(int Count, DateTimeOffset LastRefusedAt, IReadOnlyList<RefusedKeyLine> Lines)
{
    /// <summary>Whether a line is the key of a paused member, whom another key does not help.</summary>
    public bool NamesPausedMember => Lines.Any(IsOfPausedMember);

    /// <summary>Whether every refused request is known to have sent the key of a paused member.</summary>
    public bool IsOnlyOfPausedMembers =>
        Lines.Count > 0 && Lines.All(IsOfPausedMember) && Lines.Sum(line => line.Count) == Count;

    private static bool IsOfPausedMember(RefusedKeyLine line) =>
        line.Source.Kind is RefusedKeyKind.PausedMemberKey or RefusedKeyKind.PausedMemberAppConnection;
}

/// <summary>
/// The refused keys of each site and the one rule of when they make a notice. It opens at the
/// <see cref="OpensAt"/>th refusal within <see cref="Window"/> and closes <see cref="Lifetime"/> after
/// the last one, and the count then starts again.
/// </summary>
/// <remarks>
/// One per instance and in memory only, as <see cref="Notifications.LegacyNotificationStore"/> is. A
/// site holds at most the refusals that have not opened a notice yet, one count and
/// <see cref="MaxLines"/> lines.
/// </remarks>
public sealed class RefusedKeyLog(TimeProvider time)
{
    internal const int OpensAt = 3;
    internal const int MaxLines = 10;
    internal static readonly TimeSpan Window = TimeSpan.FromHours(1);
    internal static readonly TimeSpan Lifetime = TimeSpan.FromHours(8);

    private readonly ConcurrentDictionary<Guid, Site> _sites = new();

    /// <summary>Counts one refused request.</summary>
    /// <param name="tenantId">The site that refused it.</param>
    /// <param name="source">Null counts the request without a line.</param>
    /// <param name="at">When it was refused.</param>
    public void Record(Guid tenantId, RefusedKeySource? source, DateTimeOffset at)
    {
        var site = _sites.GetOrAdd(tenantId, _ => new Site());
        lock (site)
        {
            if (!site.IsOpenAt(at))
            {
                site.Close();
                site.Waiting.RemoveAll(refusal => at - refusal.At > Window);
                site.Waiting.Add((at, source));
                if (site.Waiting.Count < OpensAt)
                    return;

                foreach (var refusal in site.Waiting)
                    site.Add(refusal.At, refusal.Source);
                site.Waiting.Clear();
                return;
            }

            site.Add(at, source);
        }
    }

    /// <summary>The site's open notice, or null when none is open.</summary>
    public RefusedKeyNotice? GetOpen(Guid tenantId) => Read(tenantId, _ => true);

    /// <summary>
    /// The site's open notice as the v1 list shows it: not for <see cref="Lifetime"/> after
    /// <see cref="ClearFromLegacyList"/>, and then from the next refusal on.
    /// </summary>
    public RefusedKeyNotice? GetLegacyListed(Guid tenantId) =>
        Read(tenantId, site => !IsDismissed(site.ClearedAt, site.LastRefusedAt));

    /// <summary>Takes the open notice off the v1 list, and off nothing else.</summary>
    public void ClearFromLegacyList(Guid tenantId)
    {
        if (!_sites.TryGetValue(tenantId, out var site))
            return;

        lock (site)
        {
            var now = time.GetUtcNow();
            if (site.IsOpenAt(now))
                site.ClearedAt = now;
        }
    }

    /// <summary>Whether a dismissal at <paramref name="dismissedAt"/> still holds for a refusal at <paramref name="refusedAt"/>.</summary>
    internal static bool IsDismissed(DateTimeOffset? dismissedAt, DateTimeOffset refusedAt) =>
        refusedAt < dismissedAt + Lifetime;

    private RefusedKeyNotice? Read(Guid tenantId, Func<Site, bool> shows)
    {
        if (!_sites.TryGetValue(tenantId, out var site))
            return null;

        lock (site)
        {
            return site.IsOpenAt(time.GetUtcNow()) && shows(site)
                ? new RefusedKeyNotice(site.Count, site.LastRefusedAt, [.. site.Lines])
                : null;
        }
    }

    private sealed class Site
    {
        internal List<(DateTimeOffset At, RefusedKeySource? Source)> Waiting { get; } = [];

        internal int Count { get; private set; }

        internal DateTimeOffset LastRefusedAt { get; private set; }

        internal DateTimeOffset? ClearedAt { get; set; }

        internal List<RefusedKeyLine> Lines { get; } = [];

        internal bool IsOpenAt(DateTimeOffset at) => Count > 0 && at - LastRefusedAt < Lifetime;

        internal void Close()
        {
            Count = 0;
            Lines.Clear();
        }

        internal void Add(DateTimeOffset at, RefusedKeySource? source)
        {
            Count++;
            if (at > LastRefusedAt)
                LastRefusedAt = at;
            if (source is null)
                return;

            var index = Lines.FindIndex(line => line.Source == source);
            var count = 1;
            if (index >= 0)
            {
                count += Lines[index].Count;
                Lines.RemoveAt(index);
            }
            else if (Lines.Count == MaxLines)
            {
                Lines.RemoveAt(MaxLines - 1);
            }

            Lines.Insert(0, new RefusedKeyLine(source, count));
        }
    }
}
