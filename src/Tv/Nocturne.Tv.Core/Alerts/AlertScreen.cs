using Nocturne.Tv.Core.Drawing;

namespace Nocturne.Tv.Core.Alerts;

/// <summary>
/// Decides what a TV shows for the alerts of the people it follows, and what its remote does to them. It
/// draws nothing and calls nothing: the host draws <see cref="View"/> and does what
/// <see cref="TakeRequests"/> asks.
/// </summary>
/// <remarks>
/// Not safe for use from several threads: the host calls it on the one that draws.
/// </remarks>
public sealed class AlertScreen(AlertScreenSettings settings)
{
    /// <summary>How long a critical card stays before it shrinks to a pill, and with it how long it keeps the remote.</summary>
    public static readonly TimeSpan LargeCardFor = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How often the sound comes again while a large card is up, for someone who is not in front of the TV.
    /// Hiding or acknowledging the alert ends it.
    /// </summary>
    public static readonly TimeSpan SoundEvery = TimeSpan.FromSeconds(5);

    /// <summary>How long a small card stays. Time in <see cref="ArtMode"/> does not count.</summary>
    public static readonly TimeSpan SmallCardFor = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long a card that takes the remote ignores it, so a press meant for what was playing does not
    /// answer an alert that appeared under the thumb.
    /// </summary>
    public static readonly TimeSpan IgnoreKeysFor = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Presses of one key that follow each other faster than this can be one key that is held, on a remote that
    /// does not tell when it is let go.
    /// </summary>
    public static readonly TimeSpan HeldWithin = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long a key has to be up to count as let go. Tizen can repeat a held key as a release and a press,
    /// about 40 ms apart.
    /// </summary>
    public static readonly TimeSpan LetGoAfter = TimeSpan.FromMilliseconds(150);

    /// <summary>How long the TV says that a site ended its link.</summary>
    public static readonly TimeSpan EndedFor = TimeSpan.FromSeconds(60);

    /// <summary>A step of the clock between two drawings that means the TV slept, or stopped the app, in between.</summary>
    public static readonly TimeSpan SleptAfter = TimeSpan.FromSeconds(10);

    /// <summary>How long after the last contact with a site its alerts are marked as possibly out of date.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long after the last contact with a site a less serious alert can still appear. A critical one that is
    /// up stays, marked, until the site answers or the link ends: a TV that took it down would look as if it
    /// were over.
    /// </summary>
    public static readonly TimeSpan GoneAfter = TimeSpan.FromMinutes(15);

    private readonly Dictionary<Guid, Person> _people = [];
    private int _followedBefore;
    private readonly List<ScreenRequest> _requests = [];
    private readonly List<Ended> _ended = [];
    private readonly Dictionary<RemoteKey, DateTimeOffset> _heldUntil = [];
    private bool _displayOn = true;
    private DateTimeOffset? _clockBefore;
    private DateTimeOffset _awakeSince = DateTimeOffset.MinValue;
    private DateTimeOffset _soundAskedAt = DateTimeOffset.MinValue;
    private AlertKey? _controlled;
    private DateTimeOffset _controlledSince;
    private CardChoice _selected;

    public AlertScreenSettings Settings { get; set; } = settings;

    /// <summary>Follows a person, or changes the name they are shown with.</summary>
    /// <param name="person">Who it is.</param>
    /// <param name="name">The name to show.</param>
    /// <param name="now">The time now.</param>
    /// <param name="hidden">Their alerts that were hidden on this TV before the app started (<see cref="HiddenOf"/>).</param>
    public void Follow(Guid person, string name, DateTimeOffset now, IEnumerable<Guid>? hidden = null)
    {
        if (_people.TryGetValue(person, out var known))
            known.Name = name;
        else
            _people[person] = new Person { Place = _followedBefore++, Name = name, LastContact = now, HiddenBefore = [.. hidden ?? []] };
    }

    public bool Follows(Guid person) => _people.ContainsKey(person);

    /// <summary>The alerts of a person that are hidden here and have not ended, to keep for the next start of the app.</summary>
    public IReadOnlyCollection<Guid> HiddenOf(Guid person) =>
        _people.TryGetValue(person, out var known)
            ? [.. known.HiddenBefore.Union(known.Alerts.Where(a => a.Value.Hidden).Select(a => a.Key))]
            : [];

