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
    private readonly GlucoseView _glucose = new();
    private TextField? _field;
    private bool _keyboardWasOpen;
    private string _shown = "";
    private Theme _theme = Theme.Nocturne;
    private bool _open;

    public SetupWindow(Window window, SetupScreen setup)
    {
        (_window, _setup) = (window, setup);
        _window.SetTransparency(true);
        _window.Add(_content);
        _window.Add(_glucose.View);
        _window.KeyEvent += (_, e) =>
        {
            if (_open && Remote.IsPress(e.Key))
                TvApp.Guard("Setup key", () => OnRemote(Remote.KeyOf(e.Key)));
        };
    }

    public bool IsOpen => _open;

    /// <summary>Whose full chart is on the screen.</summary>
    public Guid? Charted { get; private set; }

    /// <summary>Brings the app's screen to the front.</summary>
    public void Open()
    {
        _open = true;
        _content.Show();
        _glucose.View.Show();
        _window.SetOpaqueState(true);
        _window.SetAcceptFocus(true);
        _window.Raise();
        _window.Activate();
    }

    public void Draw(DateTimeOffset now, Theme theme)
    {
        if (!_open)
            return;
        var page = _setup.View;
        Charted = page.Chart?.Person;
        _glucose.Draw(page.Panels, page.Chart, now, theme);
        var shown = $"{page.Panels.Count > 0}\n{page.Title}\n{page.Text}\n{page.LogIn}\n{page.Field}\n{page.Typing}\n{page.Selected}\n{HintFor(page.Chart)}\n{string.Join("\n", page.Rows)}";
        // Drawing the page again would lose what someone is typing.
        if (shown == _shown && (theme == _theme || _field is not null))
            return;
        _theme = theme;
        _content.BackgroundColor = Look.Of(theme.Page);
        Rebuild(page);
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

    private static string? HintFor(SetupChart? chart) =>
        chart is not { Legend.Count: > 0 } ? null
        : chart.Selected is null ? "Press Right to choose what the graph shows."
        : "Press OK to show or hide it. Press Back to return here.";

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
        _open = false;
        _content.Hide();
        _glucose.View.Hide();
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
        while (_content.ChildCount > 0)
        {
            var old = _content.GetChildAt(0);
            _content.Remove(old);
            old.Dispose();
        }

        if (page.LogIn is { } logIn)
        {
            AddLogIn(page.Title, logIn);
            return;
        }

        if (page.Panels.Count > 0)
        {
            AddSide(page);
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

    /// <summary>The page as a column beside the glucose, as the web app has its navigation.</summary>
    private void AddSide(SetupPage page)
    {
        const int Edge = 36;
        const int Width = GlucoseView.Left - (2 * Edge);
        _content.Add(Look.Box(0, 0, GlucoseView.Left, 1080, Look.Of(_theme.Side)));
        _content.Add(new ImageView(Tizen.Applications.Application.Current.DirectoryInfo.SharedResource + "nocturne-tv.png")
        {
            Position2D = new Position2D(Edge, 40),
            Size2D = new Size2D(80, 80),
            CornerRadius = 20,
        });
        _content.Add(Look.Line(page.Title, Edge + 100, 40, Width - 100, 80, 48, Look.Of(_theme.Text), Weight.Bold));
        if (page.Text is { } text)
            _content.Add(Look.Words(text, Edge, 152, Width, 120, 30, Look.Of(_theme.Muted)));
        for (var i = 0; i < page.Rows.Count; i++)
            _content.Add(Row(page.Rows[i], Edge, 288 + (i * 92), Width, 80, 32, i == page.Selected && page.Chart?.Selected is null));
        if (HintFor(page.Chart) is { } hint)
            _content.Add(Look.Words(hint, Edge, 968, Width, 90, 28, Look.Of(_theme.Muted)));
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

    private void AddLogIn(string title, SetupLogIn logIn)
    {
        void Centered(string text, int y, int height, int pixels, Color color, Weight weight = Weight.Regular) =>
            _content.Add(Look.Line(text, 80, y, 1760, height, pixels, color, weight, centered: true));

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

    private View Row(SetupRow row, int x, int y, int width, int height, int pixels, bool selected)
    {
        const int Edge = 28;
        var view = Look.Box(x, y, width, height, selected ? Look.Of(_theme.Selected) : Look.Of(_theme.Row), 16);
        var forLabel = width - (2 * Edge);
        if (row.Value is { } value)
        {
            var label = Look.Line(value, Edge, 0, forLabel, height, pixels - 4, selected ? Look.Of(_theme.OnSelected) : Look.Of(_theme.Muted));
            label.HorizontalAlignment = HorizontalAlignment.End;
            view.Add(label);
            // The value gets what it needs, and the label the rest.
            forLabel -= label.NaturalSize2D.Width + 16;
        }

        view.Add(Look.Line(row.Label, Edge, 0, forLabel, height, pixels, selected ? Look.Of(_theme.OnSelected) : Look.Of(_theme.Text), selected ? Weight.Bold : Weight.SemiBold));
        return view;
    }
}
