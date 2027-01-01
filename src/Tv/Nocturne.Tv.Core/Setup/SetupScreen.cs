using Nocturne.Core.Models;
using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Charts;
using Nocturne.Tv.Core.Sites;

namespace Nocturne.Tv.Core.Setup;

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

    /// <summary>Serves the page on which a phone enters an address, or gives null when this TV cannot.</summary>
    PhonePage? OpenPhonePage(Func<string, bool, Task<PhoneAnswer>> answer);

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
/// The app's own screen: the glucose of everybody the TV follows, and its settings. Like <see cref="AlertScreen"/> it draws
/// nothing, and belongs to the thread that draws.
/// </summary>
public sealed class SetupScreen
{
    /// <summary>The most people one TV follows, so that the names on it stay large enough to read.</summary>
    public const int MostPeople = 4;

    /// <summary>The place above the rows, where the field of a page is.</summary>
    public const int OnField = -1;

    /// <summary>How many parts are in a line of the legend.</summary>
    public const int LegendColumns = 3;

    private const string NoAddress = "That is not a web address. Check it and try again.";
    private const string AlreadyConnected = "This TV is already connected to that address.";
    private const string TooManyTries = "There were too many tries. Wait a few minutes, then try again.";
    private const string AskForCharts = "Show insulin and carbs";

    /// <summary>How long the code to enter an address on a phone works.</summary>
    private static readonly TimeSpan ScanFor = TimeSpan.FromMinutes(10);

    private readonly TimeSpan _scanFor;
    private readonly ISetupActions _actions;
    private readonly Action<Action> _post;

    /// <summary>The page over the whole screen. What is under it stays as it was, for when the page closes.</summary>
    private Func<Page>? _page;
    private int _selected;
    private bool _typing;
    private string? _typed;
    private CancellationTokenSource? _pairing;

    /// <summary>Where the remote is, apart from the open settings. Null before anything was chosen.</summary>
    private SetupFocus? _focus;

    /// <summary>The one of several people whose chart is open.</summary>
    private Guid? _viewed;

    /// <summary>The person the remote was on last, and their place, which someone else takes when they go.</summary>
    private Guid? _person;
    private int _place;

    /// <summary>The part of the legend the remote was on last. It is not a place, because parts come and go with the data.</summary>
    private ChartPart? _part;

    private Opened _panel;

    /// <summary>The one person the open settings can rename and disconnect.</summary>
    private Guid? _about;
    private Setting _setting;

    /// <param name="actions">What the screen can have done.</param>
    /// <param name="post">Runs an action on the thread that draws.</param>
    /// <param name="scanFor">How long the code to enter an address on a phone works, if not <see cref="ScanFor"/>.</param>
    public SetupScreen(ISetupActions actions, Action<Action> post, TimeSpan? scanFor = null) =>
        (_actions, _post, _scanFor) = (actions, post, scanFor ?? ScanFor);

    private enum Opened
    {
        Nothing,
        Settings,
        Disconnect,
    }

    /// <summary>The rows of the settings. Like the parts of the legend they come and go.</summary>
    private enum Setting
    {
        Critical,
        Warning,
        Sound,
        Rename,
        Disconnect,
        Add,
        Cancel,
        Confirm,
    }

    /// <summary>What to draw now.</summary>
    public SetupView View
    {
        get
        {
            if (_page?.Invoke() is not { } page)
                return Main();
            _selected = Math.Max(page.First, Math.Min(_selected, page.Rows.Length - 1));
            return new SetupPage(
                page.Title, page.Text, page.LogIn, page.Field is null ? null : _typed ?? page.Field, page.Field is not null && _typing,
                [.. page.Rows.Select(r => new SetupRow(r.Label))], _selected)
            { Scan = page.Scan };
        }
    }

    /// <summary>Handles a key of the remote. False when it leaves the app, whose alerts go on.</summary>
    public bool Press(RemoteKey key)
    {
        if (_page?.Invoke() is { } page)
        {
            PressOnPage(key, page);
            return true;
        }

        if (!_actions.WasRead)
            return key != RemoteKey.Back;
        var shown = Read();
        if (_panel != Opened.Nothing)
        {
            PressOnPanel(key, shown);
            return true;
        }

        return _focus switch
        {
            SetupFocus.Person => PressOnPerson(key, shown),
            SetupFocus.Legend => PressOnLegend(key, shown.Chart!),
            SetupFocus.Button => PressOnButton(key, shown),
            _ => PressOnSettings(key, shown),
        };
    }

