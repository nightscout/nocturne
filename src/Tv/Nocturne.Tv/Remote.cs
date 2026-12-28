using Nocturne.Tv.Core.Alerts;
using Tizen.NUI;

namespace Nocturne.Tv;

internal static class Remote
{
    /// <summary>The key that was pressed, or null for a release.</summary>
    public static RemoteKey? KeyOf(Window.KeyEventArgs e)
    {
        if (e.Key.State != Key.StateType.Down)
            return null;
        return e.Key.KeyPressedName switch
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
}
