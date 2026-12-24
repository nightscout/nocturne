using CommunityToolkit.Mvvm.Input;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using Microsoft.UI.Xaml;
using Nocturne.Desktop.Tray.Helpers;
using Nocturne.Core.Models.Widget;
using Nocturne.Desktop.Tray.Extensions;
using Nocturne.Desktop.Tray.Models;
using Nocturne.Widget.Contracts;
using DirectionHelper = Nocturne.Widget.Contracts.Helpers.DirectionHelper;
using GlucoseFormatHelper = Nocturne.Widget.Contracts.Helpers.GlucoseFormatHelper;
using GlucoseUnit = Nocturne.Widget.Contracts.GlucoseUnit;
using TimeAgoHelper = Nocturne.Widget.Contracts.Helpers.TimeAgoHelper;

namespace Nocturne.Desktop.Tray.TrayIcon;

/// <summary>
/// Manages the system tray icon lifecycle, including icon updates,
/// tooltip text, and context menu.
/// </summary>
public sealed class TrayIconManager : IDisposable
{
    private readonly TaskbarIcon _taskbarIcon;
    private readonly IconRenderer _iconRenderer;
    private bool _disposed;

    public event EventHandler? FlyoutRequested;
    public event EventHandler? SettingsRequested;
    public event EventHandler? ExitRequested;

    public TrayIconManager(XamlRoot? xamlRoot)
    {
        _iconRenderer = new IconRenderer();
        _taskbarIcon = new TaskbarIcon();

        _taskbarIcon.ToolTipText = "Nocturne - Connecting...";
        _taskbarIcon.LeftClickCommand = new RelayCommand(() => FlyoutRequested?.Invoke(this, EventArgs.Empty));

        _taskbarIcon.ContextMenuMode = ContextMenuMode.SecondWindow;

        var contextMenu = new Microsoft.UI.Xaml.Controls.MenuFlyout();

        var settingsItem = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = "Settings" };
        settingsItem.Click += (_, _) => SettingsRequested?.Invoke(this, EventArgs.Empty);

        var separatorItem = new Microsoft.UI.Xaml.Controls.MenuFlyoutSeparator();

        var exitItem = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = "Exit" };
        exitItem.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);

        contextMenu.Items.Add(settingsItem);
        contextMenu.Items.Add(separatorItem);
        contextMenu.Items.Add(exitItem);

        _taskbarIcon.ContextFlyout = contextMenu;
    }

    public async Task UpdateAsync(V4GlucoseReading? reading, TraySettings settings, bool signedIn)
    {
        var iconBytes = await _iconRenderer.RenderIconAsync(reading, settings);

        using var icon = CreateIconFromPngBytes(iconBytes);
        _taskbarIcon.UpdateIcon(icon);

        _taskbarIcon.ToolTipText = reading is not null
            ? FormatTooltip(reading, settings)
            : signedIn ? "Nocturne - No data" : "Nocturne - Signed out";
    }

    public async Task SetConnectingAsync(TraySettings settings)
    {
        var iconBytes = await _iconRenderer.RenderIconAsync(null, settings);
        using var icon = CreateIconFromPngBytes(iconBytes);
        _taskbarIcon.UpdateIcon(icon);
        _taskbarIcon.ToolTipText = "Nocturne - Connecting...";
    }

    private static System.Drawing.Icon CreateIconFromPngBytes(byte[] pngBytes)
    {
        using var stream = new MemoryStream(pngBytes);
        using var bitmap = new System.Drawing.Bitmap(stream);
        var hIcon = bitmap.GetHicon();
        return System.Drawing.Icon.FromHandle(hIcon);
    }

    public void ForceCreate()
    {
        _taskbarIcon.ForceCreate();
    }

    private static string FormatTooltip(V4GlucoseReading reading, TraySettings settings)
    {
        var value = GlucoseFormatHelper.FormatReading(reading, settings.Unit);
        var unit = GlucoseFormatHelper.FormatReadingUnit(reading, settings.Unit);
        var stale = TimeAgoHelper.IsStale(reading.GetTimestamp());
        var arrow = DirectionHelper.ShownDirection(reading, stale) is { } direction ? DirectionHelper.GetArrowText(direction) : "";
        var delta = GlucoseRangeHelper.FormatDelta(DirectionHelper.ShownDelta(reading, stale), settings.Unit);
        var age = TimeAgoHelper.Format(reading.GetTimestamp());

        return string.Join(' ', new[] { "Nocturne -", value, unit, arrow, delta, $"({age})" }.Where(part => part.Length > 0));
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _taskbarIcon.Dispose();
            _iconRenderer.Dispose();
            _disposed = true;
        }
    }
}