    /// <summary>Takes what was typed once the keyboard is closed, and goes on to the button under the field.</summary>
    public void Typed(string text) => (_typed, _typing, _selected) = (text.Trim(), false, 0);

    private SetupMain Main()
    {
        if (!_actions.WasRead)
        {
            (_panel, _focus) = (Opened.Nothing, null);
            return new SetupMain([], SetupFocus.None)
            {
                Start = new SetupStart(
                    "This TV shows no alerts",
                    "It cannot read its connections. It keeps trying. If this stays after a restart of the TV, remove the app and install it again.",
                    null),
            };
        }

        var shown = Read();
        var people = shown.One is { } one ? [one] : shown.People;
        var focus = _panel == Opened.Nothing ? _focus!.Value : SetupFocus.Panel;
        return new SetupMain([.. people.Select(p => new ShownPerson(p.Person, p.Panel))], focus)
        {
            Focused = focus == SetupFocus.Person ? _person : null,
            Chart = focus == SetupFocus.Legend ? shown.Chart! with { Selected = _part } : shown.Chart,
            Panel = _panel == Opened.Nothing ? null : PanelOf(shown),
            Start = shown.People.Count > 0 ? null : new SetupStart(
                "Nocturne", "This TV shows alerts over what is playing. Keep your phone near you: a TV can be off or muted.", "Connect to Nocturne"),
            Notice = _actions.Saved ? null : "This TV could not store its connections. Free up space on it, or connect again after a restart.",
            SoundOff = !_actions.Settings.Sound,
            CanSet = true,
        };
    }

    /// <summary>
    /// Who is there now. People and parts of the chart can go at any time, so this also takes the remote off what is
    /// gone.
    /// </summary>
    private Shown Read()
    {
        var people = _actions.People;
        if (_viewed is { } viewed && people.All(p => p.Person != viewed))
            (_viewed, _focus) = (null, null);
        var one = people.Count == 1 ? people[0] : people.FirstOrDefault(p => p.Person == _viewed);
        // Settings that turn into those of someone else would have the wrong person disconnected.
        if (_about != one?.Person)
            _panel = Opened.Nothing;

        if (one is null && people.Count > 0)
        {
            var at = people.ToList().FindIndex(p => p.Person == _person);
            _place = at >= 0 ? at : Math.Min(_place, people.Count - 1);
            _person = people[_place].Person;
        }

        var chart = one is null ? null : ChartOf(one);
        var isThere = _focus switch
        {
            SetupFocus.Settings => true,
            SetupFocus.Person => one is null && people.Count > 0,
            SetupFocus.Legend => chart is not null && chart.Legend.Any(i => i.Part == _part),
            SetupFocus.Button => people.Count == 0 || chart?.Ask is not null,
            _ => false,
        };
        if (!isThere)
            _focus = people.Count == 0 ? SetupFocus.Button : one is null ? SetupFocus.Person : SetupFocus.Settings;
        return new Shown(people, one, chart);
    }

    private SetupChart ChartOf(FollowedPerson one)
    {
        var shown = _actions.PartsOf(one.Person);
        return new SetupChart(
            one.Person, [.. (one.Panel.Chart?.Parts ?? []).Select(p => new LegendItem(p, TreatmentChart.NameOf(p), shown.Contains(p)))], null)
        { Ask = one.MayChart ? null : AskForCharts };
    }

    private SetupPanel PanelOf(Shown shown)
    {
        var groups = GroupsOf(shown);
        var selected = Math.Max(0, groups.SelectMany(g => g.Rows).ToList().FindIndex(r => r.Setting == _setting));
        SetupGroup[] rows = [.. groups.Select(g => new SetupGroup(g.Heading, [.. g.Rows.Select(r => r.Row)]))];
        if (_panel == Opened.Disconnect)
        {
            return new SetupPanel(
                $"Disconnect {shown.One!.Name}?", "This TV will not show their alerts, and removes what it stored.", rows, selected, null)
            { IsQuestion = true };
        }

        return _viewed is null
            ? new SetupPanel(
                "Settings", "Alerts show over what is playing.", rows, selected,
                shown.People.Count > 1 ? "To rename or disconnect a person, press OK on them first." : "Press Back to close.")
            : new SetupPanel(shown.One!.Name, null, rows, selected, "Press Back to close.");
    }

