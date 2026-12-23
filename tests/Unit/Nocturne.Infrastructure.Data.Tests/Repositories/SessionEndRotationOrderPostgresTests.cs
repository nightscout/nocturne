using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// The end of a subject's sessions and a refresh of one of them, on PostgreSQL as the runtime role, in
/// each order and at once (<see cref="MembershipLock"/>). The contexts do not retry, so a deadlock fails
/// the test.
/// </summary>
[Trait("Category", "Integration")]
public class SessionEndRotationOrderPostgresTests(SessionEndRotationOrderPostgresTests.Database database)
    : IClassFixture<SessionEndRotationOrderPostgresTests.Database>
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    public sealed class Database() : MigratedDatabase("session_end_rotation_order");

    public enum End
    {
        All,
        One,
        Others,
    }

    private const string Refreshed = "refreshed";
    private const string Current = "current";

    private SuppliedContextFactory Contexts(params IInterceptor[] interceptors) =>
        new(() => TestContexts.Context(database.AppConnectionString, null, interceptors));

    private EfFirstPartyTokenRepository Tokens(params IInterceptor[] interceptors) => new(Contexts(interceptors));

    private Task<Guid> SubjectAsync() =>
        new SubjectRepository(Contexts(), AccountLinkRoutes.Off, time: TimeProvider.System)
            .CreateAsync(new NewSubject($"sessions-{Guid.NewGuid():N}"), Ct);

    /// <summary>One with a last login: a prune keeps the unreplaced tokens of a subject that has none.</summary>
    private async Task<Guid> SignedInSubjectAsync()
    {
        var subjectId = await SubjectAsync();
        await new SubjectRepository(Contexts(), AccountLinkRoutes.Off, time: TimeProvider.System)
            .UpdateAsync(subjectId, new SubjectEdit(LastLoginAt: DateTime.UtcNow), Ct);
        return subjectId;
    }

    private static RefreshTokenRecord Token(Guid subjectId, string sessionId) => new(
        Id: Guid.CreateVersion7(),
        TokenHash: Guid.NewGuid().ToString("N"),
        SubjectId: subjectId,
        OidcSessionId: sessionId,
        DeviceDescription: null,
        IpAddress: null,
        UserAgent: null,
        IssuedAt: DateTime.UtcNow,
        ExpiresAt: DateTime.UtcNow.AddDays(7),
        RevokedAt: null,
        RevokedReason: null,
        ReplacedByTokenId: null,
        LastUsedAt: null);

    private async Task<RefreshTokenRecord> SignInAsync(Guid subjectId, string sessionId)
    {
        var token = Token(subjectId, sessionId);
        await Tokens().CreateAsync(token);
        return token;
    }

    private static async Task<int> EndAsync(EfFirstPartyTokenRepository tokens, End end, Guid subjectId) => end switch
    {
        End.All => await tokens.RevokeAllForSubjectAsync(subjectId, "Ended"),
        End.One => await tokens.RevokeSessionForSubjectAsync(subjectId, Refreshed, "Ended"),
        End.Others => (await tokens.EndOthersForSubjectAsync(subjectId, Current, null, "Ended")).Tokens,
        _ => throw new ArgumentOutOfRangeException(nameof(end)),
    };

    private Task<bool> IsLiveAsync(Guid subjectId, string sessionId) =>
        Tokens().HasLiveSessionAsync(subjectId, sessionId, DateTime.UtcNow);

    private async Task<List<RefreshTokenEntity>> RowsAsync(Guid subjectId)
    {
        await using var db = TestContexts.Context(database.AppConnectionString);
        return await db.RefreshTokens.AsNoTracking().Where(t => t.SubjectId == subjectId).ToListAsync(Ct);
    }

    /// <summary>Holds a transaction at the point where it is about to write a row of <paramref name="table"/>.</summary>
    private static (BeforeStatement Interceptor, TaskCompletionSource Reached, TaskCompletionSource Release) HoldBeforeWriteOf(string table)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interceptor = new BeforeStatement(
            BeforeStatement.WriteOf(table),
            times: 1,
            () =>
            {
                reached.TrySetResult();
                return release.Task.WaitAsync(Eventually.DefaultPatience);
            },
            readers: true);
        return (interceptor, reached, release);
    }

    [Theory]
    [InlineData(End.All)]
    [InlineData(End.One)]
    [InlineData(End.Others)]
    public async Task An_end_that_starts_during_a_refresh_ends_the_token_the_refresh_stored(End end)
    {
        var subjectId = await SubjectAsync();
        var presented = await SignInAsync(subjectId, Refreshed);
        if (end == End.Others)
            await SignInAsync(subjectId, Current);
        var gate = new HoldAfterStatement(BeforeStatement.UpdateOf("refresh_tokens"));

        var refresh = Tokens(gate).RedeemSessionTokenAsync(presented.Id, Token(subjectId, Refreshed));
        await gate.Reached.Task.WaitAsync(Eventually.DefaultPatience);
        var ending = EndAsync(Tokens(), end, subjectId);
        await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, ending);
        gate.Release.SetResult();

        (await refresh.WaitAsync(Eventually.DefaultPatience)).Should().Be(RefreshTokenStanding.Live);
        (await ending.WaitAsync(Eventually.DefaultPatience)).Should().Be(1);
        (await IsLiveAsync(subjectId, Refreshed)).Should().BeFalse();
        (await IsLiveAsync(subjectId, Current)).Should().Be(end == End.Others);
    }

    [Theory]
    [InlineData(End.All)]
    [InlineData(End.One)]
    [InlineData(End.Others)]
    public async Task A_refresh_that_starts_during_an_end_stores_no_token(End end)
    {
        var subjectId = await SubjectAsync();
        var presented = await SignInAsync(subjectId, Refreshed);
        if (end == End.Others)
            await SignInAsync(subjectId, Current);
        var (hold, reached, release) = HoldBeforeWriteOf("refresh_tokens");

        var ending = EndAsync(Tokens(hold), end, subjectId);
        await reached.Task.WaitAsync(Eventually.DefaultPatience);
        var successor = Token(subjectId, Refreshed);
        var refresh = Tokens().RedeemSessionTokenAsync(presented.Id, successor);
        await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, refresh);
        release.SetResult();

        (await ending.WaitAsync(Eventually.DefaultPatience)).Should().Be(1);
        (await refresh.WaitAsync(Eventually.DefaultPatience)).Should().Be(RefreshTokenStanding.SignedOut);
        var rows = await RowsAsync(subjectId);
        rows.Should().NotContain(t => t.Id == successor.Id);
        var ended = rows.Single(t => t.Id == presented.Id);
        ended.RevokedReason.Should().Be("Ended");
        ended.ReplacedByTokenId.Should().BeNull("the refresh reads as one of a revoked token, not as reuse");
        (await IsLiveAsync(subjectId, Current)).Should().Be(end == End.Others);
    }

    [Theory]
    [InlineData(End.All)]
    [InlineData(End.One)]
    [InlineData(End.Others)]
    public async Task An_end_that_starts_during_a_sign_in_ends_that_session(End end)
    {
        var subjectId = await SubjectAsync();
        if (end == End.Others)
            await SignInAsync(subjectId, Current);
        await using var signIn = TestContexts.Context(database.AppConnectionString);
        await using var uncommitted = await signIn.Database.BeginTransactionAsync(Ct);
        signIn.RefreshTokens.Add(new RefreshTokenEntity
        {
            Id = Guid.CreateVersion7(),
            TokenHash = Guid.NewGuid().ToString("N"),
            SubjectId = subjectId,
            OidcSessionId = Refreshed,
            IssuedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(7),
        });
        await signIn.SaveChangesAsync(Ct);

        var ending = EndAsync(Tokens(), end, subjectId);
        await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, ending);
        await uncommitted.CommitAsync(Ct);

        (await ending.WaitAsync(Eventually.DefaultPatience)).Should().Be(1);
        (await IsLiveAsync(subjectId, Refreshed)).Should().BeFalse();
        (await IsLiveAsync(subjectId, Current)).Should().Be(end == End.Others);
    }

    [Fact]
    public async Task A_sign_in_that_waits_for_an_end_or_follows_it_stays_live()
    {
        var subjectId = await SubjectAsync();
        await SignInAsync(subjectId, "before");
        var (hold, reached, release) = HoldBeforeWriteOf("refresh_tokens");

        var ending = Tokens(hold).RevokeAllForSubjectAsync(subjectId, "Ended");
        await reached.Task.WaitAsync(Eventually.DefaultPatience);
        var signIn = SignInAsync(subjectId, "waited");
        await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, signIn);
        release.SetResult();
        await ending.WaitAsync(Eventually.DefaultPatience);
        await signIn.WaitAsync(Eventually.DefaultPatience);
        await SignInAsync(subjectId, "after");

        (await IsLiveAsync(subjectId, "before")).Should().BeFalse();
        (await IsLiveAsync(subjectId, "waited")).Should().BeTrue();
        (await IsLiveAsync(subjectId, "after")).Should().BeTrue();
    }

    [Fact]
    public async Task Refreshes_and_ends_at_once_all_finish_and_leave_no_session_live()
    {
        for (var round = 0; round < 20; round++)
        {
            var subjectId = await SubjectAsync();
            var work = new List<Func<Task>>
            {
                () => Tokens().RevokeAllForSubjectAsync(subjectId, "Ended"),
                () => Tokens().RevokeAllForSubjectAsync(subjectId, "Ended"),
            };
            for (var session = 0; session < 4; session++)
            {
                var sessionId = $"session-{session}";
                var presented = await SignInAsync(subjectId, sessionId);
                work.Add(() => Tokens().RedeemSessionTokenAsync(presented.Id, Token(subjectId, sessionId)));
            }

            await Task.WhenAll(work.Select(each => Task.Run(each))).WaitAsync(Eventually.DefaultPatience);

            (await RowsAsync(subjectId)).Should().OnlyContain(t => t.RevokedAt != null);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_refresh_and_the_account_deletion_at_once_both_finish(bool refreshFirst)
    {
        var subjectId = await SubjectAsync();
        var presented = await SignInAsync(subjectId, Refreshed);
        Task<RefreshTokenStanding> refresh;
        Task<SubjectChange> deletion;
        if (refreshFirst)
        {
            var gate = new HoldAfterStatement(BeforeStatement.UpdateOf("refresh_tokens"));
            refresh = Tokens(gate).RedeemSessionTokenAsync(presented.Id, Token(subjectId, Refreshed));
            await gate.Reached.Task.WaitAsync(Eventually.DefaultPatience);
            deletion = SubjectDeletions.DeleteAsync(Contexts(), AccountLinkRoutes.Off, subjectId, Ct);
            await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, deletion);
            gate.Release.SetResult();
        }
        else
        {
            var (hold, reached, release) = HoldBeforeWriteOf("subjects");
            deletion = SubjectDeletions.DeleteAsync(Contexts(hold), AccountLinkRoutes.Off, subjectId, Ct);
            await reached.Task.WaitAsync(Eventually.DefaultPatience);
            refresh = Tokens().RedeemSessionTokenAsync(presented.Id, Token(subjectId, Refreshed));
            await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, refresh);
            release.SetResult();
        }

        (await refresh.WaitAsync(Eventually.DefaultPatience)).Should().Be(refreshFirst ? RefreshTokenStanding.Live : RefreshTokenStanding.SignedOut);
        (await deletion.WaitAsync(Eventually.DefaultPatience)).Should().BeOfType<SubjectChange.Changed>();
        (await RowsAsync(subjectId)).Should().BeEmpty();
    }

    /// <summary>Older than every other token of the class's database, so a prune at this cutoff takes only its own rows.</summary>
    private static readonly DateTime PruneCutoff = new(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private async Task<RefreshTokenRecord> PrunableAsync(Guid subjectId)
    {
        var token = Token(subjectId, Refreshed) with { ExpiresAt = PruneCutoff.AddDays(-1) };
        await Tokens().CreateAsync(token);
        return token;
    }

    [Fact]
    public async Task A_prune_leaves_a_token_another_transaction_holds_and_does_not_wait_for_it()
    {
        var subjectId = await SignedInSubjectAsync();
        var held = await PrunableAsync(subjectId);
        await PrunableAsync(subjectId);
        await using (var holding = TestContexts.Context(database.AppConnectionString))
        {
            await using var transaction = await holding.Database.BeginTransactionAsync(Ct);
            await holding.Database.ExecuteSqlAsync($"SELECT 1 FROM refresh_tokens WHERE id = {held.Id} FOR UPDATE", Ct);

            (await Tokens().PruneExpiredAsync(PruneCutoff, batchSize: 100, Ct).WaitAsync(Eventually.DefaultPatience)).Should().Be(1);

            (await RowsAsync(subjectId)).Should().ContainSingle().Which.Id.Should().Be(held.Id);
            await transaction.RollbackAsync(Ct);
        }

        (await Tokens().PruneExpiredAsync(PruneCutoff, batchSize: 100, Ct)).Should().Be(1);
        (await RowsAsync(subjectId)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_prune_during_an_end_does_not_delete_a_token_the_end_has_read()
    {
        var subjectId = await SignedInSubjectAsync();
        var token = await PrunableAsync(subjectId);
        var (hold, reached, release) = HoldBeforeWriteOf("refresh_tokens");

        var ending = Tokens(hold).RevokeAllForSubjectAsync(subjectId, "Ended");
        await reached.Task.WaitAsync(Eventually.DefaultPatience);
        var pruned = await Tokens().PruneExpiredAsync(PruneCutoff, batchSize: 100, Ct).WaitAsync(Eventually.DefaultPatience);
        release.SetResult();

        pruned.Should().Be(0);
        (await ending.WaitAsync(Eventually.DefaultPatience)).Should().Be(1);
        (await RowsAsync(subjectId)).Should().ContainSingle(t => t.Id == token.Id && t.RevokedReason == "Ended");
        (await Tokens().PruneExpiredAsync(PruneCutoff, batchSize: 100, Ct)).Should().Be(1);
    }

    [Fact]
    public async Task An_end_that_waits_for_the_delete_of_one_token_ends_the_others()
    {
        var subjectId = await SubjectAsync();
        var deleted = await SignInAsync(subjectId, "deleted");
        await SignInAsync(subjectId, "kept");
        await using var deleting = TestContexts.Context(database.AppConnectionString);
        await using var uncommitted = await deleting.Database.BeginTransactionAsync(Ct);
        await deleting.RefreshTokens.Where(t => t.Id == deleted.Id).ExecuteDeleteAsync(Ct);

        var ending = Tokens().RevokeAllForSubjectAsync(subjectId, "Ended");
        await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, ending);
        await uncommitted.CommitAsync(Ct);

        (await ending.WaitAsync(Eventually.DefaultPatience)).Should().Be(1);
        (await IsLiveAsync(subjectId, "kept")).Should().BeFalse();
    }

    /// <summary>A token rotated longer ago than the grace, and the replacement nobody used.</summary>
    private async Task<(RefreshTokenRecord Presented, RefreshTokenRecord Unused)> LostAnswerAsync(Guid subjectId)
    {
        var presented = await SignInAsync(subjectId, Refreshed);
        var unused = Token(subjectId, Refreshed);
        (await Tokens().RedeemSessionTokenAsync(presented.Id, unused)).Should().Be(RefreshTokenStanding.Live);
        await using var db = TestContexts.Context(database.AppConnectionString);
        await db.RefreshTokens.Where(t => t.Id == presented.Id).ExecuteUpdateAsync(
            s => s.SetProperty(t => t.RevokedAt, DateTime.UtcNow - RefreshTokenRotation.GracePeriod * 2), Ct);
        return (presented, unused);
    }

    /// <summary>Redeems <paramref name="second"/> while the redemption of <paramref name="first"/> has written and not committed.</summary>
    private async Task<(RefreshTokenStanding First, RefreshTokenStanding Second)> OverlapAsync(
        Guid subjectId, RefreshTokenRecord first, RefreshTokenRecord second)
    {
        var gate = new HoldAfterStatement(BeforeStatement.UpdateOf("refresh_tokens"));
        var firstRun = Tokens(gate).RedeemSessionTokenAsync(first.Id, Token(subjectId, Refreshed));
        await gate.Reached.Task.WaitAsync(Eventually.DefaultPatience);
        var secondRun = Tokens().RedeemSessionTokenAsync(second.Id, Token(subjectId, Refreshed));
        await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, secondRun);
        gate.Release.SetResult();
        return (await firstRun.WaitAsync(Eventually.DefaultPatience), await secondRun.WaitAsync(Eventually.DefaultPatience));
    }

    [Fact]
    public async Task Two_retries_of_one_lost_answer_at_once_store_one_replacement()
    {
        var subjectId = await SubjectAsync();
        var (presented, unused) = await LostAnswerAsync(subjectId);

        (await OverlapAsync(subjectId, presented, presented))
            .Should().Be((RefreshTokenStanding.AnswerLost, RefreshTokenStanding.Concurrent));

        (await RowsAsync(subjectId)).Where(t => t.RevokedAt is null).Should().ContainSingle()
            .Which.Id.Should().NotBe(unused.Id);
    }

    [Fact]
    public async Task An_old_token_presented_while_its_replacement_is_refreshed_is_reuse()
    {
        var subjectId = await SubjectAsync();
        var (presented, unused) = await LostAnswerAsync(subjectId);

        (await OverlapAsync(subjectId, unused, presented))
            .Should().Be((RefreshTokenStanding.Live, RefreshTokenStanding.Reused));
    }

    [Fact]
    public async Task A_replacement_refreshed_while_the_old_token_retires_it_is_retired()
    {
        var subjectId = await SubjectAsync();
        var (presented, unused) = await LostAnswerAsync(subjectId);

        (await OverlapAsync(subjectId, presented, unused))
            .Should().Be((RefreshTokenStanding.AnswerLost, RefreshTokenStanding.Retired));

        (await RowsAsync(subjectId)).Should().ContainSingle(t => t.RevokedAt == null);
    }

    [Fact]
    public async Task An_end_during_a_retry_of_a_lost_answer_ends_what_the_retry_stored()
    {
        var subjectId = await SubjectAsync();
        var (presented, _) = await LostAnswerAsync(subjectId);
        var gate = new HoldAfterStatement(BeforeStatement.UpdateOf("refresh_tokens"));

        var retry = Tokens(gate).RedeemSessionTokenAsync(presented.Id, Token(subjectId, Refreshed));
        await gate.Reached.Task.WaitAsync(Eventually.DefaultPatience);
        var ending = EndAsync(Tokens(), End.One, subjectId);
        await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, ending);
        gate.Release.SetResult();

        (await retry.WaitAsync(Eventually.DefaultPatience)).Should().Be(RefreshTokenStanding.AnswerLost);
        (await ending.WaitAsync(Eventually.DefaultPatience)).Should().Be(1);
        (await RowsAsync(subjectId)).Should().OnlyContain(t => t.RevokedAt != null);
    }

    [Fact]
    public async Task A_refresh_reads_the_subject_once_in_the_statement_that_locks_it()
    {
        var subjectId = await SubjectAsync();
        var presented = await SignInAsync(subjectId, Refreshed);
        var statements = new StatementRecorder();

        (await Tokens(statements).RedeemSessionTokenAsync(presented.Id, Token(subjectId, Refreshed))).Should().Be(RefreshTokenStanding.Live);

        statements.All.Where(s => s.Contains("FROM subjects")).Should().ContainSingle()
            .Which.Should().Contain("FOR KEY SHARE");
    }
}
