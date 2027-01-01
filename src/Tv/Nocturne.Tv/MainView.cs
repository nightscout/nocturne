using Nocturne.Tv.Core.Drawing;
using Nocturne.Tv.Core.Setup;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;
using Theme = Nocturne.Tv.Core.Drawing.Theme;

namespace Nocturne.Tv;

/// <summary>
/// The glucose, with a narrow column beside it. Its one button opens the settings over the oldest hours, so that every
/// glucose stays in sight and no graph is drawn again.
/// </summary>
internal sealed class MainView
{
    private const int ColumnWidth = 144;
    private const int PanelWidth = 640;
    private const int Edge = 36;
    private const int GroupWidth = PanelWidth - (2 * Edge);
    private const int RowHeight = 80;
    private const int StartLeft = 720;

    private readonly Layer _start = new();
    private readonly GlucoseView _glucose = new();
    private readonly Layer _notice = new();
    private readonly Layer _column = new();
    private readonly Layer _panel = new();

    public View View { get; } = Look.Screen();

    public MainView()
    {
        View.Add(_start.View);
        View.Add(_glucose.View);
        View.Add(_notice.View);
        View.Add(_column.View);
        View.Add(_panel.View);
    }

    public void Draw(SetupMain main, DateTimeOffset now, Theme theme)
    {
        var isOpen = main.Panel is not null;
        _start.Draw((main.Start, main.Focus, theme), () => AddStart(main, theme));
        _glucose.Draw(main, main.Notice is null ? GlucoseRows.Top : 112, now, theme);
        _notice.Draw((main.Notice, theme), () => AddNotice(main.Notice, theme));
        _column.Draw((main.CanSet, main.Focus == SetupFocus.Settings, main.SoundOff && !isOpen, theme), () => AddColumn(main, theme));
        var rows = main.Panel?.Groups.Select(g => $"{g.Heading}\n{string.Join("\n", g.Rows)}");
        _panel.Draw(
            (main.Panel?.Title, main.Panel?.Selected, rows is null ? null : string.Join("\n", rows), main.Panel?.Hint, theme), () => AddPanel(main.Panel, theme));
    }

    /// <summary>Ends what moves, for when nobody sees it.</summary>
    public void Rest() => _glucose.Rest();

    private void AddStart(SetupMain main, Theme theme)
    {
        if (main.Start is not { } start)
            return;
        var view = _start.View;
        view.Add(Look.Logo(StartLeft - 352, 324, 256, 56));
        view.Add(Look.Line(start.Title, StartLeft, 300, 1100, 100, 76, Look.Of(theme.Text), Weight.Bold));
        view.Add(Look.Words(start.Text, StartLeft, 420, 1060, 160, 38, Look.Of(theme.Muted)));
        if (start.Button is { } button)
            view.Add(Look.Button(button, StartLeft, 600, 760, 96, 38, main.Focus == SetupFocus.Button, theme, _start.Pictures));
        if (main.Panel is null)
            view.Add(Look.Line("Press Back to return to what was playing.", StartLeft, 1000, 1100, 44, 28, Look.Of(theme.Muted)));
    }

    private void AddNotice(string? notice, Theme theme)
    {
        if (notice is null)
            return;
        var box = Look.Box(GlucoseView.Left, 24, GlucoseView.Right - GlucoseView.Left, 64, Look.Of(theme.Row), 16);
        box.Add(Look.Image(IconPictures.Draw(Icon.Warning, 36, theme.Text, theme.Row), 24, 14, _notice.Pictures));
        box.Add(Look.Line(notice, 80, 0, 1624, 64, 30, Look.Of(theme.Text), Weight.SemiBold));
        _notice.View.Add(box);
    }

    private void AddColumn(SetupMain main, Theme theme)
    {
        var view = _column.View;
        view.Add(Look.Box(0, 0, ColumnWidth, 1080, Look.Of(theme.Side)));
        view.Add(Look.Box(ColumnWidth - 2, 0, 2, 1080, Look.Of(theme.Row)));
        view.Add(Look.Logo(35, 36, 72, 18));
        if (main.CanSet)
        {
            var on = main.Focus == SetupFocus.Settings;
            var (background, ink) = on ? (theme.Selected, theme.OnSelected) : (theme.Row, theme.Text);
            view.Add(Look.Box(8, 148, 126, 116, Look.Of(background), 16));
            view.Add(Look.Image(IconPictures.Draw(Icon.Settings, 48, ink, background), 47, 162, _column.Pictures));
            view.Add(Look.Line("Settings", 8, 212, 126, 40, 28, Look.Of(ink), on ? Weight.Bold : Weight.SemiBold, centered: true));
        }

        if (!main.SoundOff || main.Panel is not null)
            return;
        view.Add(Look.Image(IconPictures.Draw(Icon.SoundOff, 44, theme.Text, theme.Side), 49, 952, _column.Pictures));
        view.Add(Look.Line("Sound off", 4, 1000, 134, 40, 28, Look.Of(theme.Text), Weight.SemiBold, centered: true));
    }

