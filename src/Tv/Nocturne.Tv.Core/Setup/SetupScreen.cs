using Nocturne.Core.Models;
using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Charts;
using Nocturne.Tv.Core.Sites;

namespace Nocturne.Tv.Core.Setup;

/// <summary>A line the remote can select.</summary>
/// <param name="Label">What it is.</param>
/// <param name="Value">What it is set to, if it is a setting.</param>
public sealed record SetupRow(string Label, string? Value = null);

/// <summary>One page of the app's own screen.</summary>
/// <param name="Title">Its heading.</param>
/// <param name="Text">An explanation under the heading.</param>
/// <param name="LogIn">How to approve this TV on a phone, on the page that waits for it.</param>
/// <param name="Field">
/// The text so far when the page asks for text, or null when it does not.
/// </param>
/// <param name="Typing">
/// Whether the keyboard is to be open for the field. The host gives what was typed to
/// <see cref="SetupScreen.Typed"/> when it closes.
/// </param>
/// <param name="Rows">What the remote can select.</param>
/// <param name="Selected">The row it is on, or <see cref="SetupScreen.OnField"/>.</param>
/// <param name="Panels">The glucose of each person to show beside the rows.</param>
public sealed record SetupPage(
    string Title, string? Text, SetupLogIn? LogIn, string? Field, bool Typing, IReadOnlyList<SetupRow> Rows, int Selected,
    IReadOnlyList<GlucosePanel> Panels)
{
    /// <summary>The full chart, on a page that shows one person, or null on the others.</summary>
    public SetupChart? Chart { get; init; }
}

/// <summary>The full chart of a person and its legend.</summary>
/// <param name="Person">Whose it is. It is asked for also when <paramref name="Legend"/> is still empty.</param>
/// <param name="Legend">The parts of the chart, in lines of <see cref="SetupScreen.LegendColumns"/>.</param>
/// <param name="Selected">The part the remote is on, or null when it is on the rows of the page.</param>
public sealed record SetupChart(Guid Person, IReadOnlyList<LegendItem> Legend, ChartPart? Selected);

/// <summary>A part of the chart in the legend.</summary>
/// <param name="Part">The part.</param>
/// <param name="Name">What it is called.</param>
/// <param name="Shown">Whether the chart shows it.</param>
public sealed record LegendItem(ChartPart Part, string Name, bool Shown);

/// <summary>The ways to approve this TV.</summary>
/// <param name="Scan">What a phone opens when it scans the page, or null when that does not fit in a QR code.</param>
/// <param name="Address">The page to open without scanning.</param>
/// <param name="Code">What to enter there.</param>
public sealed record SetupLogIn(string? Scan, string Address, string Code);

/// <summary>What the setup pages do to the rest of the app.</summary>
public interface ISetupActions
{
    IReadOnlyList<FollowedPerson> People { get; }

    AlertScreenSettings Settings { get; set; }

    /// <summary>Whether the TV knows what it stored. Until it does, there is nothing to choose.</summary>
    bool WasRead { get; }

    /// <summary>Whether the TV has stored everything it has to know after a restart.</summary>
    bool Saved { get; }

    bool Follows(Uri address);

    /// <summary>Asks a site for a pairing code.</summary>
    Task<SitePairing> StartPairingAsync(Uri address, bool mayAcknowledge, CancellationToken ct);

    /// <summary>Waits until the code is answered. The link it gives is not followed yet.</summary>
    Task<(PairingOutcome Outcome, SiteLink? Link)> WaitForPairingAsync(SitePairing pairing, CancellationToken ct);

    /// <summary>Stores a new link and starts following it.</summary>
    void Follow(SiteLink link);

    /// <summary>Ends a link that came after someone left the page, so the site keeps no access for nobody.</summary>
    void Abandon(SiteLink link);

    void Rename(Guid person, string name);

    void Disconnect(Guid person);

    /// <summary>The link to the site of a person, or null when the TV does not follow them.</summary>
    SiteLink? LinkOf(Guid person);

    /// <summary>Follows a person through a new link in place of the one the TV has.</summary>
    void Replace(SiteLink link);

    /// <summary>The parts of the chart to show for a person.</summary>
    IReadOnlyCollection<ChartPart> PartsOf(Guid person);

    /// <summary>Shows or hides a part of the chart of a person.</summary>
    void Switch(Guid person, ChartPart part);
}

