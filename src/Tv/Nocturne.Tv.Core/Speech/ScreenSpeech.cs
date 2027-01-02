using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Charts;
using Nocturne.Tv.Core.Setup;

namespace Nocturne.Tv.Core.Speech;

/// <summary>
/// Reads the screen aloud, for someone who cannot see it: what comes up, what the remote goes to, and what changes by
/// itself. Like the screens it belongs to the thread that draws.
/// </summary>
/// <remarks>
/// What waits is not a text but what it is about. It gets its words when its turn comes, so that they are true then, and
/// has none when it is over. An alert waits until it was read, however long the voice takes, and also after the time of
/// its card, until it ends or someone hides or answers it.
/// A new glucose is not read while the range stays the same: with one every few minutes, nobody could follow a film.
/// </remarks>
public sealed class ScreenSpeech(IVoice voice)
{
    private readonly List<Topic> _waiting = [];
    private Topic? _current;

    /// <summary>The last alert that something else on the TV cut off. It is read again once, and not without end.</summary>
    private Topic? _cutOff;

    /// <summary>What the voice did not take, how often, and when it is asked again. Meanwhile the rest has its turn.</summary>
    private readonly Dictionary<Topic, (int Times, DateTimeOffset At)> _failed = [];

    /// <summary>Whether the card that is being read had the remote, so that its buttons were read too.</summary>
    private bool _currentHeld;
    private Own? _own;
    private ScreenView _alerts = new([], []);
    private Viewer _viewer;

    /// <summary>What waited of the app's own screen as someone opened it or pressed a key on it, so that they are there to hear it.</summary>
    private readonly HashSet<Topic> _asked = [];
    private DateTimeOffset _clock;
    private DateTimeOffset _notBefore = DateTimeOffset.MinValue;

    /// <summary>What there can be to say, in the order to say it.</summary>
    private enum About
    {
        /// <summary>The button of a card that the remote went to.</summary>
        Button,
        CardClosed,
        Alert,
        LostContact,
        LinkEnded,

        /// <summary>What the remote is on, on the app's own screen.</summary>
        Item,

        /// <summary>The settings that opened, and what the remote is on.</summary>
        Panel,

        /// <summary>All of the app's own screen.</summary>
        Screen,
        Person,
        Notice,

        /// <summary>An alert that was read before, as a part of all that is on the screen.</summary>
        AlertAgain,
    }

    /// <summary>Lets the sound of an alert end before the next text begins.</summary>
    public void WaitUntil(DateTimeOffset time) => _notBefore = time;

    /// <summary>Takes all that is on the screen as not read yet.</summary>
    public void Forget()
    {
        _waiting.Clear();
        _failed.Clear();
        _asked.Clear();
        (_current, _cutOff, _own, _alerts) = (null, null, null, new ScreenView([], []));
    }

    /// <summary>Takes the app's own screen as not read yet, as when someone opens it again.</summary>
    public void ForgetOwn() => _own = null;

    /// <summary>Takes note of what the screen shows, and has the voice say what is next. Call it after each drawing.</summary>
    /// <param name="own">The app's own screen, or null while nobody sees it.</param>
    /// <param name="alerts">What is over it, or over what is playing.</param>
    /// <param name="clock">The time of the sites.</param>
    /// <param name="now">The time now.</param>
    /// <param name="again">Whether someone pressed a key that asks for all of it again where it changes nothing.</param>
    /// <param name="viewer">Who is at the app's own screen. While that is unknown only what they asked for is read of it.</param>
    public void Show(SetupView? own, ScreenView alerts, DateTimeOffset clock, DateTimeOffset now, bool again = false, Viewer viewer = Viewer.Here)
    {
        if (_current is { } last && voice.Text is not TextState.Speaking and var end)
        {
            _current = null;
            if (end == TextState.Failed)
            {
                Failed(last, now);
            }
            else if (end == TextState.CutOff && last.About == About.Alert && last != _cutOff)
            {
                _cutOff = last;
                Wait(last);
            }
            else
            {
                _failed.Remove(last);
            }
        }

        // What was read is asked for only if someone asks again.
        _asked.RemoveWhere(t => t != _current && !_waiting.Contains(t));
        (_clock, _viewer) = (clock, viewer);
        // First, as an alert that is there already keeps the rest from cutting it off.
        TakeAlerts(alerts, again && alerts.HoldsRemote);
        TakeOwn(own is null ? null : Own.Of(own), again && !alerts.HoldsRemote);
        if (viewer == Viewer.Asks)
            _asked.UnionWith(_waiting.Where(t => t.IsOwn));
        EndWhatIsGone();
        if (_current is null && now >= _notBefore && voice.IsReady)
            SayNext(now);
    }

