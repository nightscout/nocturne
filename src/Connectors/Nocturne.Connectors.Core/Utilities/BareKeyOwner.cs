namespace Nocturne.Connectors.Core.Utilities;

/// <summary>
///     Where a connector records which device owns the bare record keys. A tenant's first device keeps
///     the keys every record stored before keys named a device carries; a second device's keys are
///     qualified by its identity, so two devices never share a key. Rows under bare keys are never
///     rewritten.
/// </summary>
public static class BareKeyOwner
{
    /// <summary>The vendor-state key that holds the identity of the device that owns the bare keys.</summary>
    public const string StateKey = "bare-key-pump";
}
