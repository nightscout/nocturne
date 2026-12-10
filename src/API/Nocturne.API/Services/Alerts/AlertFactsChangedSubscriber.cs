using Nocturne.API.Services.Jobs;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Hands the facts a committed write moved (<see cref="ContextFactWrites.MovedIn"/>) to
/// <see cref="AlertFactEvaluationScheduler"/>, with the write's tenant captured now, while the scope
/// that wrote is still alive. Every origin counts: an import or a restore moves facts as a live write
/// does.
/// </summary>
/// <remarks>
/// The alert engine's own writes evaluate nothing, so evaluation never chains: a write made in the
/// scope of an evaluation (<see cref="EngineEndpoints"/>), such as the excursion it opens or closes, is
/// skipped. A person's acknowledgement is made in their own scope and evaluates the rules that read it.
/// </remarks>
internal sealed class AlertFactsChangedSubscriber(
    ITenantAccessor tenant, IAuditContext audit, AlertFactEvaluationScheduler scheduler)
    : IRecordChangeSubscriber
{
    /// <summary>The audit endpoints of the scopes the alert rules are evaluated in.</summary>
    internal static readonly IReadOnlySet<string> EngineEndpoints = new HashSet<string>(StringComparer.Ordinal)
    {
        AlertFactEvaluationScheduler.AuditEndpoint,
        JobScheduler.AuditEndpointOf(AlertSweepJob.JobName),
    };

    public RecordChangeStage Stage => RecordChangeStage.HandOff;

    public Task OnChangedAsync(RecordsChanged batch, CancellationToken ct)
    {
        if (tenant.Context is { } context && !EngineEndpoints.Contains(audit.Endpoint ?? ""))
            scheduler.Moved(context, ContextFactWrites.MovedIn(batch));
        return Task.CompletedTask;
    }
}
