using Microsoft.EntityFrameworkCore;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Connectors.Glooko;

/// <summary>
/// Once per tenant, deletes the carbs the Glooko connector stored a second time: a sync that could not read the
/// history meals stored the points of the graph, and the next one stored the same meals under ids of their own.
/// </summary>
/// <remarks>
/// A row is deleted only when its id proves that it is the graph point of a stored meal
/// (<see cref="GlookoV4TreatmentMapper.IsMealAndItsGraphPoint"/>), and by the rule a sync settles such a pair with
/// (<see cref="MealCarbs"/>), so a pair of which a person changed one row stays. A pair whose rows no longer have the
/// same time and carbs is not found. A second run finds nothing.
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Soft-deletes, as a system delete that stays local, the carb intakes the Glooko connector stored from the graph beside the same history meal. The connector's rows are not sent, and a row a person edited is left. No other field and no identity column changes.")]
internal sealed class RetireGlookoGraphCarbsJob(ILogger<RetireGlookoGraphCarbsJob> logger) : IScheduledJob
{
    internal const string JobName = "retire-glooko-graph-carbs";

    private const int PairsPerWrite = 200;

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public int MaxConcurrency => 1;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var pairs = await PairsAsync(run.Services.GetRequiredService<INocturneDbContextFactory>(), ct);
        var treatments = run.Services.GetRequiredService<ITreatmentPublisher>();
        foreach (var chunk in pairs.Chunk(PairsPerWrite))
        {
            if (!await treatments.PublishMealCarbsAsync([], chunk, DataSources.GlookoConnector, WriteOrigin.Backfill, ct))
                throw new InvalidOperationException("The store did not take the delete of the carbs Glooko stored twice.");
        }

        if (pairs.Count > 0)
            logger.LogInformation(
                "Settled {Pairs} Glooko meals stored twice for tenant {TenantId}", pairs.Count, run.RequiredTenant.TenantId);
        return JobOutcome.Done;
    }

    /// <summary>Each stored meal whose graph point is stored too. It reads the hidden copies of duplicate groups as well.</summary>
    private static async Task<List<MealEntry>> PairsAsync(INocturneDbContextFactory contexts, CancellationToken ct)
    {
        await using var ctx = await contexts.CreateAsync(ct);
        var rows = await ctx.CarbIntakes.AsNoTracking()
            .Where(row => row.DataSource == DataSources.GlookoConnector && row.LegacyId != null)
            .Select(row => new { row.LegacyId, row.Timestamp, row.Carbs })
            .ToListAsync(ct);

        List<MealEntry> pairs = [];
        foreach (var same in rows.GroupBy(row => (row.Timestamp.Ticks / TimeSpan.TicksPerSecond, row.Carbs)).Where(g => g.Count() > 1))
        {
            foreach (var meal in same)
            {
                var graph = same.FirstOrDefault(row => row != meal && GlookoV4TreatmentMapper.IsMealAndItsGraphPoint(
                    meal.LegacyId!, row.LegacyId!, meal.Timestamp, meal.Carbs));
                if (graph is not null)
                    pairs.Add(new MealEntry(
                        meal.LegacyId!, meal.Carbs, Deleted: false,
                        [new MealBolus(graph.LegacyId!, NamesCarbs: false, Deleted: false)]));
            }
        }

        return pairs;
    }
}
