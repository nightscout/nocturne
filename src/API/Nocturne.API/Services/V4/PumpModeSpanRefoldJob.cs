using Nocturne.Core.Contracts.Jobs;

namespace Nocturne.API.Services.V4;

/// <summary>A job that rebuilds a tenant's pump-mode spans (<see cref="PumpModeSpanRefold"/>), once per tenant.</summary>
internal abstract class PumpModeSpanRefoldJob : IScheduledJob
{
    public abstract string Name { get; }

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    /// <inheritdoc cref="PumpModeSpanRefold.MaxConcurrency"/>
    public int MaxConcurrency => PumpModeSpanRefold.MaxConcurrency;

    public string ConcurrencyGroup => PumpModeSpanRefold.ConcurrencyGroup;

    public abstract Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct);
}
