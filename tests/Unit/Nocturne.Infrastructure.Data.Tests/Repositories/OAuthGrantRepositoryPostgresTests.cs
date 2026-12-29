using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// The pinned reads of <see cref="OAuthGrantRepository"/> on PostgreSQL under the runtime role and
/// Row Level Security: a handler whose scope reads as another tenant, or as no one, reaches the
/// grant of the tenant it pins and nothing of any other, with the membership joined under the
/// <c>subject_pin</c> policy; a revoke on a unit of work lands the grant with its tokens; and a credential
/// a member made ends no later than their membership, read under their row and membership lock.
/// </summary>
[Trait("Category", "Integration")]
public class OAuthGrantRepositoryPostgresTests(OAuthGrantRepositoryPostgresTests.Database database)
    : IClassFixture<OAuthGrantRepositoryPostgresTests.Database>
{
    private static readonly DateTime Now = new(2026, 10, 31, 9, 0, 0, DateTimeKind.Utc);

    public sealed class Database() : MigratedDatabase("oauth_grant_repo");

    private NocturneDbContext Context(Guid tenant) => Context(tenant, null);

    private NocturneDbContext Context(Guid tenant, StatementRecorder? recorder) =>
        TestContexts.Context(
            database.AppConnectionString, tenant, npgsql: TestContexts.RetryingBriefly,
            interceptors: recorder is null ? [] : [recorder]);

    private sealed record Seeded(Guid Tenant, Guid Subject, Guid Grant, string TokenHash);

    /// <summary>A tenant with a member holding one live direct grant.</summary>
    private async Task<Seeded> SeedTenantAsync(string slug)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"{slug}-{tenant:N}", "oauth-grant-test");
        }

        var subject = Guid.CreateVersion7();
        await using (var db = Context(tenant))
        {
            db.Subjects.Add(new SubjectEntity { Id = subject, Name = slug });
            db.TenantMembers.Add(new TenantMemberEntity
            {
                Id = Guid.CreateVersion7(), TenantId = tenant, SubjectId = subject, DirectPermissions = [Scope.GlucoseRead],
            });
            await db.SaveChangesAsync();
        }

        var hash = $"{slug}-{tenant:N}";
        var grant = await new OAuthGrantRepository(new SuppliedContextFactory(() => Context(tenant))).CreateAsync(
            new NewOAuthGrant(null, subject, OAuthGrantTypes.Direct, [Scope.GlucoseRead], slug, hash, null, null, false),
            CancellationToken.None);
        return new Seeded(tenant, subject, grant, hash);
    }

    [Fact]
    public async Task PinnedToATenant_ReadsItsGrantWithTheMembershipAndNoOtherTenants()
    {
        var a = await SeedTenantAsync("a");
        var b = await SeedTenantAsync("b");
        var readingAsB = new OAuthGrantRepository(new SuppliedContextFactory(() => Context(b.Tenant)));
        var readingAsNoOne = new OAuthGrantRepository(new SuppliedContextFactory(() => Context(Guid.Empty)));

        var found = await readingAsB.FindLiveDirectGrantAsync(
            a.Tenant, new DirectGrantLookup.ByTokenHash([a.TokenHash]), Now, CancellationToken.None);
        found!.Grant.Id.Should().Be(a.Grant);
        found.Membership!.Access.EffectivePermissions.Should().Equal(Scope.GlucoseRead);

        (await readingAsNoOne.FindLiveDirectGrantAsync(
            a.Tenant, new DirectGrantLookup.ByTokenHash([a.TokenHash]), Now, CancellationToken.None))!.Grant.Id.Should().Be(a.Grant);
        (await readingAsB.FindLiveDirectGrantAsync(
            b.Tenant, new DirectGrantLookup.ByTokenHash([a.TokenHash]), Now, CancellationToken.None)).Should().BeNull();
        (await readingAsNoOne.GetStateAsync(a.Tenant, a.Grant, CancellationToken.None)).Should().NotBeNull();
        (await readingAsNoOne.GetStateAsync(b.Tenant, a.Grant, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task PinnedToATenant_FindsNoGrantOfAnInactiveSubjectInTheSameSingleStatement()
    {
        var a = await SeedTenantAsync("inactive");
        var recorder = new StatementRecorder();
        var grants = new OAuthGrantRepository(new SuppliedContextFactory(() => Context(Guid.Empty, recorder)));
        var lookup = new DirectGrantLookup.ByTokenHash([a.TokenHash]);

        (await grants.FindLiveDirectGrantAsync(a.Tenant, lookup, Now, CancellationToken.None)).Should().NotBeNull();
        recorder.Count("SELECT").Should().Be(1);

        await SetActiveAsync(a.Subject, false);
        recorder.Clear();

        (await grants.FindLiveDirectGrantAsync(a.Tenant, lookup, Now, CancellationToken.None)).Should().BeNull();
        recorder.Count("SELECT").Should().Be(1);
    }

    private async Task SetActiveAsync(Guid subject, bool isActive)
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE subjects SET is_active = @active WHERE id = @id";
        cmd.Parameters.Add(new NpgsqlParameter("@active", isActive));
        cmd.Parameters.Add(new NpgsqlParameter("@id", subject));
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task ARevokeOnAPinnedUnit_LandsTheGrantWithItsTokens()
    {
        var a = await SeedTenantAsync("c");
        var token = await new OAuthTokenRepository(new SuppliedContextFactory(() => Context(a.Tenant))).StoreRefreshTokenAsync(
            new NewOAuthRefreshToken(a.Tenant, a.Grant, "c-token", Now.AddDays(90)), CancellationToken.None);

        await using (var unit = await DbUnitOfWork.OpenForTenantAsync(new SuppliedContextFactory(() => Context(Guid.Empty)), a.Tenant))
        {
            await unit.CommitAsync(async ct =>
            {
                (await new OAuthGrantRepository(unit).RevokeAsync([a.Grant], Now, ct)).Should().Be(1);
                (await new OAuthTokenRepository(unit).RevokeRefreshTokensOfGrantsAsync([a.Grant], Now, ct)).Should().Be(1);
                await unit.Context.SaveChangesAsync(ct);
            });
        }

        await using var db = Context(a.Tenant);
        (await db.OAuthGrants.Where(g => g.Id == a.Grant).Select(g => g.RevokedAt).SingleAsync()).Should().Be(Now);
        (await db.OAuthRefreshTokens.Where(t => t.Id == token).Select(t => t.RevokedAt).SingleAsync()).Should().Be(Now);
    }

    [Fact]
    public async Task AGuestCodeRedeemedManyTimesAtOnceIsActivatedOnce()
    {
        var seeded = await SeedTenantAsync("guest");
        for (var round = 0; round < 5; round++)
        {
            var code = $"guest-{round}-{seeded.Tenant:N}";
            var grant = await new OAuthGrantRepository(new SuppliedContextFactory(() => Context(seeded.Tenant))).CreateAsync(
                new NewOAuthGrant(null, seeded.Subject, OAuthGrantTypes.Guest, [Scope.GlucoseRead], "Mum", code, null, Now.AddHours(48), true),
                CancellationToken.None);

            var activated = await Task.WhenAll(Enumerable.Range(0, 8).Select(n => Task.Run(() =>
                new OAuthGrantRepository(new SuppliedContextFactory(() => Context(seeded.Tenant)))
                    .ActivateGuestAsync(code, Now, new GrantPresentation($"198.51.100.{n}", "ua"), CancellationToken.None))));

            var winner = activated.Should().ContainSingle(g => g != null).Which!;
            await using var db = Context(seeded.Tenant);
            var stored = await db.OAuthGrants.SingleAsync(g => g.Id == grant);
            stored.ActivatedAt.Should().Be(Now);
            stored.ActivatedIp.Should().Be(winner.ActivatedIp);
        }
    }

    /// <summary>A subject that is a member of <paramref name="tenant"/> until <paramref name="accessEndsAt"/>, or no member when it is null.</summary>
    private async Task<Guid> MakerAsync(Guid tenant, DateTime? accessEndsAt, bool member = true)
    {
        var maker = Guid.CreateVersion7();
        await using var db = Context(tenant);
        db.Subjects.Add(new SubjectEntity { Id = maker, Name = "maker" });
        if (member)
        {
            db.TenantMembers.Add(new TenantMemberEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                SubjectId = maker,
                DirectPermissions = [Scope.GlucoseRead],
                AccessEndsAt = accessEndsAt,
            });
        }

        await db.SaveChangesAsync();
        return maker;
    }

    private static AdoptedLegacyCredential Made(Seeded seeded, DateTime? expiresAt) =>
        new(seeded.Subject, "made", [Scope.GlucoseRead], LegacySecretHash: Guid.NewGuid().ToString("N"), ExpiresAt: expiresAt);

    private static CredentialMaker Member(Guid maker) => new(maker, null, ReadAsMember: true);

    private async Task<DateTime?> ExpiryAsync(Guid tenant, Guid grant)
    {
        await using var db = Context(tenant);
        return await db.OAuthGrants.Where(g => g.Id == grant).Select(g => g.ExpiresAt).SingleAsync();
    }

    [Fact]
    public async Task AMadeCredentialEndsNoLaterThanItsMakersMembership()
    {
        var seeded = await SeedTenantAsync("made");
        var maker = await MakerAsync(seeded.Tenant, Now.AddHours(1));
        var grants = new OAuthGrantRepository(new SuppliedContextFactory(() => Context(seeded.Tenant)));

        var later = await grants.AdoptMadeCredentialAsync(Made(seeded, Now.AddDays(5)), Member(maker), CancellationToken.None);
        var sooner = await grants.AdoptMadeCredentialAsync(Made(seeded, Now.AddMinutes(30)), Member(maker), CancellationToken.None);

        (await ExpiryAsync(seeded.Tenant, later)).Should().Be(Now.AddHours(1));
        (await ExpiryAsync(seeded.Tenant, sooner)).Should().Be(Now.AddMinutes(30));
        (await grants.GetAsync(later, CancellationToken.None))!.CreatedBySubjectId.Should().Be(maker);
    }

    [Fact]
    public async Task AMadeCredentialWhoseMakerHasNoMembershipOrNoEndKeepsTheEndItWasMadeWith()
    {
        var seeded = await SeedTenantAsync("unbounded");
        var outsider = await MakerAsync(seeded.Tenant, null, member: false);
        var unending = await MakerAsync(seeded.Tenant, null);
        var grants = new OAuthGrantRepository(new SuppliedContextFactory(() => Context(seeded.Tenant)));

        foreach (var maker in new[] { new CredentialMaker(outsider, null, ReadAsMember: false), Member(unending) })
        {
            var grant = await grants.AdoptMadeCredentialAsync(Made(seeded, Now.AddDays(5)), maker, CancellationToken.None);
            (await ExpiryAsync(seeded.Tenant, grant)).Should().Be(Now.AddDays(5));
        }
    }

    [Fact]
    public async Task AMadeCredentialWhoseMakerWasReadAsAMemberAndHasNoMembershipIsRefusedAndNotStored()
    {
        var seeded = await SeedTenantAsync("removed");
        var removed = await MakerAsync(seeded.Tenant, Now.AddDays(5), member: false);
        var grants = new OAuthGrantRepository(new SuppliedContextFactory(() => Context(seeded.Tenant)));
        var credential = Made(seeded, Now.AddDays(5));

        await grants.Invoking(g => g.AdoptMadeCredentialAsync(credential, Member(removed), CancellationToken.None))
            .Should().ThrowAsync<MemberAccessChangedException>();

        await using var db = Context(seeded.Tenant);
        (await db.OAuthGrants.AnyAsync(g => g.LegacySecretHash == credential.LegacySecretHash)).Should().BeFalse();
    }

    [Fact]
    public async Task AConsentHoldsItsSubjectsRowAndMembershipLockAndSaysWhetherTheyAreAMember()
    {
        var seeded = await SeedTenantAsync("consent");
        var outsider = await MakerAsync(seeded.Tenant, null, member: false);
        foreach (var (subject, isMember) in new[] { (seeded.Subject, true), (outsider, false) })
        {
            await using var unit = DbUnitOfWork.Own(TestContexts.Context(database.AppConnectionString, seeded.Tenant));
            await using var held = await unit.Context.Database.BeginTransactionAsync();

            (await new OAuthGrantRepository(unit).LockConsentAsync(Guid.NewGuid(), subject, default)).Should().Be(isMember);
            (await unit.Context.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM pg_locks
                 WHERE locktype = 'advisory' AND pid = pg_backend_pid() AND classid = {(long)MembershipLock.Class}
                """).SingleAsync()).Should().Be(1);
            await ShouldHoldRowAsync(subject);
        }
    }

    /// <summary>Asserts another transaction cannot take <paramref name="subject"/>'s row <c>FOR UPDATE</c>.</summary>
    private async Task ShouldHoldRowAsync(Guid subject)
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using var takeRow = conn.CreateCommand();
        takeRow.CommandText = "SELECT 1 FROM subjects WHERE id = @id FOR UPDATE NOWAIT";
        takeRow.Parameters.Add(new NpgsqlParameter("@id", subject));
        (await takeRow.Invoking(c => c.ExecuteScalarAsync()).Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.LockNotAvailable);
    }

    [Fact]
    public async Task AMadeCredentialOnAUnitHoldsItsMakersRowAndMembershipLockInTheOwnersTransactionOnly()
    {
        var seeded = await SeedTenantAsync("unit");
        var maker = await MakerAsync(seeded.Tenant, Now.AddHours(1));
        await using var unit = DbUnitOfWork.Own(TestContexts.Context(database.AppConnectionString, seeded.Tenant));

        await new OAuthGrantRepository(unit).Invoking(g => g.AdoptMadeCredentialAsync(Made(seeded, null), Member(maker), default))
            .Should().ThrowAsync<InvalidOperationException>();

        await using var held = await unit.Context.Database.BeginTransactionAsync();
        await new OAuthGrantRepository(unit).AdoptMadeCredentialAsync(Made(seeded, null), Member(maker), default);
        unit.Context.ChangeTracker.Entries<OAuthGrantEntity>().Single().Entity.ExpiresAt.Should().Be(Now.AddHours(1));
        (await unit.Context.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM pg_locks
             WHERE locktype = 'advisory' AND pid = pg_backend_pid() AND classid = {(long)MembershipLock.Class}
            """).SingleAsync()).Should().Be(1);
        await ShouldHoldRowAsync(maker);
    }
}
