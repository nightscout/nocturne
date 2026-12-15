using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// A supersession write stamps no more than <see cref="NocturneDbContext.SystemTimestampGroupSize"/>
/// rows with one <c>sys_updated_at</c> millisecond, however many spans one removal releases, so a
/// history page never has to drag past a tie group. Against PostgreSQL under the runtime role.
/// </summary>
[Trait("Category", "Integration")]
public class StateSpanSupersessionStampSpreadTests(StateSpanSupersessionStampSpreadTests.Database database)
    : IClassFixture<StateSpanSupersessionStampSpreadTests.Database>
{
    private const int Cleared = NocturneDbContext.SystemTimestampGroupSize + 200;
    private const int Reopened = 600;

    public sealed class Database() : MigratedDatabase("supersession_stamp_spread");

    [Fact]
    public async Task Releasing_more_spans_than_a_group_holds_spreads_their_stamps()
    {
        var tenant = await SeedTenantAsync();
        var superseder = Span(tenant, "superseder", DateTime.UtcNow.AddHours(-1), null);
        var released = Enumerable.Range(0, Cleared)
            .Select(i => Span(tenant, $"cleared-{i}", superseder.StartTimestamp.AddMinutes(-10 - i), superseder.StartTimestamp.AddMinutes(-5)))
            .Concat(Enumerable.Range(0, Reopened)
                .Select(i => Span(tenant, $"reopened-{i}", superseder.StartTimestamp.AddMinutes(-10 - i), superseder.StartTimestamp)))
            .ToList();
        await using (var seed = Context(tenant))
        {
            seed.StateSpans.Add(superseder);
            seed.StateSpans.AddRange(released);
            await seed.SaveChangesAsync();
            foreach (var span in released)
                span.SupersededById = superseder.Id;
            await seed.SaveChangesAsync();
        }

        await using (var ctx = Context(tenant))
            (await ctx.ExecuteInTransactionAsync(token => ctx.ReopenSupersededAsync(
                [superseder.Id], StateSpanSupersessionExtensions.ReleaseCause.Deleted, token), ct: default))
                .Should().HaveCount(Cleared + Reopened);

        await using var check = Context(tenant);
        var stamps = await check.StateSpans.AsNoTracking()
            .Where(s => s.Id != superseder.Id)
            .Select(s => s.SysUpdatedAt).ToListAsync();
        stamps.Should().HaveCount(Cleared + Reopened);
        stamps.GroupBy(stamp => stamp).Max(g => g.Count()).Should().BeLessThanOrEqualTo(NocturneDbContext.SystemTimestampGroupSize);
    }

    private static StateSpanEntity Span(Guid tenant, string legacyId, DateTime start, DateTime? end) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        Category = nameof(StateSpanCategory.Override),
        State = nameof(OverrideState.Custom),
        StartTimestamp = start,
        EndTimestamp = end,
        Source = "test",
        LegacyId = legacyId,
    };

    private NocturneDbContext Context(Guid tenant) =>
        TestContexts.Context(database.AppConnectionString, tenant, npgsql: TestContexts.Retrying);

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"supersession-spread-{tenant:N}", "supersession-spread-test");
        return tenant;
    }
}
