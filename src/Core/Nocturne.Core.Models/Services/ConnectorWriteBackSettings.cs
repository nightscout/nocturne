namespace Nocturne.Core.Models.Services;

/// <summary>Whether a connector runs and sends records back to its source, under the tenant's stored settings bound over the instance's.</summary>
public sealed record ConnectorWriteBackSettings(bool Enabled, bool WriteBackEnabled);
