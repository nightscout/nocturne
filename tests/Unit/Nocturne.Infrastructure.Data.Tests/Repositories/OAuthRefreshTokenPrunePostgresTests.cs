using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="OAuthTokenRepository.DeleteExpiredRefreshTokensAsync"/> on PostgreSQL as the runtime role,
/// from a factory that reads as no tenant: which tokens it deletes, how many at a time, and what it
/// leaves to a rotation chain, a grant's revocation and a run beside it.
/// </summary>
[Trait("Category", "Integration")]
public class OAuthRefreshTokenPrunePostgresTests(OAuthRefreshTokenPrunePostgresTests.Database database)
    : IClassFixture<OAuthRefreshTokenPrunePostgresTests.Database>
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static readonly DateTime Now = DateTime.UtcNow;

    private static readonly DateTime Cutoff = Now.AddDays(-30);

    public sealed class Database() : MigratedDatabase("oauth_refresh_token_prune");

    private sealed record Site(Guid Tenant, Guid Subject, Guid Grant);

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private OAuthTokenRepository Tokens() => new(new SuppliedContextFactory(() => Context(Guid.Empty)));

    private OAuthGrantRepository Grants(Site site) => new(new SuppliedContextFactory(() => Context(site.Tenant)));

    private Task<int> PruneAsync(Site site, int batchSize = 100) =>
        Tokens().DeleteExpiredRefreshTokensAsync(site.Tenant, Cutoff, batchSize, Ct);

    private async Task<Site> SiteAsync()
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, tenant);
        var subject = Guid.CreateVersion7();
        await using (var db = Context(tenant))
        {
            db.Subjects.Add(new SubjectEntity { Id = subject, Name = "Owner" });
            await db.SaveChangesAsync(Ct);
        }

        var site = new Site(tenant, subject, Guid.Empty);
        var grant = await Grants(site).CreateAsync(
            new NewOAuthGrant(null, subject, OAuthGrantTypes.Direct, [Scope.GlucoseRead], "App", $"grant-{tenant:N}", null, null, false), Ct);
        return site with { Grant = grant };
    }

    private async Task<Guid> TokenAsync(
        Site site, DateTime expiresAt, DateTime? revokedAt = null, Guid? replacedBy = null)
    {
        var id = Guid.CreateVersion7();
        await using var db = Context(site.Tenant);
        db.OAuthRefreshTokens.Add(new OAuthRefreshTokenEntity
        {
            Id = id,
            TenantId = site.Tenant,
            GrantId = site.Grant,
            TokenHash = id.ToString("N"),
            ExpiresAt = expiresAt,
            RevokedAt = revokedAt,
            ReplacedById = replacedBy,
        });
        await db.SaveChangesAsync(Ct);
        return id;
    }

    /// <summary>A token rotated into <paramref name="successor"/>.</summary>
    private Task<Guid> RotatedAsync(Site site, DateTime expiresAt, Guid successor) =>
        TokenAsync(site, expiresAt, revokedAt: expiresAt.AddDays(-89), replacedBy: successor);

    private async Task<Dictionary<Guid, Guid?>> LeftAsync(Site site)
    {
        await using var db = Context(site.Tenant);
        return await db.OAuthRefreshTokens.ToDictionaryAsync(t => t.Id, t => t.ReplacedById, Ct);
    }

    [Fact]
    public async Task Only_tokens_of_the_tenant_that_expired_before_the_cutoff_go()
    {
        var (site, other) = (await SiteAsync(), await SiteAsync());
        var live = await TokenAsync(site, Now.AddDays(90));
        var expiredLately = await TokenAsync(site, Cutoff.AddDays(1));
        await TokenAsync(site, Cutoff.AddDays(-1));
        await TokenAsync(site, Cutoff.AddDays(-1), revokedAt: Cutoff.AddDays(-2));
        var others = await TokenAsync(other, Cutoff.AddDays(-1));

        (await PruneAsync(site)).Should().Be(2);

        (await LeftAsync(site)).Keys.Should().BeEquivalentTo([live, expiredLately]);
        (await LeftAsync(other)).Keys.Should().Equal(others);
    }

    [Fact]
    public async Task A_token_rotated_before_the_cutoff_stays_linked_until_it_has_expired_too()
    {
        var site = await SiteAsync();
        var successor = await TokenAsync(site, Now.AddDays(89));
        var rotated = await TokenAsync(site, Now.AddDays(1), revokedAt: Cutoff.AddDays(-20), replacedBy: successor);

        (await PruneAsync(site)).Should().Be(0);

        (await LeftAsync(site))[rotated].Should().Be(successor);
    }

    [Fact]
    public async Task A_chain_goes_from_its_oldest_token_batch_by_batch_and_its_live_end_stays()
    {
        var site = await SiteAsync();
        var live = await TokenAsync(site, Now.AddDays(10));
        var third = await RotatedAsync(site, Cutoff.AddDays(-1), live);
        var second = await RotatedAsync(site, Cutoff.AddDays(-2), third);
        await RotatedAsync(site, Cutoff.AddDays(-3), second);

        (await PruneAsync(site, batchSize: 2)).Should().Be(2);
        (await LeftAsync(site)).Should().BeEquivalentTo(new Dictionary<Guid, Guid?> { [third] = live, [live] = null });

        (await PruneAsync(site, batchSize: 2)).Should().Be(1);
        (await LeftAsync(site)).Keys.Should().Equal(live);
    }

    [Fact]
    public async Task A_held_token_is_skipped_with_its_successor_and_not_waited_for()
    {
        var site = await SiteAsync();
        var successor = await TokenAsync(site, Cutoff.AddDays(-1));
        var held = await RotatedAsync(site, Cutoff.AddDays(-2), successor);
        await TokenAsync(site, Cutoff.AddDays(-1));
        await using (var holding = Context(site.Tenant))
        {
            await using var transaction = await holding.Database.BeginTransactionAsync(Ct);
            await holding.Database.ExecuteSqlAsync($"SELECT 1 FROM oauth_refresh_tokens WHERE id = {held} FOR UPDATE", Ct);

            (await PruneAsync(site).WaitAsync(Eventually.DefaultPatience)).Should().Be(1);

            (await LeftAsync(site)).Should().BeEquivalentTo(
                new Dictionary<Guid, Guid?> { [held] = successor, [successor] = null },
                "a rotated token without its link would read as signed out");
        }

        (await PruneAsync(site)).Should().Be(2);
    }

    [Fact]
    public async Task Prunes_at_once_delete_each_token_of_a_chain_once()
    {
        var site = await SiteAsync();
        var successor = await TokenAsync(site, Now.AddDays(10));
        var live = successor;
        for (var day = 1; day <= 40; day++)
            successor = await RotatedAsync(site, Cutoff.AddDays(-day), successor);

        async Task<int> RunAsync()
        {
            var deleted = 0;
            for (var batch = 0; batch < 10; batch++)
                deleted += await PruneAsync(site, batchSize: 7);
            return deleted;
        }

        var deleted = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(RunAsync)))
            .WaitAsync(Eventually.DefaultPatience);
        var rest = await RunAsync();

        (deleted.Sum() + rest).Should().Be(40);
        (await LeftAsync(site)).Keys.Should().Equal(live);
    }

    [Fact]
    public async Task A_grant_whose_tokens_are_all_gone_is_still_listed()
    {
        var site = await SiteAsync();
        await TokenAsync(site, Cutoff.AddDays(-1));

        (await PruneAsync(site)).Should().Be(1);

        (await LeftAsync(site)).Should().BeEmpty();
        (await Grants(site).GetActiveForSubjectAsync(site.Subject, Ct)).Select(g => g.Id).Should().Equal(site.Grant);
    }

    [Fact]
    public async Task A_prune_between_the_stage_and_the_save_of_a_grants_revocation_does_not_fail_it()
    {
        var site = await SiteAsync();
        await TokenAsync(site, Cutoff.AddDays(-1));
        var live = await TokenAsync(site, Now.AddDays(10));

        await using (var unit = await DbUnitOfWork.OpenForTenantAsync(new SuppliedContextFactory(() => Context(Guid.Empty)), site.Tenant))
        {
            await new OAuthGrantRepository(unit).RevokeAsync([site.Grant], Now, Ct);
            (await new OAuthTokenRepository(unit).RevokeRefreshTokensOfGrantsAsync([site.Grant], Now, Ct)).Should().Be(1);

            (await PruneAsync(site)).Should().Be(1);

            await unit.CommitAsync(token => unit.Context.SaveChangesAsync(token), Ct);
        }

        (await Grants(site).GetActiveForSubjectAsync(site.Subject, Ct)).Should().BeEmpty();
        await using var db = Context(site.Tenant);
        (await db.OAuthRefreshTokens.AsNoTracking().SingleAsync(t => t.Id == live, Ct)).RevokedAt.Should().NotBeNull();
    }
}
