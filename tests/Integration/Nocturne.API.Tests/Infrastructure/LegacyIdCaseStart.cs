using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.Core.Contracts.Jobs;

namespace Nocturne.API.Tests.Integration.Infrastructure;

/// <summary>The part of a start that rewrites the ids an older build stored in upper case (<see cref="LegacyIdCaseStartupPass"/>).</summary>
internal static class LegacyIdCaseStart
{
    /// <summary>Runs it for a tenant whose ledger says the rewrite is still to do, as on an install that comes from an older release.</summary>
    public static async Task RunAsync(IServiceProvider services, Guid tenantId)
    {
        var ledger = services.GetRequiredService<IJobLedger>();
        foreach (var job in new[] { LegacyIdCaseBackfillJob.JobName, LegacyIdCaseProfileBackfillJob.JobName })
            await ledger.RequestAsync(job, tenantId, CancellationToken.None);

        await LegacyIdCaseStartupPass.RunAsync(services, CancellationToken.None);
    }
}
