namespace Nocturne.Connectors.Glooko.Services;

/// <summary>How far back a scheduled read by window reaches (<see cref="GlookoConnectorService"/>).</summary>
internal enum GlookoWindowTier
{
    Short,
    Lookback,
    FullWalk,
}