    private void SayNext(DateTimeOffset now)
    {
        foreach (var next in _waiting.Where(t => MayFollow(t, now)).OrderBy(PlaceOf).ToList())
        {
            _waiting.Remove(next);
            if (TextOf(next) is not { Length: > 0 } text)
            {
                _failed.Remove(next);
                continue;
            }

            if (voice.Say(text))
                (_current, _currentHeld) = (next, next.About == About.Alert && HolderOf(_alerts)?.Alert.Key == next.Alert);
            else
                Failed(next, now);
            return;
        }
    }

    /// <summary>
    /// Whether what changes by itself on the app's own screen is read. A page to connect or to log in changes only after
    /// someone began that, perhaps on a phone.
    /// </summary>
    private bool ReadsOwn => _viewer != Viewer.Unknown || _own is { IsMain: false };

    private bool MayFollow(Topic topic, DateTimeOffset now) =>
        (ReadsOwn || !topic.IsOwn || _asked.Contains(topic)) && (!_failed.TryGetValue(topic, out var failed) || now >= failed.At);

    /// <summary>Has a topic wait longer each time, as the voice can be at fault, or the text.</summary>
    private void Failed(Topic topic, DateTimeOffset now)
    {
        var times = _failed.TryGetValue(topic, out var before) ? before.Times + 1 : 1;
        _failed[topic] = (times, now + TimeSpan.FromSeconds(Math.Min(300, 5 * Math.Pow(2, times - 1))));
        Wait(topic);
    }

    /// <summary>The card that has the remote goes before the other critical ones, and those before the rest.</summary>
    private int PlaceOf(Topic topic)
    {
        var place = 10 * (int)topic.About;
        if (topic.About != About.Alert)
            return place;
        var card = CardOf(_alerts, topic.Alert);
        return card?.Selected is not null ? place : card?.Large == true ? place + 1 : place + 2;
    }

    private void Wait(Topic topic)
    {
        if (!_waiting.Contains(topic))
            _waiting.Add(topic);
    }

    /// <summary>Has a topic read next after what is being read, or in its place.</summary>
    private void Add(Topic topic, bool cuts = false)
    {
        _failed.Remove(topic);
        Wait(topic);
        if (cuts)
            Cut(topic);
    }

    /// <summary>Ends what is being read. It is read again later, unless <paramref name="by"/> takes its place.</summary>
    private void Cut(Topic by)
    {
        if (_current is not { } current)
            return;
        voice.Stop();
        _current = null;
        if (!Replaces(by, current))
            Wait(current);
        else if (by.IsOwn && current.IsOwn)
            _asked.Add(by);
    }

    /// <summary>Whether nobody misses what was cut off once the other was read.</summary>
    private static bool Replaces(Topic by, Topic current) => current.About switch
    {
        About.Button or About.CardClosed => true,
        About.Alert => by == current,
        About.Person => false,
        _ => by.IsOwn && current.IsOwn,
    };

    /// <summary>Whether what is being read can be cut off by anything that someone has to hear or asked for.</summary>
    private bool IsReadingLess() => _current is { IsOwn: true } or { About: About.AlertAgain or About.CardClosed };

    private void EndWhatIsGone()
    {
        if (_current is not { } current)
            return;
        var isGone = current.IsOwn ? _own is null : current.About is About.Alert or About.AlertAgain && TextOf(current) is null;
        // Its buttons are those of another card now.
        var lostRemote = _currentHeld && CardOf(_alerts, current.Alert) is { Selected: null };
        if (!isGone && !lostRemote)
            return;
        voice.Stop();
        _current = null;
        if (lostRemote)
            Wait(current);
    }

