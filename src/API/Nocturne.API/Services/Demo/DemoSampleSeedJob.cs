using Nocturne.API.Services.Seeding;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Demo;
using Nocturne.Infrastructure.Data;
using Nocturne.Services.Demo.Services;

namespace Nocturne.API.Services.Demo;

/// <summary>
/// Seeds a demo tenant's sample set (<see cref="SampleDataSeeder"/>) over the days its demo configuration holds: the
/// host from the default sample set, a clinic person from their archetype. A seed of a year outlasts any request, so
/// the demo admin endpoint requests this job and the demo service follows its row.
/// </summary>
/// <remarks>
/// A run that failed or whose process died left part of a history behind. On the host, which is seeded only after a
/// reset has emptied it, any demo row a run finds is such a part and is purged before the seed; a person's seed
/// purges its own when the tenant holds no sample timeline yet. A seed that failed <see cref="DemoClinic.SeedAttempts"/>
/// runs is given up (<see cref="MaxAttempts"/>) rather than purged and rewritten again, since a failure that repeats
/// would otherwise wipe the realtime readings the demo service posted since, every few minutes and for good.
/// </remarks>
[WriteBackEffect(WriteBackEffect.TouchesNoSentRow, "Writes only the sample rows of a demo tenant: the seed creates them, and the partial seed of a failed run is purged before the next. It rewrites no row a person recorded.")]
internal sealed class DemoSampleSeedJob(ILogger<DemoSampleSeedJob> logger) : IScheduledJob
{
    internal const string JobName = "demo-sample-seed";

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.OnRequest;

    /// <summary>The demo service waits on the seed, so a failed one is tried again within minutes.</summary>
    public TimeSpan MaxBackoff => TimeSpan.FromMinutes(5);

    public int? MaxAttempts => DemoClinic.SeedAttempts;

    /// <summary>A seed holds its slot for minutes, so a clinic reset seeding every person leaves the other slots free.</summary>
    public int MaxConcurrency => 2;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var tenants = run.Services.GetRequiredService<ITenantRepository>();
        if (await tenants.GetAsync(run.RequiredTenant.TenantId, ct) is not { IsDemo: true, DemoConfig: { } demo } tenant)
        {
            logger.LogWarning("Tenant {TenantId} is no longer a demo tenant; not seeding it", run.RequiredTenant.TenantId);
            return JobOutcome.Done;
        }

        DemoArchetype? archetype = null;
        if (demo.Kind == DemoTenantKind.Person)
        {
            archetype = await ArchetypeOfAsync(tenants, tenant.Slug, ct);
            if (archetype is null)
            {
                logger.LogWarning("Demo person {Slug} names no clinic person; not seeding it", tenant.Slug);
                return JobOutcome.Done;
            }
        }
        else
        {
            var purge = run.Services.GetRequiredService<IDemoDataPurge>();
            if (await purge.HoldsDataAsync(ct))
            {
                logger.LogInformation("Purging the part of a demo seed an earlier run left on {Slug}", tenant.Slug);
                await purge.PurgeAsync(ct);
            }
        }

        var owner = await run.Services.GetRequiredService<ITenantMembershipRepository>().FindPublicMemberAsync(tenant.Id, ct);
        // Stryker disable once Boolean : read only by the Postgres integration DemoClinicIntegrationTests, which Stryker.NET does not run
        await run.Services.GetRequiredService<SampleDataSeeder>().SeedAsync(
            run.RequiredTenant, demo.BackfillDays, owner?.SubjectId, DataSources.DemoService, includeGlucose: true, archetype, ct);
        return JobOutcome.Done;
    }

    private static async Task<DemoArchetype?> ArchetypeOfAsync(ITenantRepository tenants, string slug, CancellationToken ct)
    {
        if (await tenants.FindDemoTenantAsync(ct) is not { } host)
            return null;
        var person = DemoClinic.People.FirstOrDefault(p => DemoClinic.SlugOf(host.Slug, p) == slug);
        return person is null ? null : DemoArchetypes.Find(person.Key);
    }
}
