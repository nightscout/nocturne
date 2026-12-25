using Nocturne.Core.Contracts.SetupHub;
using Nocturne.Core.Models.SetupHub;

namespace Nocturne.API.Services.SetupHub.Items;

/// <summary>
/// Done while <see cref="AlertDeliveryCheck"/> finds nothing that keeps the tenant's alerts from
/// reaching someone. A rule alone is not enough: nothing says its alerts reach anyone. A helper is
/// offered it too and leaves it for the person they hand over to, since a helper cannot confirm a test.
/// </summary>
public class AlertsItem(AlertDeliveryCheck check) : ILapsingSetupHubItem
{
    public SetupHubItemKey Key => SetupHubItemKey.Alerts;

    public Task<AlertsProblem?> ProblemAsync(bool wasDone, CancellationToken ct) => check.ProblemAsync(wasDone, ct);
}
