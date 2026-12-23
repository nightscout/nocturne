using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// A write of an OIDC identity whose read found none, and that loses the insert to a write of the
/// same identity which committed after that read, on PostgreSQL under the runtime role: it answers
/// with the identity the winner stored, never the unique violation.
/// </summary>
[Trait("Category", "Integration")]
public class SubjectServiceOidcLostRacePostgresTests(SubjectServiceOidcLostRacePostgresTests.Database database)
    : IClassFixture<SubjectServiceOidcLostRacePostgresTests.Database>
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    public sealed class Database() : MigratedDatabase("subject_oidc_lost_race");

    /// <summary>A repository whose first identity read answers before <paramref name="winner"/> commits.</summary>
    private sealed class ReadBeforeTheWinner(SuppliedContextFactory contexts, Func<Task> winner)
        : SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System)
    {
        private bool _raced;

        public override async Task<OidcIdentityMatch?> FindByOidcIdentityAsync(
            string oidcSubjectId, string issuer, CancellationToken ct)
        {
            var match = await base.FindByOidcIdentityAsync(oidcSubjectId, issuer, ct);
            if (!_raced)
            {
                _raced = true;
                await winner();
            }
            return match;
        }
    }

    private SuppliedContextFactory Contexts() =>
        new(() => TestContexts.Context(database.AppConnectionString, Guid.Empty, npgsql: TestContexts.Retrying));

    private SubjectRepository Subjects => new(Contexts(), AccountLinkRoutes.Off, time: TimeProvider.System);

    private SubjectService Service(Func<Task> winner) => new(
        new ReadBeforeTheWinner(Contexts(), winner),
        Mock.Of<IAuthAuditService>(),
        Mock.Of<IRecoveryCodeService>(),
        Mock.Of<IOidcProviderGrantService>(),
        NullLogger<SubjectService>.Instance,
        TimeProvider.System,
        Mock.Of<IEmailConfirmedNotifier>());

    private sealed record Identity(Guid Provider, string Issuer, string Sub);

    private async Task<Identity> ProviderAsync()
    {
        var provider = Guid.NewGuid();
        var issuer = $"https://{provider:N}.issuer.example";
        await using var db = TestContexts.Context(database.AppConnectionString, Guid.Empty);
        db.OidcProviders.Add(new OidcProviderEntity
        {
            Id = provider,
            Name = "Keycloak",
            IssuerUrl = issuer,
            ClientId = $"c-{provider:N}",
            IsEnabled = true,
        });
        await db.SaveChangesAsync(Ct);
        return new Identity(provider, issuer, $"ext-{Guid.NewGuid():N}");
    }

    private Task<Guid> SubjectAsync(string name) => Subjects.CreateAsync(new NewSubject($"{name}-{Guid.NewGuid():N}"), Ct);

    private Func<Task> Links(Identity identity, Guid subject) => () => Subjects.AddOidcIdentityAsync(
        new NewSubjectOidcIdentity(subject, identity.Provider, identity.Sub, identity.Issuer, null, DateTime.UtcNow), Ct);

    private async Task<List<SubjectOidcIdentityEntity>> LinksOfAsync(Identity identity)
    {
        await using var db = TestContexts.Context(database.AppConnectionString, Guid.Empty);
        return await db.SubjectOidcIdentities.AsNoTracking()
            .Where(o => o.OidcSubjectId == identity.Sub && o.Issuer == identity.Issuer)
            .ToListAsync(Ct);
    }

    /// <summary>The one link recorded for the provider is the winner's, so the write that lost left no row.</summary>
    private async Task ShouldRecordOnlyTheWinnersLinkAsync(Identity identity, Guid winner)
    {
        var link = (await LinksOfAsync(identity)).Should().ContainSingle().Subject;
        await using var db = TestContexts.Context(database.AppConnectionString, Guid.Empty);
        var rows = await db.AuthAuditLog.AsNoTracking()
            .Where(a => a.EventType == AuthAuditEventType.OidcIdentityLinked)
            .ToListAsync(Ct);
        var row = rows.Where(a => a.DetailsJson!.Contains(identity.Provider.ToString(), StringComparison.Ordinal))
            .Should().ContainSingle().Subject;
        row.TargetSubjectId.Should().Be(winner);
        row.DetailsJson.Should().Contain(link.Id.ToString());
    }

    [Fact]
    public async Task A_first_sign_in_that_loses_answers_the_subject_the_winner_created_and_creates_none()
    {
        var identity = await ProviderAsync();
        var winner = await SubjectAsync("winner");
        var loserName = $"loser-{Guid.NewGuid():N}";

        var subject = await Service(Links(identity, winner))
            .FindOrCreateFromOidcAsync(identity.Provider, identity.Sub, identity.Issuer, name: loserName);

        subject.Id.Should().Be(winner);
        (await LinksOfAsync(identity)).Should().ContainSingle().Which.SubjectId.Should().Be(winner);
        await using var db = TestContexts.Context(database.AppConnectionString, Guid.Empty);
        (await db.Subjects.AnyAsync(s => s.Name == loserName, Ct)).Should().BeFalse();
        await ShouldRecordOnlyTheWinnersLinkAsync(identity, winner);
    }

    [Fact]
    public async Task A_link_that_loses_to_another_subject_answers_that_another_user_holds_it()
    {
        var identity = await ProviderAsync();
        var winner = await SubjectAsync("winner");
        var loser = await SubjectAsync("loser");

        var (outcome, identityId) = await Service(Links(identity, winner)).AttachOidcIdentityAsync(
            loser, identity.Provider, identity.Sub, identity.Issuer, null, emailVerified: false);

        outcome.Should().Be(OidcLinkOutcome.AlreadyLinkedToOther);
        identityId.Should().BeNull();
        (await LinksOfAsync(identity)).Should().ContainSingle().Which.SubjectId.Should().Be(winner);
        await ShouldRecordOnlyTheWinnersLinkAsync(identity, winner);
    }

    [Fact]
    public async Task A_link_that_loses_to_the_same_subject_answers_the_identity_the_winner_linked()
    {
        var identity = await ProviderAsync();
        var subject = await SubjectAsync("same");

        var (outcome, identityId) = await Service(Links(identity, subject)).AttachOidcIdentityAsync(
            subject, identity.Provider, identity.Sub, identity.Issuer, null, emailVerified: false);

        outcome.Should().Be(OidcLinkOutcome.AlreadyLinkedToSelf);
        identityId.Should().Be((await LinksOfAsync(identity)).Single(o => o.SubjectId == subject).Id);
        await ShouldRecordOnlyTheWinnersLinkAsync(identity, subject);
    }

    private async Task<(Guid Tenant, Guid Owner)> SetupAsync()
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(
            database.MigratorConnectionString, tenant, $"race-{tenant:N}", "oidc-lost-race");
        var owner = await Subjects.CreateSetupOwnerAsync(
            tenant, new NewSubject("Owner", Username: $"owner-{tenant:N}"), Ct);
        return (tenant, owner);
    }

    private async Task<Guid?> SetupOwnerRecordAsync(Guid tenant)
    {
        await using var db = TestContexts.Context(database.AppConnectionString, Guid.Empty);
        return await db.Tenants.AsNoTracking().Where(t => t.Id == tenant).Select(t => t.SetupOwnerSubjectId).SingleAsync(Ct);
    }

    [Fact]
    public async Task A_setup_link_that_loses_to_another_subject_answers_that_another_user_holds_it_and_leaves_the_setup_open()
    {
        var identity = await ProviderAsync();
        var (tenant, owner) = await SetupAsync();
        var winner = await SubjectAsync("winner");

        var outcome = await Service(Links(identity, winner)).AttachSetupOwnerOidcIdentityAsync(
            tenant, owner, identity.Provider, identity.Sub, identity.Issuer, null, emailVerified: false);

        outcome.Should().Be(OidcLinkOutcome.AlreadyLinkedToOther);
        (await LinksOfAsync(identity)).Should().ContainSingle().Which.SubjectId.Should().Be(winner);
        (await SetupOwnerRecordAsync(tenant)).Should().Be(owner);
        await ShouldRecordOnlyTheWinnersLinkAsync(identity, winner);
    }

    [Fact]
    public async Task A_setup_link_that_loses_to_the_same_subject_answers_as_a_setup_already_claimed()
    {
        var identity = await ProviderAsync();
        var (tenant, owner) = await SetupAsync();

        var outcome = await Service(Links(identity, owner)).AttachSetupOwnerOidcIdentityAsync(
            tenant, owner, identity.Provider, identity.Sub, identity.Issuer, null, emailVerified: false);

        outcome.Should().BeNull();
        (await LinksOfAsync(identity)).Should().ContainSingle().Which.SubjectId.Should().Be(owner);
        await ShouldRecordOnlyTheWinnersLinkAsync(identity, owner);
    }
}
