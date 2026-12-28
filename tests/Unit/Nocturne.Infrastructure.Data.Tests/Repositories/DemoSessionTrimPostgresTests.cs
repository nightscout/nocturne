using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Demo;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// The demo subject's session cap, applied by <see cref="EfFirstPartyTokenRepository.CreateAsync"/> on
/// PostgreSQL, where the trim's set-based delete runs and concurrent visitors can contend for the same
/// surplus rows.
/// </summary>
[Trait("Category", "Integration")]
public class DemoSessionTrimPostgresTests(DemoSessionTrimPostgresTests.Database database)
    : IClassFixture<DemoSessionTrimPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("demo_session_trim");

    /// <summary>
    /// Holds every caller at two points until all of them reach it: after the trim has read the
    /// subject's rows, and before the insert is saved. Every caller then trims the same surplus, and
    /// none commits before all have tried.
    /// </summary>
    private sealed class Rendezvous(int parties)
    {
        private readonly Point _afterRead = new(parties);
        private readonly Point _beforeSave = new(parties);

        public Gate Join() => new(this);

        private sealed class Point(int parties)
        {
            private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _arrived;

            public Task ArriveAsync(CancellationToken ct)
            {
                if (Interlocked.Increment(ref _arrived) == parties)
                    _all.TrySetResult();
                return _all.Task.WaitAsync(Eventually.DefaultPatience, ct);
            }
        }

        public sealed class Gate(Rendezvous rendezvous) : IDbCommandInterceptor, ISaveChangesInterceptor
        {
            private int _readPassed;

            public async ValueTask<DbDataReader> ReaderExecutedAsync(
                DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
                CancellationToken cancellationToken = default)
            {
                if (command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                    && command.CommandText.Contains("refresh_tokens", StringComparison.Ordinal)
                    && Interlocked.Exchange(ref _readPassed, 1) == 0)
                {
                    await rendezvous._afterRead.ArriveAsync(cancellationToken);
                }

                return result;
            }

            public async ValueTask<InterceptionResult<int>> SavingChangesAsync(
                DbContextEventData eventData, InterceptionResult<int> result,
                CancellationToken cancellationToken = default)
            {
                await rendezvous._beforeSave.ArriveAsync(cancellationToken);
                return result;
            }
        }
    }

    private SuppliedContextFactory Contexts(params IInterceptor[] interceptors) =>
        new(() => TestContexts.Context(database.AppConnectionString, null, interceptors));

    private EfFirstPartyTokenRepository Tokens(params IInterceptor[] interceptors) =>
        new(Contexts(interceptors));

    private async Task<Guid> SubjectAsync(bool isDemoSubject) =>
        await new SubjectRepository(Contexts(), AccountLinkRoutes.Off, time: TimeProvider.System).CreateAsync(
            new NewSubject($"visitor-{Guid.NewGuid():N}", IsDemoSubject: isDemoSubject), CancellationToken.None);

    /// <summary>Token hashes are unique across the database the test class shares.</summary>
    private static string Hash(Guid subjectId, string label) => $"{subjectId:N}/{label}";

    private async Task SeedAsync(
        Guid subjectId,
        string label,
        DateTime? issuedAt = null,
        DateTime? revokedAt = null,
        DateTime? expiresAt = null,
        Guid? id = null)
    {
        await using var db = TestContexts.Context(database.AppConnectionString);
        db.RefreshTokens.Add(new RefreshTokenEntity
        {
            Id = id ?? Guid.CreateVersion7(),
            TokenHash = Hash(subjectId, label),
            SubjectId = subjectId,
            OidcSessionId = label,
            IssuedAt = issuedAt ?? DateTime.UtcNow,
            ExpiresAt = expiresAt ?? DateTime.UtcNow.AddDays(7),
            RevokedAt = revokedAt,
        });
        await db.SaveChangesAsync();
    }

    private async Task<List<string>> LabelsAsync(Guid subjectId)
    {
        await using var db = TestContexts.Context(database.AppConnectionString);
        var hashes = await db.RefreshTokens.AsNoTracking()
            .Where(t => t.SubjectId == subjectId)
            .Select(t => t.TokenHash)
            .ToListAsync();
        return hashes.Select(h => h[(h.IndexOf('/') + 1)..]).ToList();
    }

    private static RefreshTokenRecord NewRecord(Guid subjectId, string? label = null) => new(
        Id: Guid.CreateVersion7(),
        TokenHash: Hash(subjectId, label ?? Guid.NewGuid().ToString("N")[..16]),
        SubjectId: subjectId,
        OidcSessionId: null,
        DeviceDescription: "demo-visitor",
        IpAddress: null,
        UserAgent: null,
        IssuedAt: DateTime.UtcNow,
        ExpiresAt: DateTime.UtcNow.AddDays(30),
        RevokedAt: null,
        RevokedReason: null,
        ReplacedByTokenId: null,
        LastUsedAt: null);

    [Fact]
    public async Task Visitors_arriving_together_both_get_a_session_when_they_trim_the_same_surplus()
    {
        var demoSubjectId = await SubjectAsync(isDemoSubject: true);
        const int surplus = 5;
        const int seeded = DemoSessionLimits.MaxLiveSessions + surplus;
        var issuedAt = DateTime.UtcNow.AddMinutes(-seeded);
        for (var i = 0; i < seeded; i++)
            await SeedAsync(demoSubjectId, $"seed-{i}", issuedAt: issuedAt.AddMinutes(i));

        var rendezvous = new Rendezvous(parties: 2);
        var first = Tokens(rendezvous.Join()).CreateAsync(NewRecord(demoSubjectId, "first"));
        var second = Tokens(rendezvous.Join()).CreateAsync(NewRecord(demoSubjectId, "second"));

        await FluentActions.Awaiting(() => Task.WhenAll(first, second)).Should().NotThrowAsync(
            "a visitor whose surplus another visitor already deleted has nothing left to delete");

        var surviving = await LabelsAsync(demoSubjectId);
        surviving.Should().Contain(["first", "second"]);
        surviving.Should().NotContain(Enumerable.Range(0, surplus + 1).Select(i => $"seed-{i}"),
            "both trims displaced the same oldest rows");
        surviving.Should().HaveCount(DemoSessionLimits.MaxLiveSessions + 1,
            "each caller left one slot for its own row");

        await Tokens().CreateAsync(NewRecord(demoSubjectId));

        (await LabelsAsync(demoSubjectId)).Should().HaveCount(DemoSessionLimits.MaxLiveSessions,
            "the next caller brings the subject back to the cap");
    }

    [Fact]
    public async Task A_trim_leaves_a_surplus_row_another_transaction_holds_and_does_not_wait_for_it()
    {
        var demoSubjectId = await SubjectAsync(isDemoSubject: true);
        await SeedAsync(demoSubjectId, "held", revokedAt: DateTime.UtcNow.AddMinutes(-5));
        await SeedAsync(demoSubjectId, "free", revokedAt: DateTime.UtcNow.AddMinutes(-5));
        await using var holding = TestContexts.Context(database.AppConnectionString);
        await using var held = await holding.Database.BeginTransactionAsync();
        var heldHash = Hash(demoSubjectId, "held");
        await holding.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM refresh_tokens WHERE token_hash = {heldHash} FOR UPDATE");

        await Tokens().CreateAsync(NewRecord(demoSubjectId, "new")).WaitAsync(Eventually.DefaultPatience);

        (await LabelsAsync(demoSubjectId)).Should().BeEquivalentTo(["held", "new"]);
        await held.RollbackAsync();

        await Tokens().CreateAsync(NewRecord(demoSubjectId, "next"));

        (await LabelsAsync(demoSubjectId)).Should().BeEquivalentTo(["new", "next"], "the next caller trims what was held");
    }

    /// <remarks>
    /// Each refresh holds its own presented token, which is surplus to the other's trim. The contexts do not
    /// retry, so two trims that waited for each other would fail one refresh as a deadlock.
    /// </remarks>
    [Fact]
    public async Task Two_refreshes_whose_tokens_are_surplus_to_each_other_both_finish()
    {
        var demoSubjectId = await SubjectAsync(isDemoSubject: true);
        var issuedAt = DateTime.UtcNow.AddHours(-2);
        var firstId = Guid.CreateVersion7();
        var secondId = Guid.CreateVersion7();
        await SeedAsync(demoSubjectId, "first", issuedAt: issuedAt, id: firstId);
        await SeedAsync(demoSubjectId, "second", issuedAt: issuedAt.AddMinutes(1), id: secondId);
        for (var i = 0; i < DemoSessionLimits.MaxLiveSessions; i++)
            await SeedAsync(demoSubjectId, $"newer-{i}", issuedAt: issuedAt.AddMinutes(i + 2));
        var firstGate = new HoldAfterStatement(BeforeStatement.UpdateOf("refresh_tokens"));
        var secondGate = new HoldAfterStatement(BeforeStatement.UpdateOf("refresh_tokens"));

        var first = Tokens(firstGate).RedeemSessionTokenAsync(firstId, NewRecord(demoSubjectId, "first-next"));
        var second = Tokens(secondGate).RedeemSessionTokenAsync(secondId, NewRecord(demoSubjectId, "second-next"));
        await Task.WhenAll(firstGate.Reached.Task, secondGate.Reached.Task).WaitAsync(Eventually.DefaultPatience);
        firstGate.Release.SetResult();
        secondGate.Release.SetResult();

        (await Task.WhenAll(first, second).WaitAsync(Eventually.DefaultPatience)).Should().Equal(RefreshTokenStanding.Live, RefreshTokenStanding.Live);
        (await LabelsAsync(demoSubjectId)).Should().Contain(["first-next", "second-next"]);
    }

    /// <summary>
    /// Rotation is the path the sign-in-time cap never sees, and it is driven by an anonymous
    /// endpoint with no rate limit of its own, so the cap has to hold here or it holds nowhere.
    /// </summary>
    [Fact]
    public async Task CreateAsync_caps_a_demo_subjects_live_sessions_across_rotation()
    {
        var demoSubjectId = await SubjectAsync(isDemoSubject: true);
        var tokens = Tokens();

        for (var i = 0; i < DemoSessionLimits.MaxLiveSessions + 40; i++)
            await tokens.CreateAsync(NewRecord(demoSubjectId));

        (await LabelsAsync(demoSubjectId)).Should().HaveCount(DemoSessionLimits.MaxLiveSessions,
            "an anonymous account anyone can obtain must not be able to grow the table without bound");
    }

    /// <summary>
    /// Which rows the cap displaces, not just how many survive it. The inverse ordering evicts
    /// whoever just signed in, on every subsequent sign-in, while the oldest rows never leave.
    /// </summary>
    [Fact]
    public async Task CreateAsync_displaces_a_demo_subjects_oldest_sessions_and_keeps_the_newest()
    {
        var demoSubjectId = await SubjectAsync(isDemoSubject: true);

        const int seeded = DemoSessionLimits.MaxLiveSessions + 5;
        var issuedAt = DateTime.UtcNow.AddMinutes(-seeded);
        for (var i = 0; i < seeded; i++)
            await SeedAsync(demoSubjectId, $"seed-{i}", issuedAt: issuedAt.AddMinutes(i));

        await Tokens().CreateAsync(NewRecord(demoSubjectId));

        var surviving = (await LabelsAsync(demoSubjectId)).Where(h => h.StartsWith("seed-")).ToList();

        // 5 + 1 seeded rows go: the cap, less the slot the new row takes.
        var expected = Enumerable
            .Range(seeded - (DemoSessionLimits.MaxLiveSessions - 1), DemoSessionLimits.MaxLiveSessions - 1)
            .Select(i => $"seed-{i}");

        surviving.Should().BeEquivalentTo(expected,
            "the cap displaces the oldest sessions and keeps the newest");
    }

    /// <summary>
    /// Visitors arriving together are issued rows in the same instant, so which of them the cap
    /// displaces must not be left to the provider. The token id settles it.
    /// </summary>
    /// <remarks>
    /// PostgreSQL leaves the order of tied rows unspecified, so this pins the tiebreaker rather than
    /// proving its absence fails.
    /// </remarks>
    [Fact]
    public async Task CreateAsync_breaks_a_demo_subjects_issued_at_tie_by_token_id()
    {
        var demoSubjectId = await SubjectAsync(isDemoSubject: true);

        var tied = DateTime.UtcNow.AddHours(-1);
        await SeedAsync(demoSubjectId, "tie-low", issuedAt: tied,
            id: Guid.Parse("11111111-1111-1111-1111-111111111110"));
        await SeedAsync(demoSubjectId, "tie-high", issuedAt: tied,
            id: Guid.Parse("11111111-1111-1111-1111-111111111111"));

        // The rest of the cap is strictly newer, so the tied pair is the boundary and exactly one of
        // the two has to go.
        for (var i = 0; i < DemoSessionLimits.MaxLiveSessions - 2; i++)
            await SeedAsync(demoSubjectId, $"newer-{i}", issuedAt: tied.AddMinutes(i + 1));

        await Tokens().CreateAsync(NewRecord(demoSubjectId));

        var surviving = await LabelsAsync(demoSubjectId);
        surviving.Should().Contain("tie-high", "the higher id sorts first and is kept");
        surviving.Should().NotContain("tie-low", "the lower id is the one the tiebreaker displaces");
    }

    [Fact]
    public async Task CreateAsync_clears_a_demo_subjects_dead_rows_before_displacing_live_ones()
    {
        var demoSubjectId = await SubjectAsync(isDemoSubject: true);
        await SeedAsync(demoSubjectId, "live", issuedAt: DateTime.UtcNow.AddDays(-30));
        await SeedAsync(demoSubjectId, "revoked", revokedAt: DateTime.UtcNow.AddMinutes(-1));
        await SeedAsync(demoSubjectId, "expired", expiresAt: DateTime.UtcNow.AddMinutes(-1));

        await Tokens().CreateAsync(NewRecord(demoSubjectId, "new"));

        (await LabelsAsync(demoSubjectId)).Should().BeEquivalentTo(["live", "new"],
            "the oldest live session is only displaced once nothing dead is left to clear");
    }
}