    private void AddPanel(SetupPanel? panel, Theme theme)
    {
        if (panel is null)
            return;
        var view = _panel.View;
        var (text, muted) = (Look.Of(theme.Text), Look.Of(theme.Muted));
        view.Add(Look.Box(0, 0, PanelWidth, 1080, Look.Of(theme.Side)));
        view.Add(Look.Box(PanelWidth - 2, 0, 2, 1080, Look.Of(theme.Row)));
        view.Add(Look.Logo(35, 36, 72, 18));
        int y;
        if (panel.IsQuestion)
        {
            view.Add(Look.Words(panel.Title, 128, 42, PanelWidth - 128 - Edge, 116, 42, text, Weight.Bold));
            view.Add(Look.Words(panel.Text ?? "", Edge, 172, GroupWidth, 90, 30, muted));
            y = 278;
        }
        else
        {
            view.Add(Look.Line(panel.Title, 128, 36, PanelWidth - 128 - Edge, 72, 44, text, Weight.Bold));
            if (panel.Text is { } under)
                view.Add(Look.Line(under, Edge, 132, GroupWidth, 39, 30, muted));
            y = panel.Text is null ? 152 : 199;
        }

        var at = 0;
        foreach (var group in panel.Groups)
        {
            if (group.Heading is { } heading)
            {
                view.Add(Look.Line(heading, Edge + 4, y, GroupWidth, 40, 30, muted, Weight.SemiBold));
                y += 48;
            }

            view.Add(Look.Box(Edge, y, GroupWidth, group.Rows.Count * RowHeight, Look.Of(theme.Row), 16));
            for (var i = 0; i < group.Rows.Count; i++, at++, y += RowHeight)
            {
                if (i > 0 && at != panel.Selected && at - 1 != panel.Selected)
                    view.Add(Look.Box(Edge + 24, y - 1, GroupWidth - 48, 2, Look.Of(theme.Side)));
                AddRow(group.Rows[i], y, at == panel.Selected, theme);
            }

            y += Edge;
        }

        if (panel.Hint is { } hint)
            view.Add(Look.Words(hint, Edge, 972, GroupWidth - 80, 84, 28, muted));
    }

    private void AddRow(SetupRow row, int y, bool on, Theme theme)
    {
        // The row the remote is on is a little wider than its group.
        const int Wider = 8;
        var (background, ink, soft) = on ? (theme.Selected, theme.OnSelected, theme.OnSelected) : (theme.Row, theme.Text, theme.Muted);
        var box = Look.Box(Edge - Wider, y, GroupWidth + (2 * Wider), RowHeight, on ? Look.Of(background) : Color.Transparent, 16);
        var color = Look.Of(ink);
        var (left, right) = (24 + Wider, Wider + GroupWidth - 24);
        switch (row.Kind)
        {
            case RowKind.Choice:
                AddRing(box, left, 25, 30, 30, 3, row.On ? ink : soft, background);
                if (row.On)
                    box.Add(Look.Box(left + 7, 32, 16, 16, color, 8));
                left += 52;
                break;
            case RowKind.Switch:
                right -= 72;
                if (row.On)
                {
                    box.Add(Look.Box(right, 20, 72, 40, color, 20));
                    box.Add(Look.Box(right + 38, 26, 28, 28, Look.Of(background), 14));
                }
                else
                {
                    AddRing(box, right, 20, 72, 40, 3, soft, background);
                    box.Add(Look.Box(right + 9, 29, 22, 22, Look.Of(soft), 11));
                }

                right -= 16;
                break;
            case RowKind.Open:
                right -= 32;
                box.Add(Look.Image(IconPictures.Draw(Icon.Open, 32, soft, background), right, 24, _panel.Pictures));
                right -= 12;
                break;
        }

        if (row.Value is { } value)
        {
            var label = Look.Line(value, right - 260, 0, 260, RowHeight, 30, color, row.Kind == RowKind.Switch ? Weight.SemiBold : Weight.Regular);
            label.HorizontalAlignment = HorizontalAlignment.End;
            right -= Math.Min(260, Look.WidthOf(label)) + 16;
            box.Add(label);
        }

        box.Add(Look.Line(row.Label, left, 0, right - left, RowHeight, 32, color, on ? Weight.Bold : Weight.SemiBold));
        _panel.View.Add(box);
    }

    private static void AddRing(View view, int x, int y, int width, int height, int line, Oklch ink, Oklch inside)
    {
        view.Add(Look.Box(x, y, width, height, Look.Of(ink), height / 2f));
        view.Add(Look.Box(x + line, y + line, width - (2 * line), height - (2 * line), Look.Of(inside), (height / 2f) - line));
    }

    /// <summary>A part of the screen that is drawn again only when what it shows changed.</summary>
    private sealed class Layer
    {
        private object? _shown;

        public View View { get; } = Look.Screen();

        /// <summary>The pictures in it.</summary>
        public List<ImageUrl> Pictures { get; } = [];

        public void Draw(object content, Action add)
        {
            if (content.Equals(_shown))
                return;
            _shown = null;
            Look.Empty(View, Pictures);
            add();
            _shown = content;
        }
    }
}
