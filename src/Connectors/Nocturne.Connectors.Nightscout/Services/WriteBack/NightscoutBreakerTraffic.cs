namespace Nocturne.Connectors.Nightscout.Services.WriteBack;

/// <summary>What a tenant sends to its Nightscout, so that each kind of traffic opens its own breaker.</summary>
public enum NightscoutBreakerTraffic
{
    WriteBack,
    CompatibilityProxy,
}
