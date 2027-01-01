using System.Globalization;
using Nocturne.Tv.Core.Alerts;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nocturne.Tv;

/// <summary>
/// Draws the cards and pills over what is playing, in a window that takes the remote only while a card
/// needs it.
/// </summary>
/// <remarks>
/// The window is made once, then hidden and shown. Of windows made for each card, up to half never appeared.
/// The way the window is made follows Tizen Notifier (MIT), see <c>res/THIRD-PARTY.md</c>.
/// </remarks>
internal sealed class AlertOverlay
{
    /// <summary>
    /// How long a card has to be up before it counts as shown. The display confirms no frame: the callback for
    /// that is never called on Tizen 6.5.
    /// </summary>
    private static readonly TimeSpan DrawnAfter = TimeSpan.FromSeconds(1);

    /// <summary>How long after a drawing that failed in part it is tried again.</summary>
    private static readonly TimeSpan DrawAgainAfter = TimeSpan.FromSeconds(2);

    private const int Width = 760;
    private const int Height = 1000;
    private const int Edge = 40;
    private const int Gap = 20;
    private const int PillHeight = 72;
    private const int SmallCardHeight = 132;
    private const int SmallCardWidth = 600;

    private readonly Window _window;
    private readonly View _content = Look.Box(0, 0, Width, Height, Color.Transparent);
    private readonly Action<AlertKey> _onDrawn;
    private readonly List<(AlertKey Alert, DateTimeOffset At)> _drawing = [];
    private readonly HashSet<AlertKey> _placed = [];
    private bool _visible;
    private string _shown = "";
    private DateTimeOffset? _drawAgainAt;
    private bool _holdsRemote;

    /// <param name="onPress">Takes the keys of the remote while a card holds it.</param>
    /// <param name="onRelease">Takes the keys that were let go.</param>
    /// <param name="onDrawn">Called with an alert once its card has been up for <see cref="DrawnAfter"/>.</param>
    public AlertOverlay(Action<RemoteKey> onPress, Action<RemoteKey> onRelease, Action<AlertKey> onDrawn)
    {
        _onDrawn = onDrawn;
        _window = new Window("nocturne-alerts", new Rectangle(1920 - Width - Edge, Edge, Width, Height), true)
        {
            Type = WindowType.Notification,
            BackgroundColor = Color.Transparent,
        };
        _window.SetTransparency(true);
        _window.SetOpaqueState(false);
        _window.SetAcceptFocus(false);
        _window.SetNotificationLevel(NotificationLevel.High);
        _window.Add(_content);
        _window.KeyEvent += (_, e) =>
        {
            var take = Remote.IsPress(e.Key) ? onPress : onRelease;
            TvApp.Guard("Alert key", () => take(Remote.KeyOf(e.Key)));
        };
        _window.VisibilityChanged += (_, e) => _visible = e.Visibility;
        _window.Hide();
    }

    /// <summary>Brings the window in line with <paramref name="view"/>.</summary>
    public void Draw(ScreenView view, DateTimeOffset now)
    {
        // The remote goes back at once, also when the drawing below fails.
        if (_holdsRemote && !view.HoldsRemote)
            HoldRemote(false);

        var shown = string.Join("\n", view.Cards.Select(c => $"{c} {Started(c.Alert)}").Concat(view.Pills.Select(p => p.ToString())));
        shown += string.Join("\n", view.Ended.Select(name => $"\nEnded {name}"));
        if (shown != _shown || now >= _drawAgainAt)
        {
            // Not at the next tick: a card that can never be drawn would make the others flicker.
            _drawAgainAt = now + DrawAgainAfter;
            _shown = shown;
            if (Rebuild(view))
                _drawAgainAt = null;
        }

        _drawing.RemoveAll(d => !_placed.Contains(d.Alert));
        foreach (var alert in _placed.Where(a => _drawing.All(d => d.Alert != a)))
            _drawing.Add((alert, now));
        if (_visible)
        {
            foreach (var (alert, _) in _drawing.Where(d => now - d.At >= DrawnAfter))
                _onDrawn(alert);
        }

        // Nor may a card that could not be drawn take it: nobody would know why the remote does nothing.
        var holds = view.Cards.Any(c => c.Selected is not null && _placed.Contains(c.Alert.Key));
        if (_holdsRemote != holds)
            HoldRemote(holds);
    }

    private void HoldRemote(bool hold)
    {
        _window.SetAcceptFocus(hold);
        if (hold)
            _window.Raise();
        _holdsRemote = hold;
    }

