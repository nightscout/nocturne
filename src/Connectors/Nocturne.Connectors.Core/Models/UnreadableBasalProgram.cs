namespace Nocturne.Connectors.Core.Models;

/// <summary>
/// A basal program of the newest pump settings with a rate the connector could not read, so none of that reading is
/// stored.
/// </summary>
/// <param name="Name">The name the program has on the pump.</param>
/// <param name="KeepsEarlierVersion">
/// Whether an earlier version was read whole, which stays in use. Without one there is no basal rate for the program.
/// </param>
/// <param name="IsActive">Whether it is the program the pump runs.</param>
public sealed record UnreadableBasalProgram(string Name, bool KeepsEarlierVersion, bool IsActive);
