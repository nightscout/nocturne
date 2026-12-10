using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.API.Services.Platform;

/// <summary>
/// Whether the glucose and meal reads of the scope's tenant show the demo service's data alone, or leave it out as
/// throwaway data (<see cref="Nocturne.Core.Constants.DataSources.IsEphemeral"/>).
/// </summary>
/// <remarks>
/// An instance in demo mode serves only demo data. A demo tenant is the demo service's on any instance: the hosted
/// platform runs the demo host and the demo clinic's people as tenants beside real ones, with demo mode off, so a flag
/// of the instance alone would hide every reading those tenants hold.
/// </remarks>
public sealed class DemoReadScope(IDemoModeService demoMode, ITenantAccessor tenant)
{
    public bool ShowsDemoData => demoMode.IsEnabled || tenant.Context?.IsDemo == true;
}
