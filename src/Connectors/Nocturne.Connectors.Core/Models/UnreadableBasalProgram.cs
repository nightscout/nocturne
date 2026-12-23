namespace Nocturne.Connectors.Core.Models;

/// <summary>
/// A basal program whose newest reading from the pump holds a rate the connector could not read, so none of that
/// reading is stored.
/// </summary>
/// <param name="Name">The name the program has on the pump.</param>
/// <param name="KeepsEarlierVersion">
/// Whether an earlier version was read whole, which stays in use. Without one there is no basal rate for the program.
/// </param>
public sealed record UnreadableBasalProgram(string Name, bool KeepsEarlierVersion);