    /// <summary>
    /// The people the TV follows, in the order they were added, and whether it has contact with the site of each. After the TV was off or asleep
    /// it has none until the site answers again: <paramref name="now"/> can have stood still, so what was read
    /// before looks minutes old when it is from last night.
    /// </summary>
    public IReadOnlyList<FollowedPerson> People(DateTimeOffset now) =>
        [.. _people.OrderBy(p => p.Value.Place).Select(p => Follow(p.Key, p.Value, now))];

    private FollowedPerson Follow(Guid key, Person person, DateTimeOffset now)
    {
        var inContact = person.Heard && person.AskedAt >= _awakeSince && !IsStale(person, now);
        var glucose = person.GlucoseAskedAt >= _awakeSince ? person.Glucose : null;
        return new FollowedPerson(key, person.Name, inContact, GlucosePanel.Of(NameOf(person), glucose, inContact, now))
        {
            MayChart = person.Glucose?.MayChart ?? true,
        };
    }

    /// <summary>Takes over the glucose of a person.</summary>
    /// <param name="person">Whose it is.</param>
    /// <param name="glucose">The glucose, or null when their site has none.</param>
    /// <param name="askedAt">When the site was asked for it. One asked for before the last one is left out.</param>
    public void UpdateGlucose(Guid person, Glucose? glucose, DateTimeOffset askedAt)
    {
        if (_people.TryGetValue(person, out var known) && askedAt >= known.GlucoseAskedAt)
            (known.Glucose, known.GlucoseAskedAt, known.Theme) = (glucose, askedAt, glucose?.Theme ?? known.Theme);
    }

    /// <summary>
    /// The colors of the app's own screen, as chosen for the first person whose site said them. All people have the
    /// same: a color that is low for one of them and high for the next would be misread.
    /// </summary>
    public Theme Theme => _people.Values.OrderBy(p => p.Place).Select(p => p.Theme).FirstOrDefault(t => t is not null) ?? Theme.Nocturne;

    /// <summary>Stops following a person and takes their alerts off the screen.</summary>
    public void Unfollow(Guid person) => _people.Remove(person);

    /// <summary>
    /// Stops following a person whose site ended the link, and says so on the screen: a TV that only went
    /// quiet would look as if all were well.
    /// </summary>
    public void LinkEnded(Guid person)
    {
        if (!_people.TryGetValue(person, out var known))
            return;
        _people.Remove(person);
        _ended.Add(new Ended { Name = known.Name });
    }

    /// <summary>
    /// Whether the TV shows art. Nobody is watching it then, so a small card that comes up stays until someone
    /// turns the art off, or the alert is over.
    /// </summary>
    public bool ArtMode { get; set; }

    /// <summary>
    /// Takes note of the state of the TV, before each drawing. While the display is off nothing starts to show,
    /// so an alert that comes then has its card and its sound when the TV is on again. What was known before
    /// the TV was off or asleep can be hours old, so it shows only once the site says it again.
    /// </summary>
    /// <param name="displayOn">Whether the display is on.</param>
    /// <param name="clock">The clock of the TV, which goes on while it sleeps, as <paramref name="now"/> may not.</param>
    /// <param name="now">The time now.</param>
    /// <returns>Whether the TV has just come back, so the sites have to be read at once.</returns>
    public bool Watch(bool displayOn, DateTimeOffset clock, DateTimeOffset now)
    {
        var back = (displayOn && !_displayOn) || clock - _clockBefore >= SleptAfter;
        if (_displayOn && !displayOn)
        {
            foreach (var tracked in _people.Values.SelectMany(p => p.Alerts.Values).Where(t => !t.Drawn || Waits(t, now)))
                (tracked.CardSince, tracked.SoundAsked) = (null, tracked.Sounded);
        }

        (_displayOn, _clockBefore) = (displayOn, clock);
        if (back)
            _awakeSince = now;
        return back;
    }