    /// <summary>Draws everything new. False when a part of it could not be drawn, and the rest was.</summary>
    private bool Rebuild(ScreenView view)
    {
        while (_content.ChildCount > 0)
        {
            var old = _content.GetChildAt(0);
            _content.Remove(old);
            old.Dispose();
        }

        _placed.Clear();
        var whole = true;
        var y = 0;
        var crowded = view.Cards.Sum(c => HeightOf(c, c.Large) + Gap) - Gap > Height;
        foreach (var card in view.Cards)
        {
            var large = card.Large && (!crowded || card.Selected is not null);
            // A card below the edge of the screen was not shown, and must not be reported so.
            if (y + HeightOf(card, large) > Height)
                break;
            whole &= TvApp.Guard("Card", () =>
            {
                y = Place(large ? LargeCard(card) : SmallCard(card), y);
                _placed.Add(card.Alert.Key);
            });
        }

        foreach (var pill in view.Pills)
        {
            if (y + PillHeight > Height)
                break;
            whole &= TvApp.Guard("Pill", () => y = Place(Pill(pill), y));
        }

        foreach (var name in view.Ended)
        {
            if (y + SmallCardHeight > Height)
                break;
            whole &= TvApp.Guard("Notice", () => y = Place(
                SmallCard($"No more alerts for {name}", "Open the Nocturne app to reconnect", Look.Warning, Look.Muted), y));
        }

        if (y == 0)
            _window.Hide();
        else
            _window.Show();
        return whole;
    }

    private int Place(View view, int y)
    {
        view.Position2D = new Position2D(Width - view.Size2D.Width, y);
        _content.Add(view);
        return y + view.Size2D.Height + Gap;
    }

    private static int HeightOf(AlertCard card, bool large) => !large ? SmallCardHeight : card.PersonName is null ? 290 : 350;

    private static View LargeCard(AlertCard card)
    {
        var view = Look.Box(0, 0, Width, HeightOf(card, large: true), Look.Card, 24);
        var y = 28;
        view.Add(Look.Box(0, 24, 10, view.Size2D.Height - 48, ColorOf(card.Alert)));
        if (card.PersonName is { } name)
        {
            view.Add(Look.Line(name, 44, y, Width - 80, 72, 60, Look.Text, Weight.Bold));
            y += 76;
        }

        view.Add(Look.Line(card.Alert.RuleName, 44, y, Width - 80, 64, card.PersonName is null ? 52 : 42, Look.Text, card.PersonName is null ? Weight.Bold : Weight.Regular));
        y += 68;
        view.Add(Look.Line(Detail(card), 44, y, Width - 80, 44, 30, card.AcknowledgeFailed || card.Stale ? Look.Warning : Look.Muted));

        if (card.Selected is { } selected)
        {
            var row = view.Size2D.Height - 96;
            view.Add(Button("Hide", 44, row, 200, selected == CardChoice.Hide));
            if (card.Alert.CanAcknowledge)
                view.Add(Button("Acknowledge", 264, row, 300, selected == CardChoice.Acknowledge));
        }

        return view;
    }

    private static View SmallCard(AlertCard card) => SmallCard(
        Heading(card.PersonName, card.Alert), Detail(card), ColorOf(card.Alert), card.Stale ? Look.Warning : Look.Muted);

    private static View SmallCard(string heading, string detail, Color color, Color detailColor)
    {
        var view = Look.Box(0, 0, SmallCardWidth, SmallCardHeight, Look.Card, 20);
        view.Add(Look.Box(0, 20, 8, 92, color));
        view.Add(Look.Line(heading, 36, 16, SmallCardWidth - 60, 56, 40, Look.Text, Weight.Bold));
        view.Add(Look.Line(detail, 36, 72, SmallCardWidth - 60, 40, 28, detailColor));
        return view;
    }

    private static View Pill(AlertPill pill)
    {
        var view = Look.Box(0, 0, 460, PillHeight, Look.Card, 36);
        view.Add(Look.Box(28, 26, 20, 20, pill.Stale ? Look.Muted : ColorOf(pill.Alert), 10));
        view.Add(Look.Line(Heading(pill.PersonName, pill.Alert), 68, 10, 364, 52, 32, pill.Stale ? Look.Muted : Look.Text, Weight.Bold));
        return view;
    }

    private static View Button(string text, int x, int y, int width, bool selected)
    {
        var button = Look.Box(x, y, width, 68, selected ? Look.Selected : Look.Row, 34);
        button.Add(Look.Line(text, 0, 0, width, 68, 32, selected ? Look.OnSelected : Look.Text, selected ? Weight.Bold : Weight.Regular, centered: true));
        return button;
    }

    private static string Heading(string? person, TvAlert alert) =>
        person is null ? alert.RuleName : $"{person}: {alert.RuleName}";

    private static string Detail(AlertCard card)
    {
        if (card.AcknowledgeFailed)
            return "Could not acknowledge. The alert is still active.";
        return card.Stale ? "No contact with Nocturne. This can be out of date." : Started(card.Alert);
    }

    private static string Started(TvAlert alert)
    {
        // The time of the site, so not the clock the screen runs on.
        var minutes = (int)(DateTimeOffset.UtcNow - alert.StartedAt).TotalMinutes;
        return minutes switch
        {
            < 1 => "Started just now",
            < 60 => $"Started {minutes.ToString(CultureInfo.InvariantCulture)} min ago",
            _ => $"Started {(minutes / 60).ToString(CultureInfo.InvariantCulture)} h ago",
        };
    }

    private static Color ColorOf(TvAlert alert) => alert.Severity switch
    {
        AlertSeverity.Critical => Look.Critical,
        AlertSeverity.Warning => Look.Warning,
        _ => Look.Info,
    };
}