    private void TakeAlerts(ScreenView now, bool again)
    {
        var before = _alerts;
        _alerts = now;
        var (held, holds) = (HolderOf(before), HolderOf(now));
        foreach (var card in now.Cards)
        {
            var key = card.Alert.Key;
            var was = CardOf(before, key);
            var isNew = was is null || was.Alert.Severity != card.Alert.Severity || (card.AcknowledgeFailed && !was.AcknowledgeFailed);
            if (isNew)
                Add(new Topic(About.Alert, key), cuts: IsReadingLess() || (card.Large && (_current?.Alert == key || !IsReadingCritical())));
            else if (card.Selected is not null && (again || held?.Alert.Key != key))
                Add(new Topic(About.Alert, key), cuts: again);
            else if (card.Selected is not null && card.Selected != was!.Selected)
                Add(new Topic(About.Button, key), cuts: true);
        }

        foreach (var pill in now.Pills.Where(p => before.Pills.All(b => b.Alert.Key != p.Alert.Key)))
            Add(new Topic(About.Alert, pill.Alert.Key));
        if (held is not null && holds is null && !Keys(now).Contains(held.Alert.Key))
            Add(new Topic(About.CardClosed), cuts: _current?.Alert == held.Alert.Key);

        var wasFresh = Keys(before).Except(StaleKeys(before));
        if (StaleKeys(now).Intersect(wasFresh).Any())
            Add(new Topic(About.LostContact));
        foreach (var name in now.Ended.Except(before.Ended))
            Add(new Topic(About.LinkEnded) { Name = name });
    }

    private bool IsReadingCritical() => _current is { About: About.Alert } current && CardOf(_alerts, current.Alert)?.Large == true;

    private void TakeOwn(Own? now, bool again)
    {
        var before = _own;
        _own = now;
        if (now is null)
        {
            _waiting.RemoveAll(t => t.IsOwn);
            return;
        }

        if (now.Page != before?.Page || again)
        {
            _waiting.RemoveAll(t => t.IsOwn);
            AddOwn(About.Screen);
            if (again || (before is null && now.IsMain))
            {
                foreach (var key in Keys(_alerts).Where(k => CardOf(_alerts, k)?.Selected is null && !_waiting.Contains(new Topic(About.Alert, k)) && _current?.Alert != k))
                    Wait(new Topic(About.AlertAgain, key));
            }

            return;
        }

        if (now.Panel != before.Panel)
            AddOwn(About.Panel);
        else if (now.On != before.On)
            AddOwn(About.Item);

        // These come by themselves, so they wait for what is being read.
        foreach (var person in now.People)
        {
            if (before.People.FirstOrDefault(p => p.Person == person.Person) is not { } was || was.State == person.State)
                continue;
            // The app opens without a glucose, and the first one takes the place of saying so.
            if (person.IsThere && !was.IsThere && person.IsFocused && _current is { About: About.Screen or About.Item } current)
                AddOwn(current.About);
            else if (!_waiting.Contains(new Topic(About.Screen)))
                Add(new Topic(About.Person) { Person = person.Person });
        }

        if (now.Notice is not null && now.Notice != before.Notice)
            Add(new Topic(About.Notice));
    }

    /// <summary>Reads a part of the app's own screen in place of another part, but never in place of an alert.</summary>
    private void AddOwn(About about)
    {
        // The larger part has the smaller one in it.
        if (_waiting.Any(t => t.About is About.Item or About.Panel or About.Screen && t.About >= about && !_failed.ContainsKey(t)))
            return;
        _waiting.RemoveAll(t => t.About is About.Item or About.Panel);
        // Nothing ends for a text that has to wait.
        Add(new Topic(about), cuts: IsReadingLess() && (ReadsOwn || _current is { IsOwn: true }));
    }