    /// <summary>
    /// Takes all the alerts of <paramref name="person"/> that are active now. One that is no longer among them
    /// leaves the screen.
    /// </summary>
    /// <param name="person">Whose alerts they are.</param>
    /// <param name="active">All of them.</param>
    /// <param name="now">The time now.</param>
    /// <param name="askedAt">When the site was asked for them, if that was earlier.</param>
    public void Update(Guid person, IReadOnlyCollection<TvAlert> active, DateTimeOffset now, DateTimeOffset? askedAt = null)
    {
        if (!_people.TryGetValue(person, out var followed))
            return;

        followed.LastContact = now;
        followed.AskedAt = askedAt ?? now;
        followed.Heard = true;
        var gone = followed.Alerts.Keys.Except(active.Select(a => a.Key.Alert)).ToList();
        foreach (var alert in gone)
            followed.Alerts.Remove(alert);
        foreach (var alert in active)
        {
            if (!followed.Alerts.TryGetValue(alert.Key.Alert, out var tracked))
            {
                followed.Alerts[alert.Key.Alert] = new Tracked { Alert = alert, Hidden = followed.HiddenBefore.Contains(alert.Key.Alert) };
                continue;
            }

            // One that opens again is shown as a new one, unless someone hid it here.
            if (tracked.Alert.Answered && !alert.Answered)
            {
                followed.Alerts[alert.Key.Alert] = new Tracked { Alert = alert, Hidden = tracked.Hidden };
                continue;
            }

            // An alert that got more serious starts over as the card of its new severity.
            if (alert.Severity > tracked.Alert.Severity)
                tracked.CardSince = null;
            tracked.Alert = alert;

            // The site took the acknowledgement, and the alert goes on.
            if (!alert.Answered && tracked.AcknowledgedAt < (askedAt ?? now))
                AcknowledgeFailed(alert.Key);
        }

        followed.HiddenBefore.Clear();
    }

    /// <summary>What to draw now.</summary>
    public ScreenView View(DateTimeOffset now)
    {
        if (!_displayOn)
        {
            Control(null, now);
            return new ScreenView([], []);
        }

        var cards = new List<(Person Person, Tracked Tracked)>();
        var pills = new List<(Person Person, Tracked Tracked)>();
        var passed = new List<(Person Person, Tracked Tracked)>();
        foreach (var person in _people.Values.Where(p => p.AskedAt >= _awakeSince))
        {
            var onlyCritical = now - person.LastContact >= GoneAfter;
            foreach (var tracked in person.Alerts.Values.Where(t => Shows(person, t)))
            {
                if (onlyCritical && tracked.Alert.Severity != AlertSeverity.Critical)
                    continue;
                if (tracked.CardSince is null)
                {
                    tracked.CardSince = now;
                    if (tracked.Alert.Severity == AlertSeverity.Critical && Settings.Sound && !tracked.SoundAsked)
                    {
                        (tracked.SoundAsked, _soundAskedAt) = (true, now);
                        _requests.Add(new PlaySound(tracked.Alert.Key));
                    }
                }

                // One that waited and whose time passed in an outage was not there to be seen, so it has its time again.
                var waits = Waits(tracked, now);
                if (waits || (tracked.Waiting && now - tracked.CardSince >= SmallCardFor))
                    tracked.CardSince = now;
                tracked.Waiting = waits;
                var critical = tracked.Alert.Severity == AlertSeverity.Critical;
                if (now - tracked.CardSince < (critical ? LargeCardFor : SmallCardFor))
                    cards.Add((person, tracked));
                else
                    (critical ? pills : passed).Add((person, tracked));
            }
        }

        cards.Sort(ByUrgency);
        pills.Sort(ByUrgency);

        // One sound for all the cards: two at once would only blur each other.
        if (cards.Count > 0 && cards[0].Tracked is { SoundAsked: true, Alert.Severity: AlertSeverity.Critical } loudest
            && Settings.Sound && now - _soundAskedAt >= SoundEvery)
        {
            _soundAskedAt = now;
            _requests.Add(new PlaySound(loudest.Alert.Key));
        }

        Control(cards.Count > 0 && cards[0].Tracked.Alert.Severity == AlertSeverity.Critical ? cards[0].Tracked : null, now);

        foreach (var ended in _ended)
            ended.Since ??= now;
        _ended.RemoveAll(e => now - e.Since >= EndedFor);

        return new ScreenView(
            [.. cards.Select(Card)],
            [.. pills.Select(p => new AlertPill(p.Tracked.Alert, NameOf(p.Person), IsStale(p.Person, now)))])
        {
            Ended = [.. _ended.Select(e => e.Name)],
            Passed = [.. passed.Select(Card)],
        };

        AlertCard Card((Person Person, Tracked Tracked) c) => new(
            c.Tracked.Alert, NameOf(c.Person),
            c.Tracked.Alert.Key == _controlled ? _selected : null,
            c.Tracked.AcknowledgeFailed, IsStale(c.Person, now));
    }