    private (string? Heading, (Setting Setting, SetupRow Row)[] Rows)[] GroupsOf(Shown shown)
    {
        if (_panel == Opened.Disconnect)
            return [(null, [(Setting.Cancel, new SetupRow("Cancel")), (Setting.Confirm, new SetupRow("Disconnect"))])];

        var settings = _actions.Settings;
        SetupRow From(string label, AlertSeverity from) => new(label) { Kind = RowKind.Choice, On = settings.From == from };
        (string?, (Setting, SetupRow)[]) ofTv = ("Alerts to show",
        [
            (Setting.Critical, From("Critical", AlertSeverity.Critical)), (Setting.Warning, From("Warning and critical", AlertSeverity.Warning)),
        ]);
        (string?, (Setting, SetupRow)[]) sound = (null,
            [(Setting.Sound, new SetupRow("Sound for critical alerts", settings.Sound ? "On" : "Off") { Kind = RowKind.Switch, On = settings.Sound })]);
        // Their name is nowhere else on the screen while they are the only one.
        (string?, (Setting, SetupRow)[]) ofPerson = (null,
        [
            (Setting.Rename, new SetupRow("Change name", _viewed is null ? shown.One?.Name : null) { Kind = RowKind.Open }),
            (Setting.Disconnect, new SetupRow("Disconnect") { Kind = RowKind.Open }),
        ]);
        (string?, (Setting, SetupRow)[]) add = (null, [(Setting.Add, new SetupRow("Add a person") { Kind = RowKind.Open })]);
        // The settings of the TV would read as if they were for that person only.
        if (_viewed is not null)
            return [ofPerson];
        return shown.People.Count switch
        {
            0 => [ofTv, sound],
            1 => [ofTv, sound, ofPerson, add],
            MostPeople => [ofTv, sound],
            _ => [ofTv, sound, add],
        };
    }

    private void PressOnPanel(RemoteKey key, Shown shown)
    {
        var settings = GroupsOf(shown).SelectMany(g => g.Rows).Select(r => r.Setting).ToList();
        var at = Math.Max(0, settings.IndexOf(_setting));
        switch (key)
        {
            case RemoteKey.Up:
                _setting = settings[Math.Max(0, at - 1)];
                break;
            case RemoteKey.Down:
                _setting = settings[Math.Min(settings.Count - 1, at + 1)];
                break;
            case RemoteKey.Right when _panel == Opened.Settings:
                _panel = Opened.Nothing;
                GoRight(shown);
                break;
            case RemoteKey.Back when _panel == Opened.Disconnect:
                Open(Opened.Settings, shown, Setting.Disconnect);
                break;
            case RemoteKey.Back:
                _panel = Opened.Nothing;
                break;
            case RemoteKey.Ok:
                Choose(settings[at], shown);
                break;
        }
    }

    private void Choose(Setting setting, Shown shown)
    {
        var settings = _actions.Settings;
        switch (setting)
        {
            case Setting.Critical:
                _actions.Settings = settings with { From = AlertSeverity.Critical };
                break;
            case Setting.Warning:
                _actions.Settings = settings with { From = AlertSeverity.Warning };
                break;
            case Setting.Sound:
                _actions.Settings = settings with { Sound = !settings.Sound };
                break;
            case Setting.Add:
                Connect();
                break;
            case Setting.Rename:
                Go(() => NamePage(shown.One!));
                break;
            case Setting.Disconnect:
                Open(Opened.Disconnect, shown, Setting.Cancel);
                break;
            case Setting.Cancel:
                Open(Opened.Settings, shown, Setting.Disconnect);
                break;
            case Setting.Confirm:
                _actions.Disconnect(shown.One!.Person);
                (_panel, _viewed, _focus, _place) = (Opened.Nothing, null, null, 0);
                _person = null;
                break;
        }
    }

    private void Open(Opened panel, Shown shown, Setting setting) => (_panel, _about, _setting) = (panel, shown.One?.Person, setting);