    /// <summary>The words for it now, or null when it is not on the screen any more.</summary>
    private string? TextOf(Topic topic)
    {
        switch (topic.About)
        {
            case About.Button:
                return CardOf(_alerts, topic.Alert)?.Selected is { } selected ? TextOf(selected) : null;
            case About.CardClosed:
                // Not that the alert is over: someone can have hidden or answered it.
                return HolderOf(_alerts) is null ? "Alert card closed." : null;
            case About.Alert or About.AlertAgain:
                if ((CardOf(_alerts, topic.Alert) ?? _alerts.Passed.FirstOrDefault(c => c.Alert.Key == topic.Alert)) is { } card)
                    return TextOf(card);
                return _alerts.Pills.FirstOrDefault(p => p.Alert.Key == topic.Alert) is { } pill
                    ? Words.Join(
                        "Critical alert, still active", AlertWords.Heading(pill.PersonName, pill.Alert), Words.WithAge(AlertWords.Started(pill.Alert, _clock)),
                        pill.Stale ? AlertWords.NoContact : null)
                    : null;
            case About.LostContact:
                return StaleKeys(_alerts).Any() ? "No contact with Nocturne. The alerts on the TV can be out of date." : null;
            case About.LinkEnded:
                return _alerts.Ended.Contains(topic.Name!) ? Words.Join(AlertWords.Ended(topic.Name!), AlertWords.OpenToReconnect) : null;
            case About.Item:
                return _own?.Item;
            case About.Panel:
                return _own is null ? null : Words.Join(_own.Panel, _own.Item);
            case About.Screen:
                return _own?.All;
            case About.Person:
                return _own?.People.FirstOrDefault(p => p.Person == topic.Person)?.Text;
            default:
                return _own?.Notice is { } notice ? Words.Join(notice) : null;
        }
    }

    private static AlertCard? HolderOf(ScreenView view) => view.Cards.FirstOrDefault(c => c.Selected is not null);

    private static AlertCard? CardOf(ScreenView view, AlertKey key) => view.Cards.FirstOrDefault(c => c.Alert.Key == key);

    private static IEnumerable<AlertKey> Keys(ScreenView view) => view.Cards.Select(c => c.Alert.Key).Concat(view.Pills.Select(p => p.Alert.Key));

    private static IEnumerable<AlertKey> StaleKeys(ScreenView view) =>
        view.Cards.Where(c => c.Stale).Select(c => c.Alert.Key).Concat(view.Pills.Where(p => p.Stale).Select(p => p.Alert.Key));

    private string TextOf(AlertCard card) => Words.Join(
        card.Alert.Severity switch
        {
            AlertSeverity.Critical => "Critical alert",
            AlertSeverity.Warning => "Warning",
            _ => "Alert",
        },
        AlertWords.Heading(card.PersonName, card.Alert),
        Words.WithAge(AlertWords.Detail(card, _clock)),
        card.Selected is { } selected ? TextOf(selected) : null,
        card is { Selected: CardChoice.Hide, Alert.CanAcknowledge: true } ? "To acknowledge, press Right, then OK" : null);

    private static string TextOf(CardChoice choice) => choice == CardChoice.Hide ? "Hide, button." : "Acknowledge, button.";

    private readonly record struct Topic(About About, AlertKey Alert = default)
    {
        public Guid Person { get; init; }

        public string? Name { get; init; }

        /// <summary>Whether it is about the app's own screen, and not about an alert.</summary>
        public bool IsOwn => About is About.Item or About.Panel or About.Screen or About.Person or About.Notice;
    }

    /// <summary>Someone on the app's own screen, whose glucose can change while nobody presses a key.</summary>
    private sealed record Listed(Guid Person, string State, bool IsThere, bool IsFocused, string Text);

    /// <summary>The app's own screen in words.</summary>
    /// <param name="Page">What tells it from another screen. All of a new one is read.</param>
    /// <param name="All">All of it in words, with what the remote is on.</param>
    /// <param name="Panel">The open settings, or null.</param>
    /// <param name="On">What the remote is on, and how that is set.</param>
    /// <param name="Item">The same in words.</param>
    private sealed record Own(string Page, string All, string? Panel, string On, string Item)
    {
        public IReadOnlyList<Listed> People { get; init; } = [];

        public string? Notice { get; init; }

        /// <summary>Whether it is the glucose, and not a page over it.</summary>
        public bool IsMain { get; init; }

        public static Own Of(SetupView view) => view is SetupPage page ? Of(page) : Of((SetupMain)view);

        private static Own Of(SetupPage page)
        {
            var all = page switch
            {
                { LogIn: { } logIn } => Words.Join(
                    page.Title, logIn.Scan is null ? null : "Scan the QR code with your phone, or do this",
                    $"Visit {logIn.Address} and enter code {Words.Spelled(logIn.Code)}", "Press Back to cancel"),
                { Scan: not null } => Words.Join(
                    page.Title, page.Text, "Scan the QR code. Then enter your Nocturne address on your phone", "Press Back to cancel"),
                _ => Words.Join(page.Title, page.Text),
            };
            var item = page.Selected == SetupScreen.OnField
                ? Words.Join(page.Typing ? "Enter it with the keyboard" : "Text field", string.IsNullOrEmpty(page.Field) ? "Empty" : page.Field)
                : page.Selected < page.Rows.Count ? TextOf(page.Rows[page.Selected], null, page.Selected, page.Rows.Count) : "";
            return new Own(all, Words.Join(all, item), null, item, item);
        }

