using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Drawing;
using Nocturne.Tv.Core.Setup;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;
using Theme = Nocturne.Tv.Core.Drawing.Theme;

namespace Nocturne.Tv;

/// <summary>Draws the app's own screen, in its main window.</summary>
internal sealed class SetupWindow
{
    private readonly Window _window;
    private readonly SetupScreen _setup;
    private readonly View _content = Look.Box(0, 0, 1920, 1080, Look.Of(Theme.Nocturne.Page));
    private readonly MainView _main = new();
    private TextField? _field;
    private bool _keyboardWasOpen;
    private string? _shown;
    private Theme _theme = Theme.Nocturne;
    private bool _open;

    /// <param name="window">The main window of the app.</param>
    /// <param name="setup">What it shows.</param>
    /// <param name="onPress">Called with each key it takes, before that does something.</param>
    public SetupWindow(Window window, SetupScreen setup, Action<RemoteKey> onPress)
    {
        (_window, _setup) = (window, setup);
        _window.SetTransparency(true);
        _window.Add(_content);
        _window.Add(_main.View);
        _window.KeyEvent += (_, e) =>
        {
            if (!_open || !Remote.IsPress(e.Key))
                return;
            TvApp.Guard("Spoken key", () => onPress(Remote.KeyOf(e.Key)));
            TvApp.Guard("Setup key", () => OnRemote(Remote.KeyOf(e.Key)));
        };
    }

    public bool IsOpen => _open;

    /// <summary>What was drawn last, or null while the screen is closed.</summary>
    public SetupView? View { get; private set; }

    /// <summary>Whose full chart is on the screen.</summary>
    public Guid? Charted { get; private set; }

    /// <summary>Brings the app's screen to the front.</summary>
    public void Open()
    {
        _open = true;
        _content.Show();
        _main.View.Show();
        _window.SetOpaqueState(true);
        _window.SetAcceptFocus(true);
        _window.Raise();
        _window.Activate();
    }

    public void Draw(DateTimeOffset now, Theme theme)
    {
        if (!_open)
            return;
        var view = View = _setup.View;
        Charted = (view as SetupMain)?.Chart?.Person;
        if (view is SetupMain main)
        {
            _content.BackgroundColor = Look.Of(theme.Page);
            if (_shown is not null)
            {
                (_field, _shown) = (null, null);
                Look.Empty(_content);
            }

            _main.Draw(main, now, theme);
            _main.View.Show();
            return;
        }

        var page = (SetupPage)view;
        var shown = $"{page.Title}\n{page.Text}\n{page.LogIn}\n{page.Scan}\n{page.Field}\n{page.Typing}\n{page.Selected}\n{string.Join("\n", page.Rows)}";
        // Drawing the page again would lose what someone is typing.
        if (shown == _shown && (theme == _theme || _field is not null))
            return;
        _theme = theme;
        _content.BackgroundColor = Look.Of(theme.Page);
        Rebuild(page);
        _main.View.Hide();
        _main.Rest();
        _shown = shown;
    }

    /// <summary>
    /// Goes on to the button when someone closes the keyboard. The field still has the remote then, and the TV can
    /// take OK for the keyboard without telling the app.
    /// </summary>
    public void WatchKeyboard()
    {
        if (_field is not { } field)
            return;
        var state = field.GetInputMethodContext().GetInputPanelState();
        if (state == InputMethodContext.State.Show)
            _keyboardWasOpen = true;
        else if (state == InputMethodContext.State.Hide && _keyboardWasOpen)
            StopTyping(field);
    }

    private void StopTyping(TextField field)
    {
        _field = null;
        _setup.Typed(field.Text);
        field.GetInputMethodContext().HideInputPanel();
        FocusManager.Instance.ClearFocus();
    }

    /// <summary>
    /// Leaves the screen to what is playing. The window stays, behind everything: an app that hides its
    /// main window is ended.
    /// </summary>
    private void Leave()
    {
        (_open, View) = (false, null);
        _content.Hide();
        _main.View.Hide();
        _main.Rest();
        _window.BackgroundColor = Color.Transparent;
        _window.SetOpaqueState(false);
        _window.SetAcceptFocus(false);
        _window.Lower();
    }

    private void OnRemote(RemoteKey key)
    {
        if (_field is { } field && key is RemoteKey.Ok or RemoteKey.Down)
            StopTyping(field);
        else if (!_setup.Press(key))
            Leave();
    }