    private bool PressOnPerson(RemoteKey key, Shown shown)
    {
        switch (key)
        {
            case RemoteKey.Up:
                _person = shown.People[Math.Max(0, _place - 1)].Person;
                break;
            case RemoteKey.Down:
                _person = shown.People[Math.Min(shown.People.Count - 1, _place + 1)].Person;
                break;
            case RemoteKey.Left:
                _focus = SetupFocus.Settings;
                break;
            case RemoteKey.Ok:
                // Not in the legend, where a second press of OK would hide the glucose.
                (_viewed, _focus, _part) = (_person, SetupFocus.Settings, null);
                break;
        }

        return key != RemoteKey.Back;
    }

    private bool PressOnSettings(RemoteKey key, Shown shown)
    {
        switch (key)
        {
            case RemoteKey.Right:
                GoRight(shown);
                break;
            case RemoteKey.Ok:
                // On what is set already: a second press of OK, as of a key that is held, then changes nothing.
                Open(Opened.Settings, shown,
                    _viewed is not null ? Setting.Rename : _actions.Settings.From == AlertSeverity.Critical ? Setting.Critical : Setting.Warning);
                break;
            case RemoteKey.Back when _viewed is not null:
                (_viewed, _focus) = (null, SetupFocus.Person);
                return true;
        }

        return key != RemoteKey.Back;
    }

    private void GoRight(Shown shown)
    {
        if (shown.People.Count == 0 || shown.Chart?.Ask is not null)
            _focus = SetupFocus.Button;
        else if (shown.One is null)
            _focus = SetupFocus.Person;
        else if (shown.Chart is { Legend.Count: > 0 } chart)
            (_focus, _part) = (SetupFocus.Legend, chart.Legend.Any(i => i.Part == _part) ? _part : chart.Legend[0].Part);
    }

    private bool PressOnButton(RemoteKey key, Shown shown)
    {
        switch (key)
        {
            case RemoteKey.Left:
            case RemoteKey.Back when shown.One is not null:
                _focus = SetupFocus.Settings;
                return true;
            case RemoteKey.Ok when shown.One is { } one:
                AskForChart(one);
                break;
            case RemoteKey.Ok:
                Connect();
                break;
        }

        return key != RemoteKey.Back;
    }

    private bool PressOnLegend(RemoteKey key, SetupChart chart)
    {
        var last = chart.Legend.Count - 1;
        var at = chart.Legend.ToList().FindIndex(i => i.Part == _part);
        switch (key)
        {
            case RemoteKey.Back:
            case RemoteKey.Left when at % LegendColumns == 0:
                _focus = SetupFocus.Settings;
                return true;
            case RemoteKey.Left:
                at--;
                break;
            case RemoteKey.Right when at % LegendColumns < LegendColumns - 1:
                at++;
                break;
            case RemoteKey.Up when at >= LegendColumns:
                at -= LegendColumns;
                break;
            // The last line can be shorter.
            case RemoteKey.Down when at / LegendColumns < last / LegendColumns:
                at += LegendColumns;
                break;
            case RemoteKey.Ok:
                _actions.Switch(chart.Person, chart.Legend[at].Part);
                break;
        }

        _part = chart.Legend[Math.Min(at, last)].Part;
        return true;
    }

