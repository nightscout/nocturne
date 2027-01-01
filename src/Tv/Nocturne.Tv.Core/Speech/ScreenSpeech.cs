using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Charts;
using Nocturne.Tv.Core.Setup;

namespace Nocturne.Tv.Core.Speech;

/// <summary>
/// Decides what to read aloud of the screen, for someone who cannot see it: what comes up, what the remote goes to, and
/// what changes by itself. Like the screens it makes no sound, and belongs to the thread that draws.
/// </summary>
/// <remarks>
/// A new glucose is not read while the range stays the same: with one every few minutes, nobody could follow a film or
/// another voice. Up or Down where they go nowhere reads all of it again.
/// </remarks>
public sealed class ScreenSpeech
{
    private Own? _own;
    private ScreenView _alerts = new([], []);

    /// <summary>
    /// What to say now that the screen shows this, in the order to say it.
    /// </summary>
    /// <param name="own">The app's own screen, or null while it is closed.</param>
    /// <param name="alerts">What is over it, or over what is playing.</param>
    /// <param name="clock">The time of the sites.</param>
    /// <param name="again">Whether someone pressed a key that asks for it again where it changed nothing.</param>
    public IReadOnlyList<Utterance> Next(SetupView? own, ScreenView alerts, DateTimeOffset clock, bool again = false)
    {
        var said = new List<Utterance>();
        // While a card has the remote, the keys are for the card.
        AddOwn(own is null ? null : Own.Of(own), again && !alerts.HoldsRemote, alerts.Cards.Count > 0, said);
        AddAlerts(alerts, clock, again && alerts.HoldsRemote, said);
        return said;
    }

    /// <summary>Takes all that is on the screen as not said yet.</summary>
    public void Forget() => (_own, _alerts) = (null, new ScreenView([], []));

    private void AddOwn(Own? now, bool again, bool isAlerting, List<Utterance> said)
    {
        var before = _own;
        _own = now;
        if (now is null)
            return;
        if (now.Page != before?.Page)
        {
            said.Add(new Utterance(Words.Join(now.All, now.Panel, now.Item), Interrupts: true));
            return;
        }

        if (now.Panel != before.Panel)
            said.Add(new Utterance(Words.Join(now.Panel, now.Item), Interrupts: true));
        else if (now.On != before.On)
            said.Add(new Utterance(now.Item, Interrupts: true));
        else if (again)
            said.Add(new Utterance(Words.Join(now.All, now.Panel, now.Item), Interrupts: true));

        // These come by themselves, so they wait for what is being said.
        foreach (var (person, state, isThere, text) in now.People)
        {
            var was = before.People.FirstOrDefault(p => p.Person == person);
            // The app opens without a glucose, and the first one takes the place of saying so.
            if (was.State is not null && was.State != state)
                said.Add(new Utterance(text, Interrupts: isThere && !was.IsThere && !isAlerting));
        }

        if (now.Notice is { } notice && notice != before.Notice)
            said.Add(new Utterance(Words.Join(notice), Interrupts: false));
    }

    private void AddAlerts(ScreenView now, DateTimeOffset clock, bool again, List<Utterance> said)
    {
        var before = _alerts;
        _alerts = now;
        var (held, holds) = (HolderOf(before), HolderOf(now));

        if (held is not null && holds is null)
        {
            // Not that the alert is over: someone can have hidden or answered it.
            said.Add(now.Pills.Any(p => p.Alert.Key == held.Alert.Key)
                ? new Utterance(Words.Join("Still active", AlertWords.Heading(held.PersonName, held.Alert)), Interrupts: false)
                : new Utterance("Alert card closed.", Interrupts: true));
        }

        var interrupts = true;
        foreach (var card in now.Cards)
        {
            var was = before.Cards.FirstOrDefault(c => c.Alert.Key == card.Alert.Key);
            var isNew = was is null || was.Alert.Severity < card.Alert.Severity || (card.AcknowledgeFailed && !was.AcknowledgeFailed);
            var takesRemote = card.Selected is not null && held?.Alert.Key != card.Alert.Key;
            if (isNew || takesRemote || (again && card.Selected is not null))
            {
                // The first critical one goes before all else, and the others follow it.
                said.Add(new Utterance(TextOf(card, clock), Interrupts: card.Large && interrupts));
                interrupts = false;
            }
            else if (card.Selected != was!.Selected && card.Selected is { } selected)
            {
                said.Add(new Utterance(TextOf(selected), Interrupts: true));
            }
        }

        if (IsStale(now) && !IsStale(before))
            said.Add(new Utterance("No contact with Nocturne. The alerts on the TV can be out of date.", Interrupts: false));
        foreach (var name in now.Ended.Except(before.Ended))
            said.Add(new Utterance(Words.Join(AlertWords.Ended(name), AlertWords.OpenToReconnect), Interrupts: false));
    }

    private static AlertCard? HolderOf(ScreenView view) => view.Cards.FirstOrDefault(c => c.Selected is not null);

    private static bool IsStale(ScreenView view) => view.Cards.Any(c => c.Stale) || view.Pills.Any(p => p.Stale);

    private static string TextOf(AlertCard card, DateTimeOffset clock) => Words.Join(
        card.Alert.Severity switch
        {
            AlertSeverity.Critical => "Critical alert",
            AlertSeverity.Warning => "Warning",
            _ => "Alert",
        },
        AlertWords.Heading(card.PersonName, card.Alert),
        Words.WithAge(AlertWords.Detail(card, clock)),
        card.Selected is { } selected ? TextOf(selected) : null,
        card is { Selected: CardChoice.Hide, Alert.CanAcknowledge: true } ? "To acknowledge, press Right, then OK" : null);

    private static string TextOf(CardChoice choice) => choice == CardChoice.Hide ? "Hide, button." : "Acknowledge, button.";

    /// <summary>The app's own screen in words.</summary>
    /// <param name="Page">What tells it from another screen. All of a new one is read.</param>
    /// <param name="All">What is on it, apart from what the remote can go to.</param>
    /// <param name="Panel">The open settings, or null.</param>
    /// <param name="On">What the remote is on, and how that is set.</param>
    /// <param name="Item">The same in words.</param>
    private sealed record Own(string Page, string All, string? Panel, string On, string Item)
    {
        public IReadOnlyList<(Guid Person, string State, bool IsThere, string Text)> People { get; init; } = [];

        public string? Notice { get; init; }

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
            return new Own(all, all, null, item, item);
        }

        private static Own Of(SetupMain main)
        {
            var one = main.Chart is null ? null : main.People.FirstOrDefault(p => p.Person == main.Chart.Person);
            var panel = main.Panel;
            var (on, item) = OnOf(main);
            return new Own(
                $"{main.Start?.Title} {main.Start?.Text} {main.Chart?.Person}",
                Words.Join(
                    main.Start?.Title, main.Start?.Text, one is null ? null : Words.Of(one.Panel), main.Notice,
                    main.SoundOff ? "The sound for critical alerts is off" : null),
                panel is null ? null : Words.Join(panel.Title, panel.Text, panel.Hint), on, item)
            {
                People = [.. main.People.Select(p => (p.Person, p.Panel.State, p.Panel.Field != GlucoseField.None, Words.Of(p.Panel)))],
                Notice = main.Notice,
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
