using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Charts;

namespace Nocturne.Tv.Core.Setup;

/// <summary>What the app's own screen shows: a page over the whole of it, or the glucose with the settings beside it.</summary>
public abstract record SetupView;

/// <summary>What a row does, which the TV shows with a mark on it.</summary>
public enum RowKind
{
    Plain,

    /// <summary>One of several, of which one is chosen.</summary>
    Choice,
    Switch,

    /// <summary>It goes on to something else.</summary>
    Open,
}

/// <summary>A line the remote can select.</summary>
/// <param name="Label">What it is.</param>
/// <param name="Value">What it is set to, if it says so in words.</param>
public sealed record SetupRow(string Label, string? Value = null)
{
    public RowKind Kind { get; init; }

    /// <summary>Whether a choice is chosen, or a switch is on.</summary>
    public bool On { get; init; }
}

/// <summary>A page over the whole screen.</summary>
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
public sealed record SetupPage(
    string Title, string? Text, SetupLogIn? LogIn, string? Field, bool Typing, IReadOnlyList<SetupRow> Rows, int Selected) : SetupView
{
    /// <summary>What a phone opens to enter the address there, on the page that begins with that.</summary>
    public string? Scan { get; init; }
}

/// <summary>The ways to approve this TV.</summary>
/// <param name="Scan">What a phone opens when it scans the page, or null when that does not fit in a QR code.</param>
/// <param name="Address">The page to open without scanning.</param>
/// <param name="Code">What to enter there.</param>
public sealed record SetupLogIn(string? Scan, string Address, string Code);

/// <summary>Where the remote is on <see cref="SetupMain"/>.</summary>
public enum SetupFocus
{
    /// <summary>Nowhere, as there is nothing to choose.</summary>
    None,
    Person,

    /// <summary>The button that opens the settings.</summary>
    Settings,

    /// <summary>A row of the open settings.</summary>
    Panel,
    Legend,

    /// <summary>The button to connect, or to ask for insulin and carbs.</summary>
    Button,
}

/// <summary>The glucose of everybody the TV follows, or the chart of one of them.</summary>
/// <param name="People">Whose glucose to show.</param>
/// <param name="Focus">Where the remote is.</param>
public sealed record SetupMain(IReadOnlyList<ShownPerson> People, SetupFocus Focus) : SetupView
{
    /// <summary>The person the remote is on, or null when it is elsewhere.</summary>
    public Guid? Focused { get; init; }

    /// <summary>The full chart, when one person is shown.</summary>
    public SetupChart? Chart { get; init; }

    /// <summary>The settings, while they are open.</summary>
    public SetupPanel? Panel { get; init; }

    /// <summary>What to show in place of the glucose when there is nobody.</summary>
    public SetupStart? Start { get; init; }

    /// <summary>Something that is wrong with the TV.</summary>
    public string? Notice { get; init; }

    /// <summary>Whether critical alerts make no sound here, which the closed settings would not tell.</summary>
    public bool SoundOff { get; init; }

    /// <summary>Whether the settings can be opened.</summary>
    public bool CanSet { get; init; }
}

/// <summary>Someone on the screen.</summary>
public sealed record ShownPerson(Guid Person, GlucosePanel Panel);

/// <summary>The screen of a TV that shows nobody.</summary>
/// <param name="Title">Its heading.</param>
/// <param name="Text">What to know or do.</param>
/// <param name="Button">The button under it, if there is something to do here.</param>
public sealed record SetupStart(string Title, string Text, string? Button);

/// <summary>The open settings.</summary>
/// <param name="Title">Their heading.</param>
/// <param name="Text">An explanation under it.</param>
/// <param name="Groups">The rows.</param>
/// <param name="Selected">The row the remote is on, counted over all groups.</param>
/// <param name="Hint">What the remote can do besides.</param>
public sealed record SetupPanel(string Title, string? Text, IReadOnlyList<SetupGroup> Groups, int Selected, string? Hint)
{
    /// <summary>Whether it asks something, with a title that can need two lines.</summary>
    public bool IsQuestion { get; init; }
}

/// <summary>Rows that belong together.</summary>
public sealed record SetupGroup(string? Heading, IReadOnlyList<SetupRow> Rows);

/// <summary>The full chart of a person and its legend.</summary>
/// <param name="Person">Whose it is. It is asked for also when <paramref name="Legend"/> is still empty.</param>
/// <param name="Legend">The parts of the chart, in lines of <see cref="SetupScreen.LegendColumns"/>.</param>
/// <param name="Selected">The part the remote is on, or null when it is elsewhere.</param>
public sealed record SetupChart(Guid Person, IReadOnlyList<LegendItem> Legend, ChartPart? Selected)
{
    /// <summary>The button that asks the site for insulin and carbs, when it does not let the TV show them.</summary>
    public string? Ask { get; init; }
}

/// <summary>A part of the chart in the legend.</summary>
/// <param name="Part">The part.</param>
/// <param name="Name">What it is called.</param>
/// <param name="Shown">Whether the chart shows it.</param>
public sealed record LegendItem(ChartPart Part, string Name, bool Shown);