    private void PressOnPage(RemoteKey key, Page page)
    {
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
                page.Back();
                break;
        }
    }

    private void Go(Func<Page> page) => (_page, _selected, _typed, _typing) = (page, page().First, null, true);

    /// <summary>Closes the page. What was under it is as it was.</summary>
    private void Close()
    {
        _pairing?.Cancel();
        (_pairing, _page) = (null, null);
    }

    private Page NamePage(FollowedPerson person) =>
        new("Name on this TV", null,
        [
            ("Save", () =>
            {
                if (_typed is { Length: > 0 } name)
                    _actions.Rename(person.Person, name);
                Close();
            }),
        ], Close)
        { Field = person.Name };

    /// <summary>
    /// Begins with a page on a phone, where an address is easier to enter. It can always be entered here too: the phone can
    /// be on another network.
    /// </summary>
    private void Connect()
    {
        var pairing = new CancellationTokenSource();
        if (_actions.OpenPhonePage((entered, mayAcknowledge) => TakeFromPhoneAsync(entered, mayAcknowledge, pairing)) is not { } page)
        {
            Go(() => AddressPage(null, ""));
            return;
        }

        _pairing = pairing;
        pairing.Token.Register(page.Dispose);
        Go(() => new Page("Scan to connect", "Your phone has to be on the same network as this TV.", [("Enter the address here", EnterHere)], Close)
        { Scan = page.Address });
        _ = ExpireAsync(page, pairing);
    }

    /// <summary>
    /// Ends the page on the phone when nobody used it. Someone who leaves the TV with its Home button does not tell the app,
    /// and the code would work for as long as the app runs.
    /// </summary>
    private async Task ExpireAsync(PhonePage phone, CancellationTokenSource stop)
    {
        try
        {
            await Task.Delay(_scanFor, stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        phone.Dispose();
        Show(stop, () =>
        {
            if (_page?.Invoke().Scan != phone.Address)
                return;
            Close();
            Go(() => Message("Not connected", "The QR code expired. Start again to get a new one."));
        });
    }

    private void EnterHere()
    {
        Close();
        Go(() => AddressPage(null, ""));
    }

    private async Task<PhoneAnswer> TakeFromPhoneAsync(string entered, bool mayAcknowledge, CancellationTokenSource stop)
    {
        if (AddressFrom(entered) is not { } address)
            return new PhoneAnswer(NoAddress, null);
        if (await AskScreenAsync(() => _actions.Follows(address), stop).ConfigureAwait(false))
            return new PhoneAnswer(AlreadyConnected, null);

        SitePairing pairing;
        try
        {
            pairing = await _actions.StartPairingAsync(address, mayAcknowledge, stop.Token).ConfigureAwait(false);
        }
        catch (TooManyRequestsException)
        {
            return new PhoneAnswer(TooManyTries, null);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, stop.Token))
        {
            return new PhoneAnswer(CouldNotConnect(address), null);
        }

        _ = Task.Run(() => FinishAsync(pairing, "Approve on your phone", mayAcknowledge, null, stop, () => Message("Not connected", CouldNotConnect(address))));
        return new PhoneAnswer(null, pairing.Code.ToScan);
    }

    /// <summary>Asks something that only the thread that draws may answer.</summary>
    private Task<bool> AskScreenAsync(Func<bool> question, CancellationTokenSource stop)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _post(() =>
        {
            if (_pairing == stop)
                answer.TrySetResult(question());
            else
                answer.TrySetCanceled();
        });
        return answer.Task;
    }

    private Page AddressPage(string? problem, string text) =>
        new("Nocturne address",
            problem ?? "Enter the address you open Nocturne with, for example alex.example.com. If yours starts with http://, enter that too.",
        [
            ("Connect", () =>
            {
                var entered = _typed ?? text;
                if (AddressFrom(entered) is not { } address)
                    Go(() => AddressPage(NoAddress, entered));
                else if (_actions.Follows(address))
                    Go(() => AddressPage(AlreadyConnected, entered));
                else
                    Go(() => AcknowledgePage(address, entered));
            }),
        ], Close)
        { Field = text };

    private Page AcknowledgePage(Uri address, string entered) =>
        new("Acknowledge from this TV?", "Acknowledging stops an alert for everyone. Anyone with the remote could do it.",
        [
            ("No, only hide alerts here", () => Pair(address, entered, mayAcknowledge: false)),
            ("Yes, allow it", () => Pair(address, entered, mayAcknowledge: true)),
        ], () => Go(() => AddressPage(null, entered)));

    private Page Message(string title, string text) =>
        new(title, text, [("OK", Close)], Close);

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
        Go(() => new Page("Connecting", address.Host, [("Cancel", Close)], Close));
        _ = Task.Run(() => PairAsync(address, entered, mayAcknowledge, inPlaceOf, pairing));
    }

    private async Task PairAsync(Uri address, string entered, bool mayAcknowledge, SiteLink? inPlaceOf, CancellationTokenSource stop)
    {
        Page Failed() => inPlaceOf is null
            ? AddressPage(CouldNotConnect(address), entered)
            : Message("Not changed", $"Could not connect to {address.Host}. Try again later.");
        try
        {
            var pairing = await _actions.StartPairingAsync(address, mayAcknowledge, stop.Token).ConfigureAwait(false);
            await FinishAsync(
                pairing, pairing.Code.ToScan is null ? "Log in on your phone or computer" : "Scan to log in", mayAcknowledge, inPlaceOf, stop, Failed).ConfigureAwait(false);
        }
        catch (TooManyRequestsException)
        {
            Show(stop, () => Go(() => Message("Not connected", TooManyTries)));
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, stop.Token))
        {
            Show(stop, () => Go(Failed));
        }
        catch (Exception)
        {
            // Someone left the page.
        }
    }

    /// <summary>
    /// Does something on the screen, unless someone left the page: they do not get it back, nor a link they no longer
    /// wait for.
    /// </summary>
    private void Show(CancellationTokenSource stop, Action action, Action? left = null) => _post(() =>
    {
        if (_pairing == stop)
            action();
        else
            left?.Invoke();
    });

    /// <summary>Shows the code of a pairing, waits for someone to answer it, and follows the site when they approved it.</summary>
    private async Task FinishAsync(
        SitePairing pairing, string title, bool mayAcknowledge, SiteLink? inPlaceOf, CancellationTokenSource stop, Func<Page> failed)
    {
        var code = pairing.Code;
        Show(stop, () => Go(() => new Page(title, null, [], Close) { LogIn = new SetupLogIn(code.ToScan, code.Address, code.Code) }));
        try
        {
            var (outcome, link) = await _actions.WaitForPairingAsync(pairing, stop.Token).ConfigureAwait(false);
            Show(stop, () =>
            {
                // The old link can have ended while the code was up. Then there is none to replace.
                var replaces = link is not null && inPlaceOf is not null && _actions.LinkOf(inPlaceOf.Person) is not null;
                if (link is not null && replaces)
                {
                    _actions.Replace(link with { Person = inPlaceOf!.Person, Name = inPlaceOf.Name });
                    _focus = SetupFocus.Settings;
                }
                else if (link is not null)
                {
                    _actions.Follow(inPlaceOf is null ? link : link with { Name = inPlaceOf.Name });
                    (_panel, _focus, _person) = (Opened.Nothing, SetupFocus.Person, link.Person);
                }

                Go(() => outcome switch
                {
                    PairingOutcome.Connected when replaces => link?.MayChart == false
                        ? Message("Only the glucose", "The person who approved this TV may not see insulin and carbs. Ask someone who can to approve it.")
                        : Message("Connected", "This TV now shows insulin and carbs too."),
                    PairingOutcome.Connected when mayAcknowledge && link?.MayAcknowledge == false => Message(
                        "Connected", $"This TV now shows alerts from {link.Address.Host} over what is playing. It cannot acknowledge them, because the person who approved it may not."),
                    PairingOutcome.Connected => Message("Connected", $"This TV now shows alerts from {link?.Address.Host} over what is playing."),
                    PairingOutcome.Refused => Message("Not connected", "The request was refused."),
                    PairingOutcome.NotAllowed => Message(
                        "Not connected", "The person who approved this TV may not see alerts. Ask someone who can to approve it."),
                    PairingOutcome.NotSupported => Message(
                        "Not connected", "This version of Nocturne cannot send alerts to a TV yet. Update it, then connect again."),
                    _ => Message("Not connected", "The code expired. Start again to get a new one."),
                });
            },
            left: () =>
            {
                if (link is not null)
                    _actions.Abandon(link);
            });
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, stop.Token))
        {
            Show(stop, () => Go(failed));
        }
        catch (Exception)
        {
            // Someone left the page.
        }
    }

    private static string CouldNotConnect(Uri address) => $"Could not connect to {address.Host}. Check the address and try again.";

    /// <summary>The address of a site as someone types it, usually without a scheme.</summary>
    private static Uri? AddressFrom(string text)
    {
        var full = text.Contains("://") ? text : "https://" + text;
        return Uri.TryCreate(full, UriKind.Absolute, out var address)
               && address.Scheme is "https" or "http" && address.Host.Length > 0 && !text.Contains(' ')
            ? new Uri(address.GetLeftPart(UriPartial.Authority))
            : null;
    }

    /// <summary>Who is on the screen.</summary>
    /// <param name="People">Everybody the TV follows.</param>
    /// <param name="One">The one whose chart is open, or the only one.</param>
    /// <param name="Chart">The chart of that one.</param>
    private sealed record Shown(IReadOnlyList<FollowedPerson> People, FollowedPerson? One, SetupChart? Chart);

    private sealed record Page(string Title, string? Text, (string Label, Action Choose)[] Rows, Action Back)
    {
        public SetupLogIn? LogIn { get; init; }
        public string? Scan { get; init; }
        public string? Field { get; init; }
        public int First => Field is null ? 0 : OnField;
    }
}
