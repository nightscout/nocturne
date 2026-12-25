namespace Nocturne.Core.Models.V4;

/// <summary>Reads the names AAPS and Nightscout give the profile a switch carries.</summary>
/// <remarks>
/// They add <see cref="SwitchMarker"/> and the switch's Unix milliseconds to the profile's name to keep it unique, and
/// a switch to a profile that was saved from another switch adds them again:
/// <c>Base (90%)@@@@@1700000000000 (90%)@@@@@1700000900000</c>. The full name stays the profile's identity.
/// </remarks>
public static class ProfileDisplayName
{
    public const string SwitchMarker = "@@@@@";

    /// <summary>
    /// The name to show for <paramref name="name"/>: the text before the first <see cref="SwitchMarker"/>, as
    /// Nightscout shows it, or the whole name when nothing is before it.
    /// </summary>
    public static string Of(string name)
    {
        var marker = name.IndexOf(SwitchMarker, StringComparison.Ordinal);
        var shown = marker < 0 ? name : name[..marker];
        return string.IsNullOrWhiteSpace(shown) ? name : shown;
    }
}
