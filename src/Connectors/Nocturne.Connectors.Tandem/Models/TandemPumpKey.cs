using System.Globalization;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Tandem.Mappers;

namespace Nocturne.Connectors.Tandem.Models;

/// <summary>
/// Which pump a record key names. A pump holding <see cref="Qualifier"/> <c>null</c> writes the bare
/// keys every record stored before keys named a pump carries; any other pump writes keys led by its
/// qualifier, so two pumps of one tenant never share a key.
/// </summary>
/// <param name="AssignmentId">The pump's assignment to the account, which keys that already name the pump use whole.</param>
/// <param name="Qualifier">What leads the pump's record keys, or <c>null</c> for the bare-key pump.</param>
public sealed record TandemPumpKey(string AssignmentId, string? Qualifier)
{
    /// <summary>The key of a pump that writes bare keys.</summary>
    public static TandemPumpKey Bare(string assignmentId) => new(assignmentId, null);

    /// <summary>The key of <paramref name="pump"/> when <paramref name="bareKeyOwner"/> owns the bare keys.</summary>
    public static TandemPumpKey Of(TandemBffPump pump, string bareKeyOwner) =>
        pump.AssignmentId == bareKeyOwner ? Bare(pump.AssignmentId) : new(pump.AssignmentId, QualifierOf(pump));

    /// <summary>
    /// The serial, which names a pump to its owner; the assignment id for a pump the account lists
    /// without one.
    /// </summary>
    private static string QualifierOf(TandemBffPump pump) =>
        string.IsNullOrWhiteSpace(pump.SerialNumber) ? pump.AssignmentId : pump.SerialNumber.Trim();

    /// <summary>Names a record in <paramref name="group"/> by <paramref name="number"/>, as <see cref="TandemMapHelpers.EventKey(long, long)"/> does for the bare-key pump.</summary>
    /// <remarks>
    /// A qualified key is the qualifier, a dot and the bare form. A bare key holds only digits and a
    /// dash, so a key with a dot is never a bare key, and the bare form after the last dot never holds
    /// one, so two qualifiers cannot run into each other's numbers.
    /// </remarks>
    public string KeyOf(long group, long number) =>
        Qualifier is null
            ? TandemMapHelpers.EventKey(group, number)
            : $"{Qualifier}.{TandemMapHelpers.EventKey(group, number)}";

    /// <summary>
    /// The position a key of <see cref="KeyOf"/> names, or null for any other key. The number is what follows
    /// the last dot or dash, and what leads it names the pump and the sequence group.
    /// </summary>
    public static SourcePosition? PositionOf(string key)
    {
        var number = key.LastIndexOfAny(['.', '-']) + 1;
        return long.TryParse(key.AsSpan(number), NumberStyles.None, CultureInfo.InvariantCulture, out var at)
            ? new SourcePosition(key[..number], at)
            : null;
    }

    /// <summary>Whether <paramref name="key"/> is a key <see cref="KeyOf"/> gives for this pump.</summary>
    public bool Names(string key) =>
        Qualifier is null
            ? IsBare(key)
            : key.StartsWith($"{Qualifier}.", StringComparison.Ordinal) && IsBare(key[(Qualifier.Length + 1)..]);

    private static bool IsBare(string key) =>
        key.Split('-') is { Length: 1 or 2 } parts && parts.All(part => part.Length > 0 && part.All(char.IsAsciiDigit));
}