    /// <summary>
    /// Takes note that the display has the card of <paramref name="alert"/>. The site is told once, and again
    /// when a sound follows.
    /// </summary>
    public void Drawn(AlertKey alert)
    {
        if (Find(alert) is not { Drawn: false } tracked)
            return;
        tracked.Drawn = true;
        _requests.Add(new ReportShown(alert, tracked.Sounded));
    }

    /// <summary>
    /// Takes note that the sound of <paramref name="alert"/> played. That says nothing about the card, so an
    /// alert that was only heard is not reported as shown.
    /// </summary>
    public void Sounded(AlertKey alert)
    {
        if (Find(alert) is not { Sounded: false } tracked)
            return;
        tracked.Sounded = true;
        if (tracked.Drawn)
            _requests.Add(new ReportShown(alert, SoundPlayed: true));
    }

    /// <summary>
    /// Handles a key of the remote. False when no card takes the remote, and the key belongs to what is
    /// playing.
    /// </summary>
    public bool Press(RemoteKey key, DateTimeOffset now)
    {
        if (!View(now).HoldsRemote || _controlled is not { } alert || Find(alert) is not { } tracked)
            return false;
        if (now - _controlledSince < IgnoreKeysFor || (_heldUntil.TryGetValue(key, out var until) && now < until))
        {
            _heldUntil[key] = now + HeldWithin;
            return true;
        }

        switch (key)
        {
            case RemoteKey.Left:
                _selected = CardChoice.Hide;
                break;
            case RemoteKey.Right when tracked.Alert.CanAcknowledge:
                _selected = CardChoice.Acknowledge;
                break;
            case RemoteKey.Ok when _selected == CardChoice.Acknowledge && tracked.Alert.CanAcknowledge:
                tracked.Acknowledging = true;
                _requests.Add(new Acknowledge(alert));
                break;
            case RemoteKey.Ok or RemoteKey.Back:
                tracked.Hidden = true;
                _requests.Add(new ReportSeen(alert));
                break;
        }

        return true;
    }

    /// <summary>
    /// Takes note that a key was let go. One that was pressed too early answers nothing for as long as it is
    /// held: the remote repeats it, and the repeats after the first second would count.
    /// </summary>
    public void Release(RemoteKey key, DateTimeOffset now)
    {
        if (_heldUntil.TryGetValue(key, out var until) && now + LetGoAfter < until)
            _heldUntil[key] = now + LetGoAfter;
    }

    /// <summary>Takes note that the site took an acknowledgement from here. The card stays away while the alert does.</summary>
    public void Acknowledged(AlertKey alert, DateTimeOffset now)
    {
        if (Find(alert) is { Acknowledging: true } tracked)
            tracked.AcknowledgedAt = now;
    }

    /// <summary>Puts the card back as a new one, saying so, when the site did not take an acknowledgement from here.</summary>
    public void AcknowledgeFailed(AlertKey alert)
    {
        if (Find(alert) is not { Acknowledging: true } tracked)
            return;
        tracked.Acknowledging = false;
        tracked.AcknowledgedAt = null;
        tracked.AcknowledgeFailed = true;
        tracked.CardSince = null;
        if (_controlled == alert)
            _controlled = null;
    }

    /// <summary>What the host has to do, each once, in the order it was asked.</summary>
    public IReadOnlyList<ScreenRequest> TakeRequests()
    {
        ScreenRequest[] requests = [.. _requests];
        _requests.Clear();
        return requests;
    }

