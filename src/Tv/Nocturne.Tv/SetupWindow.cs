using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Setup;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nocturne.Tv;

/// <summary>Draws the app's own screen, in its main window.</summary>
internal sealed class SetupWindow
{
    private readonly Window _window;
    private readonly SetupScreen _setup;
    private readonly View _content = Look.Box(0, 0, 1920, 1080, Look.Background);
    private TextField? _field;
    private string _shown = "";
    private bool _open;

    public SetupWindow(Window window, SetupScreen setup)
    {
        (_window, _setup) = (window, setup);
        _window.SetTransparency(true);
        _window.Add(_content);
        _window.KeyEvent += (_, e) =>
        {
            if (_open && Remote.IsPress(e))
                TvApp.Guard("Setup key", () => OnRemote(Remote.KeyOf(e)));
        };
    }

    public bool IsOpen => _open;

    /// <summary>Brings the app's screen to the front.</summary>
    public void Open()
    {
        _open = true;
        _content.Show();
        _window.SetOpaqueState(true);
        _window.SetAcceptFocus(true);
        _window.Raise();
        _window.Activate();
    }

    public void Draw()
    {
        if (!_open)
            return;
        var page = _setup.View;
        var shown = $"{page.Title}\n{page.Text}\n{page.LogIn}\n{page.Field}\n{page.Selected}\n{string.Join("\n", page.Rows)}";
        if (shown == _shown)
            return;
        Rebuild(page);
        _shown = shown;
    }

    /// <summary>
    /// Leaves the screen to what is playing. The window stays, behind everything: an app that hides its
    /// main window is ended.
    /// </summary>
    private void Leave()
    {
        _open = false;
        _content.Hide();
        _window.BackgroundColor = Color.Transparent;
        _window.SetOpaqueState(false);
        _window.SetAcceptFocus(false);
        _window.Lower();
    }

    private void OnRemote(RemoteKey key)
    {
        if (_field is { } field && key == RemoteKey.Ok)
            _setup.Enter(field.Text);
        else if (!_setup.Press(key))
            Leave();
    }

    private void Rebuild(SetupPage page)
    {
        _field = null;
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

        _content.Add(Look.Line(page.Title, 160, 110, 1600, 100, 76, Look.Text, bold: true));
        if (page.Text is { } text)
            _content.Add(Look.Words(text, 160, 230, 1500, 110, 38, Look.Muted));
        var y = 380;
        if (page.Field is { } start)
        {
            var frame = Look.Box(160, y, 1100, 100, Look.Row, 20);
            _field = new TextField
            {
                Position2D = new Position2D(32, 0),
                Size2D = new Size2D(1036, 100),
                Text = start,
                PixelSize = 44,
                TextColor = Look.Text,
                PrimaryCursorColor = new Vector4(1, 1, 1, 1),
                VerticalAlignment = VerticalAlignment.Center,
                MaxLength = 200,
                Focusable = true,
            };
            frame.Add(_field);
            _content.Add(frame);
            _content.Add(Look.Words("Press OK when you are done, or Back to cancel.", 160, y + 130, 1500, 60, 32, Look.Muted));
            FocusManager.Instance.SetCurrentFocusView(_field);
        }

        for (var i = 0; i < page.Rows.Count; i++, y += 104)
            _content.Add(Row(page.Rows[i], y, i == page.Selected));
    }

    private void AddLogIn(string title, SetupLogIn logIn)
    {
        void Centered(string text, int y, int height, int pixels, Color color, bool bold = false) =>
            _content.Add(Look.Line(text, 80, y, 1760, height, pixels, color, bold, centered: true));

        Centered(title, 50, 90, 64, Look.Text, bold: true);
        if (logIn.Scan is { } scan)
            _content.Add(Square(scan, 170));
        var y = logIn.Scan is null ? 300 : 690;
        Centered(logIn.Scan is null ? "Visit" : "Or visit", y, 50, 34, Look.Text);
        // A long address gets smaller letters: one that is cut off is of no use.
        Centered(logIn.Address, y + 54, 60, Math.Max(20, Math.Min(44, 2800 / Math.Max(1, logIn.Address.Length))), Look.Text, bold: true);
        Centered("and enter code", y + 120, 50, 34, Look.Text);
        Centered(logIn.Code, y + 174, 120, 96, Look.Text, bold: true);
        Centered("Press Back to cancel.", 1000, 44, 28, Look.Muted);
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

    private static View Row(SetupRow row, int y, bool selected)
    {
        var view = Look.Box(160, y, 1100, 88, selected ? Look.Selected : Look.Row, 20);
        var color = selected ? Look.OnSelected : Look.Text;
        view.Add(Look.Line(row.Label, 32, 0, row.Value is null ? 1036 : 470, 88, 38, color, selected));
        if (row.Value is { } value)
        {
            var label = Look.Line(value, 510, 0, 558, 88, 34, selected ? Look.OnSelected : Look.Muted);
            label.HorizontalAlignment = HorizontalAlignment.End;
            view.Add(label);
        }

        return view;
    }
}
