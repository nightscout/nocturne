using Nocturne.Tv.Core.Alerts;
using Tizen.NUI;

namespace Nocturne.Tv;

internal static class Remote
{
    /// <summary>Whether a key was pressed, and not let go. One that is held is pressed again and again.</summary>
    public static bool IsPress(Window.KeyEventArgs e) => e.Key.State == Key.StateType.Down;

    public static RemoteKey KeyOf(Window.KeyEventArgs e) =>
        e.Key.KeyPressedName switch
        {
            "Return" or "KP_Enter" or "Select" => RemoteKey.Ok,
            "XF86Back" or "Escape" => RemoteKey.Back,
            "Left" => RemoteKey.Left,
            "Right" => RemoteKey.Right,
            "Up" => RemoteKey.Up,
            "Down" => RemoteKey.Down,
            _ => RemoteKey.Other,
        };
}
