namespace Nocturne.Core.Contracts.Connectors;

/// <summary>The keys of a connector's resume state (<see cref="ConnectorStateSlots.Resume"/>) more than the connector reads.</summary>
public static class ConnectorResumeStateKeys
{
    /// <summary>
    /// When a Nightscout connector had read all Combo Boluses of its source again, once, for the extended parts that were
    /// not stored before.
    /// </summary>
    public const string ComboBolusHistory = "ComboBolusHistory";
}