    private void Rebuild(SetupPage page)
    {
        (_field, _keyboardWasOpen) = (null, false);
        Look.Empty(_content);

        if (page.LogIn is { } logIn)
        {
            AddLogIn(page.Title, logIn);
            return;
        }

        if (page.Scan is { } scan)
        {
            AddScan(page, scan);
            return;
        }

        _content.Add(Look.Line(page.Title, 160, 110, 1600, 100, 76, Look.Of(_theme.Text), Weight.Bold));
        if (page.Text is { } text)
            _content.Add(Look.Words(text, 160, 230, 1500, 140, 38, Look.Of(_theme.Muted)));
        var y = 380;
        if (page.Field is { } start)
        {
            var onField = page.Selected == SetupScreen.OnField && !page.Typing;
            var frame = Look.Box(160, y, 1100, 100, onField ? Look.Of(_theme.Selected) : Look.Of(_theme.Row), 20);
            if (page.Typing)
                frame.Add(_field = Field(start));
            else
                frame.Add(Look.Line(start, 32, 0, 1036, 100, 44, onField ? Look.Of(_theme.OnSelected) : Look.Of(_theme.Text)));
            _content.Add(frame);
            if (_field is not null)
                FocusManager.Instance.SetCurrentFocusView(_field);
            y += 124;
        }

        for (var i = 0; i < page.Rows.Count; i++, y += 104)
            _content.Add(Row(page.Rows[i], 160, y, 1100, 88, 38, i == page.Selected));
    }

    private TextField Field(string text)
    {
        var field = new TextField
        {
            Position2D = new Position2D(32, 0),
            Size2D = new Size2D(1036, 100),
            Text = text,
            FontFamily = Look.Font,
            PixelSize = 44,
            TextColor = Look.Of(_theme.Text),
            PrimaryCursorColor = new Vector4(1, 1, 1, 1),
            VerticalAlignment = VerticalAlignment.Center,
            MaxLength = 200,
            Focusable = true,
        };
        // The field would keep these for itself, and the window would not get them.
        field.KeyEvent += (_, e) =>
        {
            if (!Remote.IsPress(e.Key) || Remote.KeyOf(e.Key) is not (RemoteKey.Ok or RemoteKey.Down))
                return false;
            TvApp.Guard("Field key", () => OnRemote(Remote.KeyOf(e.Key)));
            return true;
        };
        return field;
    }

    private void Centered(string text, int y, int height, int pixels, Color color, Weight weight = Weight.Regular) =>
        _content.Add(Look.Line(text, 80, y, 1760, height, pixels, color, weight, centered: true));

    /// <summary>The page to enter the address on a phone, with the way to enter it here under it.</summary>
    private void AddScan(SetupPage page, string scan)
    {
        Centered(page.Title, 50, 90, 64, Look.Of(_theme.Text), Weight.Bold);
        _content.Add(Square(scan, 170));
        Centered("Then enter your Nocturne address on your phone.", 690, 60, 40, Look.Of(_theme.Text), Weight.SemiBold);
        Centered(page.Text ?? "", 754, 50, 32, Look.Of(_theme.Muted));
        for (var i = 0; i < page.Rows.Count; i++)
            _content.Add(Row(page.Rows[i], 660, 850 + (i * 104), 600, 88, 34, i == page.Selected, centered: true));
        Centered("Press Back to cancel.", 1000, 44, 28, Look.Of(_theme.Muted));
    }

    private void AddLogIn(string title, SetupLogIn logIn)
    {
        Centered(title, 50, 90, 64, Look.Of(_theme.Text), Weight.Bold);
        if (logIn.Scan is { } scan)
            _content.Add(Square(scan, 170));
        var y = logIn.Scan is null ? 300 : 690;
        Centered(logIn.Scan is null ? "Visit" : "Or visit", y, 50, 34, Look.Of(_theme.Text));
        // A long address gets smaller letters: one that is cut off is of no use.
        Centered(logIn.Address, y + 54, 60, Math.Max(20, Math.Min(44, 2800 / Math.Max(1, logIn.Address.Length))), Look.Of(_theme.Text), Weight.Bold);
        Centered("and enter code", y + 120, 50, 34, Look.Of(_theme.Text));
        Centered(logIn.Code, y + 174, 120, 96, Look.Of(_theme.Text), Weight.Bold);
        Centered("Press Back to cancel.", 1000, 44, 28, Look.Of(_theme.Muted));
    }

    /// <summary>The QR code, in the middle. Its squares are whole pixels, so that their edges stay sharp.</summary>
    private static View Square(string text, int top)
    {
        var code = QrCode.Of(text);
        var square = 500 / code.Side;
        var side = code.Side * square;
        var view = Look.Box((1920 - side) / 2, top, side, side, Color.White, 16);
        foreach (var (x, y, width) in code.Bars)
            view.Add(Look.Box(x * square, y * square, width * square, square, Color.Black));
        return view;
    }

    private View Row(SetupRow row, int x, int y, int width, int height, int pixels, bool selected, bool centered = false)
    {
        const int Edge = 28;
        var view = Look.Box(x, y, width, height, selected ? Look.Of(_theme.Selected) : Look.Of(_theme.Row), 16);
        view.Add(Look.Line(
            row.Label, Edge, 0, width - (2 * Edge), height, pixels, selected ? Look.Of(_theme.OnSelected) : Look.Of(_theme.Text),
            selected ? Weight.Bold : Weight.SemiBold, centered));
        return view;
    }
}