/// <summary>
/// The app's own screen: who the TV follows, and its settings. Like <see cref="AlertScreen"/> it draws
/// nothing, and belongs to the thread that draws.
/// </summary>
public sealed class SetupScreen
{
    /// <summary>The most people one TV follows, so that the names on it stay large enough to read.</summary>
    public const int MostPeople = 4;

    /// <summary>The place above the rows, where the field of a page is.</summary>
    public const int OnField = -1;

    /// <summary>How many parts are in a line of the legend.</summary>
    public const int LegendColumns = 6;

    private readonly ISetupActions _actions;
    private readonly Action<Action> _post;
    private Func<Page> _page;
    private int _selected;
    private bool _typing;
    private string? _typed;
    private CancellationTokenSource? _pairing;

    /// <summary>The part of the legend the remote is on. It is not a place, because parts come and go with the data.</summary>
    private ChartPart? _onLegend;

    public SetupScreen(ISetupActions actions, Action<Action> post) =>
        (_actions, _post, _page) = (actions, post, Home);

    /// <summary>What to draw now.</summary>
    public SetupPage View
    {
        get
        {
            var page = _page();
            _selected = Math.Max(page.First, Math.Min(_selected, page.Rows.Length - 1));
            return new SetupPage(
                page.Title, page.Text, page.LogIn, page.Field is null ? null : _typed ?? page.Field, page.Field is not null && _typing,
                [.. page.Rows.Select(r => r.Row)], _selected, page.Panels)
            { Chart = ChartOf(page) };
        }
    }

    private SetupChart? ChartOf(Page page)
    {
        if (page.Panels.Count != 1 || page.Person is not { } person)
            return null;
        var shown = _actions.PartsOf(person);
        LegendItem[] legend = [.. (page.Panels[0].Chart?.Parts ?? []).Select(p => new LegendItem(p, TreatmentChart.NameOf(p), shown.Contains(p)))];
        if (_onLegend is { } part && legend.All(i => i.Part != part))
            _onLegend = null;
        return new SetupChart(person, legend, _onLegend);
    }

    /// <summary>Handles a key of the remote. False when it leaves the app, whose alerts go on.</summary>
    public bool Press(RemoteKey key)
    {
        var page = _page();
        if (ChartOf(page) is { Legend.Count: > 0 } chart && PressOnLegend(key, chart))
            return true;
        switch (key)
        {
            case RemoteKey.Up:
                _selected = Math.Max(page.First, _selected - 1);
                break;
            case RemoteKey.Down:
                _selected = Math.Max(0, Math.Min(page.Rows.Length - 1, _selected + 1));
                break;
            case RemoteKey.Ok when _selected == OnField:
                _typing = true;
                break;
            case RemoteKey.Ok when _selected < page.Rows.Length:
                page.Rows[_selected].Choose();
                break;
            case RemoteKey.Back:
                if (page.Back is null)
                    return false;
                page.Back();
                break;
        }

        return true;
    }

    /// <summary>Handles a key for the legend, which Right goes to. False when the key is for the rows.</summary>
    private bool PressOnLegend(RemoteKey key, SetupChart chart)
    {
        if (chart.Selected is not { } part)
        {
            if (key != RemoteKey.Right)
                return false;
            _onLegend = chart.Legend[0].Part;
            return true;
        }

        var at = chart.Legend.ToList().FindIndex(i => i.Part == part);
        var to = key switch
        {
            RemoteKey.Left when at % LegendColumns > 0 => at - 1,
            RemoteKey.Right when at % LegendColumns < LegendColumns - 1 => at + 1,
            RemoteKey.Up when at >= LegendColumns => at - LegendColumns,
            // The last line can be shorter.
            RemoteKey.Down when at / LegendColumns < (chart.Legend.Count - 1) / LegendColumns => Math.Min(at + LegendColumns, chart.Legend.Count - 1),
            _ => at,
        };
        if (key == RemoteKey.Ok)
            _actions.Switch(chart.Person, part);
        _onLegend = key == RemoteKey.Back || (key == RemoteKey.Left && to == at) ? null : chart.Legend[Math.Min(to, chart.Legend.Count - 1)].Part;
        return true;
    }

    /// <summary>Takes what was typed once the keyboard is closed, and goes on to the button under the field.</summary>
    public void Typed(string text) => (_typed, _typing, _selected) = (text.Trim(), false, 0);

    private void Go(Func<Page> page) =>
        (_page, _selected, _typed, _typing, _onLegend) = (page, page().First, null, true, null);

    private void GoHome()
    {
        _pairing?.Cancel();
        _pairing = null;
        Go(Home);
    }

