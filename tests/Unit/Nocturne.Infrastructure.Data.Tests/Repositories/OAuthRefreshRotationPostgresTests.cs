using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="OAuthTokenRepository.RedeemRefreshTokenAsync"/> on PostgreSQL as the runtime role: the
/// judgement of a token and the write that follows from it hold against another request that
/// refreshes or signs out the same chain.
/// </summary>
[Trait("Category", "Integration")]
public class OAuthRefreshRotationPostgresTests(OAuthRefreshRotationPostgresTests.Database database)
    : IClassFixture<OAuthRefreshRotationPostgresTests.Database>
{
    private static readonly DateTime Now = new(2026, 10, 31, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Later = Now.AddMinutes(5);
    private static readonly RefreshReuseGrace Grace = new(TimeSpan.FromSeconds(10), Redemptions: 1);

    public sealed class Database() : MigratedDatabase("oauth_refresh_rotation");

    private readonly Guid _tenant = Guid.NewGuid();
    private Guid _grant;

    private NocturneDbContext Context(params IInterceptor[] interceptors) =>
        TestContexts.Context(database.AppConnectionString, _tenant, interceptors);

    private OAuthTokenRepository Tokens(params IInterceptor[] interceptors) =>
        new(new SuppliedContextFactory(() => Context(interceptors)));

    private NewOAuthRefreshToken Token() => new(_tenant, _grant, Guid.NewGuid().ToString("N"), Now.AddDays(90));

    private async Task<Guid> SignInAsync()
    {
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(_tenant, $"refresh-{_tenant:N}", "oauth-refresh-test");
        }

        var subject = Guid.CreateVersion7();
        await using (var db = Context())
        {
            db.Subjects.Add(new SubjectEntity { Id = subject, Name = "Owner" });
            await db.SaveChangesAsync();
        }

        _grant = await new OAuthGrantRepository(new SuppliedContextFactory(() => Context())).CreateAsync(
            new NewOAuthGrant(null, subject, OAuthGrantTypes.Direct, [Scope.GlucoseRead], "app", $"{_tenant:N}", null, null, false),
            CancellationToken.None);
        return await Tokens().StoreRefreshTokenAsync(Token(), CancellationToken.None);
    }

    private Task<RefreshTokenStanding> RotateAsync(Guid token, DateTime now, params IInterceptor[] interceptors) =>
        Tokens(interceptors).RedeemRefreshTokenAsync(token, Token(), Grace, now, CancellationToken.None);

    private async Task<List<OAuthRefreshTokenEntity>> RowsAsync()
    {
        await using var db = Context();
        return await db.OAuthRefreshTokens.AsNoTracking().ToListAsync();
    }

    private async Task<Guid> ReplacementOfAsync(Guid token) =>
        (await RowsAsync()).Single(t => t.Id == token).ReplacedById!.Value;

    /// <summary>Runs <paramref name="second"/> while <paramref name="first"/> has written and not committed.</summary>
    private async Task<(T1 First, T2 Second)> OverlapAsync<T1, T2>(
        Func<HoldAfterStatement, Task<T1>> first, Func<Task<T2>> second)
    {
        var gate = new HoldAfterStatement(BeforeStatement.UpdateOf("oauth_refresh_tokens"));
        var firstRun = first(gate);
        await gate.Reached.Task.WaitAsync(Eventually.DefaultPatience);
        var secondRun = second();
        await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, secondRun);
        gate.Release.SetResult();
        return (await firstRun.WaitAsync(Eventually.DefaultPatience), await secondRun.WaitAsync(Eventually.DefaultPatience));
    }

    [Fact]
    public async Task Two_refreshes_of_one_token_at_once_each_store_a_live_replacement()
    {
        var token = await SignInAsync();

        var standings = await OverlapAsync(gate => RotateAsync(token, Now, gate), () => RotateAsync(token, Now));

        standings.Should().Be((RefreshTokenStanding.Live, RefreshTokenStanding.Concurrent));
        (await RowsAsync()).Where(t => t.RevokedAt is null).Should().HaveCount(2)
            .And.OnlyContain(t => t.RotatedFromId == token);
    }

    [Fact]
    public async Task Two_retries_of_one_lost_answer_at_once_each_store_a_live_replacement()
    {
        var token = await SignInAsync();
        await RotateAsync(token, Now);
        var lost = await ReplacementOfAsync(token);

        var standings = await OverlapAsync(gate => RotateAsync(token, Later, gate), () => RotateAsync(token, Later));

        standings.Should().Be((RefreshTokenStanding.AnswerLost, RefreshTokenStanding.Concurrent));
        (await RowsAsync()).Where(t => t.RevokedAt is null).Should().HaveCount(2).And.NotContain(t => t.Id == lost);
    }

    [Fact]
    public async Task An_old_token_presented_while_its_replacement_is_refreshed_is_reuse()
    {
        var token = await SignInAsync();
        await RotateAsync(token, Now);
        var replacement = await ReplacementOfAsync(token);

        var standings = await OverlapAsync(gate => RotateAsync(replacement, Later, gate), () => RotateAsync(token, Later));

        standings.Should().Be((RefreshTokenStanding.Live, RefreshTokenStanding.Reused));
        (await RowsAsync()).Where(t => t.RevokedAt is null).Should().ContainSingle()
            .Which.RotatedFromId.Should().Be(replacement);
    }

    [Fact]
    public async Task A_replacement_refreshed_while_the_old_token_retires_it_is_retired()
    {
        var token = await SignInAsync();
        await RotateAsync(token, Now);
        var replacement = await ReplacementOfAsync(token);

        var standings = await OverlapAsync(gate => RotateAsync(token, Later, gate), () => RotateAsync(replacement, Later));

        standings.Should().Be((RefreshTokenStanding.AnswerLost, RefreshTokenStanding.Retired));
        (await RowsAsync()).Where(t => t.RevokedAt is null).Should().ContainSingle()
            .Which.RotatedFromId.Should().Be(token);
    }

    [Fact]
    public async Task A_grant_revoked_during_a_retry_waits_for_it_and_neither_deadlocks()
    {
        var token = await SignInAsync();
        await RotateAsync(token, Now);
        await RotateAsync(token, Now);

        var (standing, revoked) = await OverlapAsync(gate => RotateAsync(token, Later, gate), async () =>
        {
            await using var unit = await DbUnitOfWork.OpenForTenantAsync(new SuppliedContextFactory(() => Context()), _tenant);
            await unit.CommitAsync(async ct =>
            {
                await new OAuthGrantRepository(unit).RevokeAsync([_grant], Later, ct);
                await new OAuthTokenRepository(unit).RevokeRefreshTokensOfGrantsAsync([_grant], Later, ct);
                await unit.Context.SaveChangesAsync(ct);
            });
            return true;
        });

        standing.Should().Be(RefreshTokenStanding.AnswerLost);
        revoked.Should().BeTrue();
        await using var db = Context();
        (await db.OAuthGrants.SingleAsync(g => g.Id == _grant)).RevokedAt.Should().Be(Later);
    }

    [Fact]
    public async Task A_sign_out_of_a_replacement_that_a_retry_is_retiring_ends_nothing_and_finds_it_retired()
    {
        var token = await SignInAsync();
        await RotateAsync(token, Now);
        var held = await ReplacementOfAsync(token);

        var (_, signedOut) = await OverlapAsync(
            gate => RotateAsync(token, Later, gate),
            () => Tokens().RevokeRefreshTokenAsync(held, Later, CancellationToken.None));

        signedOut.Should().BeFalse();
        (await Tokens().JudgeRefreshTokenAsync(held, Grace, Later, CancellationToken.None))
            .Should().Be(RefreshTokenStanding.Retired);
    }

    [Fact]
    public async Task A_sign_out_during_a_refresh_of_the_same_token_ends_what_the_refresh_stored()
    {
        var token = await SignInAsync();

        var (standing, signedOut) = await OverlapAsync(
            gate => RotateAsync(token, Now, gate),
            () => Tokens().RevokeRefreshTokenAsync(token, Now, CancellationToken.None));

        standing.Should().Be(RefreshTokenStanding.Live);
        signedOut.Should().BeTrue();
        (await RowsAsync()).Should().OnlyContain(t => t.RevokedAt != null);
        (await RotateAsync(token, Later)).Should().Be(RefreshTokenStanding.SignedOut);
    }
}