    /// <summary>Whether a small card that is up stays for someone to come and see it.</summary>
    private bool Waits(Tracked tracked, DateTimeOffset now) =>
        ArtMode && tracked.Alert.Severity != AlertSeverity.Critical && (tracked.Waiting || now - tracked.CardSince < SmallCardFor);

    /// <summary>
    /// Whether an alert has a place on the screen. Hiding one lasts until it ends, and for that time a less
    /// serious alert of the same person stays away. Another critical one still appears: a hidden "No data"
    /// must not keep back an "Urgent low".
    /// </summary>
    private bool Shows(Person person, Tracked tracked)
    {
        var alert = tracked.Alert;
        if (tracked.Hidden || tracked.Acknowledging || alert.Answered)
            return false;
        if (!alert.RequestedByRule && (alert.Severity == AlertSeverity.Info || alert.Severity < Settings.From))
            return false;
        return alert.Severity == AlertSeverity.Critical
            || !person.Alerts.Values.Any(other => other.Hidden && other.Alert.Severity >= alert.Severity);
    }

    /// <summary>Gives the remote to a card. A new one starts on Hide and ignores the keys at first.</summary>
    private void Control(Tracked? tracked, DateTimeOffset now)
    {
        var key = tracked?.Alert.Key;
        if (key != _controlled)
        {
            _controlled = key;
            _controlledSince = now;
            _selected = CardChoice.Hide;
        }
        else if (tracked is { Alert.CanAcknowledge: false })
        {
            _selected = CardChoice.Hide;
        }
    }

    private Tracked? Find(AlertKey alert) =>
        _people.TryGetValue(alert.Person, out var person) && person.Alerts.TryGetValue(alert.Alert, out var tracked)
            ? tracked
            : null;

    private string? NameOf(Person person) => _people.Count > 1 ? person.Name : null;

    private static bool IsStale(Person person, DateTimeOffset now) => now - person.LastContact >= StaleAfter;

    /// <summary>The most serious first, then the one that started first, so a card does not move under the thumb.</summary>
    private static int ByUrgency((Person Person, Tracked Tracked) a, (Person Person, Tracked Tracked) b)
    {
        var severity = b.Tracked.Alert.Severity.CompareTo(a.Tracked.Alert.Severity);
        if (severity != 0)
            return severity;
        var started = a.Tracked.Alert.StartedAt.CompareTo(b.Tracked.Alert.StartedAt);
        return started != 0 ? started : a.Tracked.Alert.Key.Alert.CompareTo(b.Tracked.Alert.Key.Alert);
    }

    private sealed class Person
    {
        /// <summary>Their place among the others. A dictionary gives someone new the place of someone who went.</summary>
        public required int Place { get; init; }
        public required string Name { get; set; }
        public required DateTimeOffset LastContact { get; set; }
        public DateTimeOffset AskedAt { get; set; } = DateTimeOffset.MinValue;
        public bool Heard { get; set; }
        public Glucose? Glucose { get; set; }
        public DateTimeOffset GlucoseAskedAt { get; set; } = DateTimeOffset.MinValue;
        public Theme? Theme { get; set; }
        public Dictionary<Guid, Tracked> Alerts { get; } = [];

        /// <summary>What was hidden before the app started, until the site first says which alerts are still active.</summary>
        public required HashSet<Guid> HiddenBefore { get; init; }
    }

    private sealed class Ended
    {
        public required string Name { get; init; }
        public DateTimeOffset? Since { get; set; }
    }

    private sealed class Tracked
    {
        public required TvAlert Alert { get; set; }
        public DateTimeOffset? CardSince { get; set; }

        /// <summary>Whether its card waited over art when it was last on the screen.</summary>
        public bool Waiting { get; set; }
        public bool SoundAsked { get; set; }
        public bool Drawn { get; set; }
        public bool Sounded { get; set; }
        public bool Hidden { get; set; }
        public bool Acknowledging { get; set; }
        public DateTimeOffset? AcknowledgedAt { get; set; }
        public bool AcknowledgeFailed { get; set; }
    }
}