        private static Own Of(SetupMain main)
        {
            var (on, item) = OnOf(main);
            var panel = main.Panel is null ? null : Words.Join(main.Panel.Title, main.Panel.Text, main.Panel.Hint);
            bool IsFocused(ShownPerson person) => person.Person == (main.Chart?.Person ?? main.Focused);
            // Of the others only what a glance would tell.
            var others = Words.Join([.. main.People.Where(p => !IsFocused(p)).Select(p => Words.InShort(p.Panel))]);
            var ofTv = Words.Join(main.Notice, main.SoundOff ? "The sound for critical alerts is off" : null);
            var one = main.People.FirstOrDefault(p => p.Person == main.Chart?.Person);
            return new Own(
                $"{main.Start?.Title} {main.Start?.Text} {main.Chart?.Person}",
                main.Focus == SetupFocus.Person
                    ? Words.Join(item, others, ofTv)
                    : Words.Join(main.Start?.Title, main.Start?.Text, one is null ? null : Words.Of(one.Panel), others, ofTv, panel, item),
                panel, on, item)
            {
                People = [.. main.People.Select(p => new Listed(p.Person, p.Panel.State, p.Panel.Field != GlucoseField.None, IsFocused(p), Words.Of(p.Panel)))],
                Notice = main.Notice,
                IsMain = true,
            };
        }

        private static (string On, string Item) OnOf(SetupMain main)
        {
            switch (main.Focus)
            {
                case SetupFocus.Person:
                    var at = main.People.ToList().FindIndex(p => p.Person == main.Focused);
                    // Their glucose changes while the remote stays on them, and that is no reason to read it.
                    return at < 0 ? ("", "") : (main.Focused.ToString()!, Words.Join(Words.Of(main.People[at].Panel), PlaceOf(at, main.People.Count)));
                case SetupFocus.Panel:
                    var place = 0;
                    foreach (var group in main.Panel!.Groups)
                    {
                        if (main.Panel.Selected < place + group.Rows.Count)
                        {
                            var row = TextOf(group.Rows[main.Panel.Selected - place], group.Heading, main.Panel.Selected, main.Panel.Groups.Sum(g => g.Rows.Count));
                            return (row, row);
                        }

                        place += group.Rows.Count;
                    }

                    return ("", "");
                case SetupFocus.Legend:
                    var legend = main.Chart!.Legend.ToList();
                    var part = legend.FindIndex(i => i.Part == main.Chart.Selected);
                    if (part < 0)
                        return ("", "");
                    var shown = Words.Join($"{NameOf(legend[part])}, switch, {(legend[part].Shown ? "on" : "off")}", PlaceOf(part, legend.Count));
                    // Parts come and go with the data, and then the others have another place.
                    return ($"{legend[part].Part} {legend[part].Shown}", shown);
                case SetupFocus.Button:
                    var button = $"{main.Start?.Button ?? main.Chart?.Ask}, button.";
                    return (button, button);
                case SetupFocus.Settings:
                    return ("Settings", "Settings, button.");
                default:
                    return ("", "");
            }
        }

        private static string NameOf(LegendItem item) => item.Part switch
        {
            ChartPart.Iob => "Insulin on board",
            ChartPart.Cob => "Carbs on board",
            _ => item.Name,
        };

        private static string TextOf(SetupRow row, string? heading, int at, int count)
        {
            var what = row.Kind switch
            {
                RowKind.Choice => $"{row.Label}, {(row.On ? "selected" : "not selected")}",
                RowKind.Switch => $"{row.Label}, switch, {(row.On ? "on" : "off")}",
                _ => row.Value is null ? $"{row.Label}, button" : $"{row.Label}, {row.Value}, button",
            };
            return Words.Join(heading, what, PlaceOf(at, count));
        }

        private static string? PlaceOf(int at, int count) => count > 1 ? $"{at + 1} of {count}" : null;
    }
}
