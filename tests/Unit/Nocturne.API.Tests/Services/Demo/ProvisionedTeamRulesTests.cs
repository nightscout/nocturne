using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.EntityConfigurations;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Demo;

/// <summary>
/// What <see cref="FlagRuleRepository.LockProvisionedRulesAsync"/> leaves of a kept team's rules. The policy that admits
/// the writes is <c>AddProvisionedTeamFlagRulesTests</c>'.
/// </summary>
public sealed class ProvisionedTeamRulesTests : IDisposable
{
    private static readonly FlagRuleDraft Seed =
        new("glucose_statistics", "timeBelow", 14, FlagRuleComparison.Above, 4, NotificationUrgency.Warn);

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqlite();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Provisioning_keeps_the_oldest_row_of_each_seed_and_deletes_its_duplicates_and_every_other_rule()
    {
        var teamId = Guid.CreateVersion7();
        await using (var db = _db.CreateContext())
        {
            db.Teams.Add(new TeamEntity { Id = teamId, Name = "Clinic" });
            await db.SaveChangesAsync();
        }
        foreach (var draft in new[] { Seed, Seed, Seed with { Field = "timeAbove", Value = 25 } })
        {
            await using var db = _db.CreateContext();
            db.FlagRules.Add(Row(teamId, draft));
            await db.SaveChangesAsync();
        }
        var oldest = await OldestOfTheSeedAsync(teamId);

        (await ProvisionAsync(teamId)).Should().Be(2, "the duplicate and the other rule are deleted");
        (await RowsOfAsync(teamId)).Should().Equal(oldest);
        (await ProvisionAsync(teamId)).Should().Be(0);
        (await RowsOfAsync(teamId)).Should().Equal(oldest);
    }

    private async Task<int> ProvisionAsync(Guid teamId)
    {
        await using var unit = DbUnitOfWork.Own(_db.CreateContext());
        return await unit.CommitAsync(token => FlagRuleRepository.LockProvisionedRulesAsync(unit, teamId, [Seed], token));
    }

    private async Task<Guid> OldestOfTheSeedAsync(Guid teamId)
    {
        await using var db = _db.CreateContext();
        return (await db.FlagRules.AsNoTracking().Where(r => r.TeamId == teamId && r.Field == Seed.Field).ToListAsync())
            .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id)
            .First().Id;
    }

    private async Task<List<Guid>> RowsOfAsync(Guid teamId)
    {
        await using var db = _db.CreateContext();
        return await db.FlagRules.AsNoTracking().Where(r => r.TeamId == teamId).Select(r => r.Id).ToListAsync();
    }

    private static FlagRuleEntity Row(Guid teamId, FlagRuleDraft draft) => new()
    {
        Id = Guid.CreateVersion7(),
        TeamId = teamId,
        Dataset = draft.Dataset,
        Field = draft.Field,
        Days = draft.Days,
        Comparison = FlagRuleColumns.Of(draft.Comparison),
        Value = draft.Value,
        Level = FlagRuleColumns.Of(draft.Level),
    };
}