    private Page Home()
    {
        if (!_actions.WasRead)
        {
            return new Page(
                "Nocturne",
                "This TV cannot read its connections, so it shows no alerts. It keeps trying. If this stays after a restart of the TV, remove the app and install it again.",
                []);
        }

        var people = _actions.People;
        var settings = _actions.Settings;
        List<(SetupRow, Action)> rows =
        [
            .. people.Select(p => (new SetupRow(p.Name, p.InContact ? "Connected" : "No connection"), (Action)(() => Go(() => PersonPage(p.Person))))),
        ];
        if (people.Count < MostPeople)
            rows.Add((new SetupRow(people.Count == 0 ? "Connect to Nocturne" : "Add a person"), () => Go(() => AddressPage(null, ""))));
        rows.Add((
            new SetupRow("Alerts to show", settings.From == AlertSeverity.Critical ? "Critical" : "Warning and critical"),
            () => _actions.Settings = settings with
            {
                From = settings.From == AlertSeverity.Critical ? AlertSeverity.Warning : AlertSeverity.Critical,
            }));
        rows.Add((
            new SetupRow("Sound for critical alerts", settings.Sound ? "On" : "Off"),
            () => _actions.Settings = settings with { Sound = !settings.Sound }));
        return new Page(
            "Nocturne",
            !_actions.Saved ? "This TV could not store its connections. Free up space on it, or connect again after a restart."
                : people.Count == 0
                ? "This TV shows alerts over what is playing. Keep your phone near you: a TV can be off or muted."
                : "Alerts show over what is playing. Press Back to return to it.",
            [.. rows])
        { Panels = [.. people.Select(p => p.Panel)], Person = people.Count == 1 ? people[0].Person : null };
    }

    private Page PersonPage(Guid person)
    {
        if (_actions.People.FirstOrDefault(p => p.Person == person) is not { } followed)
            return Message("Disconnected", "The TV no longer shows alerts for this person.");
        return new Page(followed.Name,
            followed.InContact ? "Connected." : "No connection to Nocturne. The TV keeps trying.",
        [
            .. followed.MayChart ? [] : new (SetupRow, Action)[] { (new SetupRow("Show insulin and carbs"), () => AskForChart(followed)) },
            (new SetupRow("Change name"), () => Go(() => NamePage(followed))),
            (new SetupRow("Disconnect"), () => Go(() => DisconnectPage(followed))),
        ])
        { Back = GoHome, Panels = [followed.Panel], Person = followed.Person };
    }

    private Page NamePage(FollowedPerson person) =>
        new("Name on this TV", null,
        [
            (new SetupRow("Save"), () =>
            {
                if (_typed is { Length: > 0 } name)
                    _actions.Rename(person.Person, name);
                Go(() => PersonPage(person.Person));
            }),
        ])
        {
            Field = person.Name,
            Back = () => Go(() => PersonPage(person.Person)),
        };

    private Page DisconnectPage(FollowedPerson person) =>
        new($"Disconnect {person.Name}?", "This TV will not show their alerts, and removes what it stored.",
        [
            (new SetupRow("Cancel"), () => Go(() => PersonPage(person.Person))),
            (new SetupRow("Disconnect"), () =>
            {
                _actions.Disconnect(person.Person);
                GoHome();
            }),
        ])
        { Back = () => Go(() => PersonPage(person.Person)) };

    private Page AddressPage(string? problem, string text) =>
        new("Nocturne address",
            problem ?? "Enter the address you open Nocturne with, for example alex.example.com. If yours starts with http://, enter that too.",
        [
            (new SetupRow("Connect"), () =>
            {
                var entered = _typed ?? text;
                if (AddressFrom(entered) is not { } address)
                    Go(() => AddressPage("That is not a web address. Check it and try again.", entered));
                else if (_actions.Follows(address))
                    Go(() => AddressPage("This TV is already connected to that address.", entered));
                else
                    Go(() => AcknowledgePage(address, entered));
            }),
        ])
        {
            Field = text,
            Back = GoHome,
        };

    private Page AcknowledgePage(Uri address, string entered) =>
        new("Acknowledge from this TV?", "Acknowledging stops an alert for everyone. Anyone with the remote could do it.",
        [
            (new SetupRow("No, only hide alerts here"), () => Pair(address, entered, mayAcknowledge: false)),
            (new SetupRow("Yes, allow it"), () => Pair(address, entered, mayAcknowledge: true)),
        ])
        { Back = () => Go(() => AddressPage(null, entered)) };

