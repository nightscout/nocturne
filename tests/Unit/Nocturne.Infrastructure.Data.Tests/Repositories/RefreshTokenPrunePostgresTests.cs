using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// <see cref="EfFirstPartyTokenRepository.PruneExpiredAsync"/> and
/// <see cref="EfFirstPartyTokenRepository.ClearExpiredClientDetailsAsync"/> on PostgreSQL as the runtime
/// role: which tokens go, how many at a time, and what is left of the others.
/// </summary>
[Trait("Category", "Integration")]
public class RefreshTokenPrunePostgresTests(RefreshTokenPrunePostgresTests.Database database)
    : IClassFixture<RefreshTokenPrunePostgresTests.Database>, IAsyncLifetime
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static readonly DateTime Now = DateTime.UtcNow;

    private static readonly DateTime Cutoff = Now.AddDays(-30);

    public sealed class Database() : MigratedDatabase("refresh_token_prune");

    /// <summary>A prune reads every subject's tokens, so each test starts with none.</summary>
    public async Task InitializeAsync()
    {
        await using var db = Context();
        await db.RefreshTokens.ExecuteDeleteAsync(Ct);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private NocturneDbContext Context() => TestContexts.Context(database.AppConnectionString);

    private EfFirstPartyTokenRepository Tokens() => new(new SuppliedContextFactory(Context));

    private async Task<Guid> SubjectAsync(bool signedIn = true)
    {
        var subjects = new SubjectRepository(new SuppliedContextFactory(Context), AccountLinkRoutes.Off, time: TimeProvider.System);
        var subject = await subjects.CreateAsync(new NewSubject($"prune-{Guid.NewGuid():N}"), Ct);
        if (signedIn)
            await subjects.UpdateAsync(subject, new SubjectEdit(LastLoginAt: Now.AddDays(-90)), Ct);
        return subject;
    }

    private sealed record ClientDetails(string? Address, string? UserAgent, string? Device);

    private static readonly ClientDetails NoDetails = new(null, null, null);

    private static readonly ClientDetails AllDetails = new("192.0.2.1", "Test browser", "Test device");

    private async Task<Guid> TokenAsync(
        Guid subjectId, DateTime expiresAt, DateTime? revokedAt = null, Guid? replacedBy = null,
        ClientDetails? details = null)
    {
        var id = Guid.CreateVersion7();
        var client = details ?? AllDetails;
        await using var db = Context();
        db.RefreshTokens.Add(new RefreshTokenEntity
        {
            Id = id,
            TokenHash = id.ToString("N"),
            SubjectId = subjectId,
            OidcSessionId = "session",
            IssuedAt = expiresAt.AddDays(-7),
            ExpiresAt = expiresAt,
            RevokedAt = revokedAt,
            ReplacedByTokenId = replacedBy,
            IpAddress = client.Address,
            UserAgent = client.UserAgent,
            DeviceDescription = client.Device,
        });
        await db.SaveChangesAsync(Ct);
        return id;
    }

    private async Task<List<Guid>> LeftAsync()
    {
        await using var db = Context();
        return await db.RefreshTokens.Select(t => t.Id).ToListAsync(Ct);
    }

    [Fact]
    public async Task A_live_session_and_a_token_expired_after_the_cutoff_stay()
    {
        var subject = await SubjectAsync();
        var live = await TokenAsync(subject, Now.AddDays(7));
        var expiredLately = await TokenAsync(subject, Cutoff.AddDays(1));
        await TokenAsync(subject, Cutoff.AddDays(-1));
        await TokenAsync(subject, Cutoff.AddDays(-1), revokedAt: Cutoff.AddDays(-2));

        (await Tokens().PruneExpiredAsync(Cutoff, batchSize: 100, Ct)).Should().Be(2);

        (await LeftAsync()).Should().BeEquivalentTo([live, expiredLately]);
    }

    [Fact]
    public async Task A_token_rotated_before_the_cutoff_stays_until_it_has_expired_too()
    {
        var subject = await SubjectAsync();
        var successor = await TokenAsync(subject, Now.AddDays(60));
        var rotated = await TokenAsync(subject, Now.AddDays(1), revokedAt: Cutoff.AddDays(-20), replacedBy: successor);

        (await Tokens().PruneExpiredAsync(Cutoff, batchSize: 100, Ct)).Should().Be(0);

        (await Tokens().FindByHashAsync(rotated.ToString("N"), Ct))!.ReplacedByTokenId.Should().Be(successor);
    }

    [Fact]
    public async Task A_batch_takes_the_oldest_tokens_of_every_subject_up_to_its_size()
    {
        var (first, second) = (await SubjectAsync(), await SubjectAsync());
        var newest = await TokenAsync(first, Cutoff.AddDays(-1));
        await TokenAsync(second, Cutoff.AddDays(-5));
        var middle = await TokenAsync(second, Cutoff.AddDays(-3));
        await TokenAsync(first, Cutoff.AddDays(-4));
        var older = await TokenAsync(first, Cutoff.AddDays(-2));

        (await Tokens().PruneExpiredAsync(Cutoff, batchSize: 2, Ct)).Should().Be(2);
        (await LeftAsync()).Should().BeEquivalentTo([middle, older, newest]);

        (await Tokens().PruneExpiredAsync(Cutoff, batchSize: 2, Ct)).Should().Be(2);
        (await LeftAsync()).Should().Equal(newest);

        (await Tokens().PruneExpiredAsync(Cutoff, batchSize: 2, Ct)).Should().Be(1);
        (await LeftAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_token_another_transaction_holds_is_skipped_and_not_waited_for()
    {
        var subject = await SubjectAsync();
        var held = await TokenAsync(subject, Cutoff.AddDays(-2));
        await TokenAsync(subject, Cutoff.AddDays(-1));
        await using (var holding = Context())
        {
            await using var transaction = await holding.Database.BeginTransactionAsync(Ct);
            await holding.Database.ExecuteSqlAsync($"SELECT 1 FROM refresh_tokens WHERE id = {held} FOR UPDATE", Ct);

            (await Tokens().PruneExpiredAsync(Cutoff, batchSize: 1, Ct).WaitAsync(Eventually.DefaultPatience)).Should().Be(1);

            (await LeftAsync()).Should().Equal(held);
        }

        (await Tokens().PruneExpiredAsync(Cutoff, batchSize: 1, Ct)).Should().Be(1);
    }

    [Fact]
    public async Task Of_every_session_of_a_subject_with_no_recorded_login_the_one_token_that_expired_last_stays()
    {
        var subject = await SubjectAsync(signedIn: false);
        var (tied, alsoTied) = (await TokenAsync(subject, Cutoff.AddDays(-1)), await TokenAsync(subject, Cutoff.AddDays(-1)));
        await TokenAsync(subject, Cutoff.AddDays(-2), revokedAt: Cutoff.AddDays(-3), replacedBy: tied);
        await TokenAsync(subject, Cutoff.AddDays(-4));
        var other = await SubjectAsync(signedIn: false);
        var others = await TokenAsync(other, Cutoff.AddDays(-9));

        (await Tokens().PruneExpiredAsync(Cutoff, batchSize: 100, Ct)).Should().Be(3);
        (await Tokens().PruneExpiredAsync(Cutoff, batchSize: 100, Ct)).Should().Be(0);

        var left = await LeftAsync();
        left.Should().HaveCount(2).And.Contain(others);
        left.Should().ContainSingle(id => id == tied || id == alsoTied);
    }

    [Fact]
    public async Task An_expired_token_goes_when_a_subject_with_no_recorded_login_has_a_later_one()
    {
        var subject = await SubjectAsync(signedIn: false);
        var live = await TokenAsync(subject, Now.AddDays(7));
        await TokenAsync(subject, Cutoff.AddDays(-1));

        (await Tokens().PruneExpiredAsync(Cutoff, batchSize: 100, Ct)).Should().Be(1);

        (await LeftAsync()).Should().Equal(live);
    }

    [Fact]
    public async Task Prunes_at_once_leave_a_subject_with_no_recorded_login_its_one_token()
    {
        var subject = await SubjectAsync(signedIn: false);
        for (var day = 1; day <= 20; day++)
            await TokenAsync(subject, Cutoff.AddDays(-day));

        var deleted = await Task.WhenAll(
            Enumerable.Range(0, 4).Select(_ => Task.Run(() => Tokens().PruneExpiredAsync(Cutoff, batchSize: 100, Ct))))
            .WaitAsync(Eventually.DefaultPatience);
        var rest = await Tokens().PruneExpiredAsync(Cutoff, batchSize: 100, Ct);

        (deleted.Sum() + rest).Should().Be(19);
        (await LeftAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task A_kept_token_loses_its_client_details_and_one_that_expired_lately_or_is_held_does_not()
    {
        var kept = await TokenAsync(await SubjectAsync(signedIn: false), Cutoff.AddDays(-1));
        var held = await TokenAsync(await SubjectAsync(signedIn: false), Cutoff.AddDays(-1));
        var expiredLately = await TokenAsync(await SubjectAsync(), Cutoff.AddDays(1));

        await using (var holding = Context())
        {
            await using var transaction = await holding.Database.BeginTransactionAsync(Ct);
            await holding.Database.ExecuteSqlAsync($"SELECT 1 FROM refresh_tokens WHERE id = {held} FOR UPDATE", Ct);

            (await Tokens().ClearExpiredClientDetailsAsync(Cutoff, Ct).WaitAsync(Eventually.DefaultPatience)).Should().Be(1);
        }

        (await ClientDetailsAsync(kept)).Should().Be(NoDetails);
        (await ClientDetailsAsync(held)).Should().Be(AllDetails);
        (await ClientDetailsAsync(expiredLately)).Should().Be(AllDetails);

        (await Tokens().ClearExpiredClientDetailsAsync(Cutoff, Ct)).Should().Be(1);
        (await Tokens().ClearExpiredClientDetailsAsync(Cutoff, Ct)).Should().Be(0);
    }

    [Theory]
    [InlineData("192.0.2.1", null, null)]
    [InlineData(null, "Test browser", null)]
    [InlineData(null, null, "Test device")]
    public async Task A_kept_token_that_holds_one_client_detail_loses_it(string? address, string? userAgent, string? device)
    {
        var kept = await TokenAsync(
            await SubjectAsync(signedIn: false), Cutoff.AddDays(-1), details: new(address, userAgent, device));

        (await Tokens().ClearExpiredClientDetailsAsync(Cutoff, Ct)).Should().Be(1);

        (await ClientDetailsAsync(kept)).Should().Be(NoDetails);
    }

    private async Task<ClientDetails> ClientDetailsAsync(Guid token)
    {
        await using var db = Context();
        var row = await db.RefreshTokens.AsNoTracking().SingleAsync(t => t.Id == token, Ct);
        return new(row.IpAddress, row.UserAgent, row.DeviceDescription);
    }

    [Fact]
    public async Task An_audit_row_that_names_a_pruned_token_is_kept_without_it()
    {
        var subject = await SubjectAsync();
        var token = await TokenAsync(subject, Cutoff.AddDays(-1));
        var audit = Guid.CreateVersion7();
        await using (var db = Context())
        {
            db.AuthAuditLog.Add(new AuthAuditLogEntity
            {
                Id = audit,
                EventType = AuthAuditEventType.Login,
                TargetSubjectId = subject,
                RefreshTokenId = token,
            });
            await db.SaveChangesAsync(Ct);
        }

        (await Tokens().PruneExpiredAsync(Cutoff, batchSize: 100, Ct)).Should().Be(1);

        await using var check = Context();
        var row = await check.AuthAuditLog.AsNoTracking().SingleAsync(a => a.Id == audit, Ct);
        row.TargetSubjectId.Should().Be(subject);
        row.RefreshTokenId.Should().BeNull();
    }
}