    private Page Message(string title, string text) =>
        new(title, text, [(new SetupRow("OK"), GoHome)]) { Back = GoHome };

    /// <summary>
    /// Asks the site of a person again, for a TV that was connected before it asked for insulin and carbs, or by someone
    /// who may not see them. The old link stays until the new one is there.
    /// </summary>
    private void AskForChart(FollowedPerson person)
    {
        if (_actions.LinkOf(person.Person) is { } link)
            Pair(link.Address, "", link.MayAcknowledge, link);
    }

    private void Pair(Uri address, string entered, bool mayAcknowledge, SiteLink? inPlaceOf = null)
    {
        var pairing = _pairing = new CancellationTokenSource();
        Go(() => new Page("Connecting", address.Host, [(new SetupRow("Cancel"), GoHome)]) { Back = GoHome });
        _ = Task.Run(() => PairAsync(address, entered, mayAcknowledge, inPlaceOf, pairing));
    }

    private async Task PairAsync(Uri address, string entered, bool mayAcknowledge, SiteLink? inPlaceOf, CancellationTokenSource stop)
    {
        // Someone who left the page does not get it back, nor a link they no longer wait for.
        void Show(Action action, Action? left = null) => _post(() =>
        {
            if (_pairing == stop)
                action();
            else
                left?.Invoke();
        });

        try
        {
            var pairing = await _actions.StartPairingAsync(address, mayAcknowledge, stop.Token).ConfigureAwait(false);
            var code = pairing.Code;
            Show(() => Go(() => new Page(
                code.ToScan is null ? "Log in on your phone or computer" : "Scan to log in", null, [])
            { LogIn = new SetupLogIn(code.ToScan, code.Address, code.Code), Back = GoHome }));

            var (outcome, link) = await _actions.WaitForPairingAsync(pairing, stop.Token).ConfigureAwait(false);
            Show(() =>
            {
                if (link is not null && inPlaceOf is not null)
                    _actions.Replace(link with { Person = inPlaceOf.Person, Name = inPlaceOf.Name });
                else if (link is not null)
                    _actions.Follow(link);
                Go(() => outcome switch
                {
                    PairingOutcome.Connected when inPlaceOf is not null => link?.MayChart == false
                        ? Message("Only the glucose", "The person who approved this TV may not see insulin and carbs. Ask someone who can to approve it.")
                        : Message("Connected", "This TV now shows insulin and carbs too."),
                    PairingOutcome.Connected when mayAcknowledge && link?.MayAcknowledge == false => Message(
                        "Connected", "This TV now shows alerts over what is playing. It cannot acknowledge them, because the person who approved it may not."),
                    PairingOutcome.Connected => Message("Connected", "This TV now shows alerts over what is playing."),
                    PairingOutcome.Refused => Message("Not connected", "The request was refused."),
                    PairingOutcome.NotAllowed => Message(
                        "Not connected", "The person who approved this TV may not see alerts. Ask someone who can to approve it."),
                    _ => Message("Not connected", "The code expired. Start again to get a new one."),
                });
            },
            left: () =>
            {
                if (link is not null)
                    _actions.Abandon(link);
            });
        }
        catch (TooManyRequestsException)
        {
            Show(() => Go(() => Message("Not connected", "There were too many tries. Wait a few minutes, then try again.")));
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, stop.Token))
        {
            Show(() => Go(() => inPlaceOf is null
                ? AddressPage($"Could not connect to {address.Host}. Check the address and try again.", entered)
                : Message("Not changed", $"Could not connect to {address.Host}. Try again later.")));
        }
        catch (Exception)
        {
            // Someone left the page.
        }
    }

    /// <summary>The address of a site as someone types it with a remote, usually without a scheme.</summary>
    private static Uri? AddressFrom(string text)
    {
        var full = text.Contains("://") ? text : "https://" + text;
        return Uri.TryCreate(full, UriKind.Absolute, out var address)
               && address.Scheme is "https" or "http" && address.Host.Length > 0 && !text.Contains(' ')
            ? new Uri(address.GetLeftPart(UriPartial.Authority))
            : null;
    }

    private sealed record Page(string Title, string? Text, (SetupRow Row, Action Choose)[] Rows)
    {
        public SetupLogIn? LogIn { get; init; }
        public string? Field { get; init; }
        public int First => Field is null ? 0 : OnField;
        public Action? Back { get; init; }
        public IReadOnlyList<GlucosePanel> Panels { get; init; } = [];

        /// <summary>Whose page it is, when it shows one person.</summary>
        public Guid? Person { get; init; }
    }
}
