using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// The owner rules for a person whose only way in is Nocturne Relay, on PostgreSQL under the runtime
/// role: the one writer of memberships makes no owner of them, and the last-owner rule does not count
/// them as an owner who can sign in.
/// </summary>
[Trait("Category", "Integration")]
public class RelayOwnerRulePostgresTests(RelayOwnerRulePostgresTests.Database database)
    : IClassFixture<RelayOwnerRulePostgresTests.Database>
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime Now = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
    private const string RelayIssuer = "https://relay.example/api/v1/signin";

    public sealed class Database() : MigratedDatabase("relay_owner_rule");

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private sealed record Site(Guid Tenant, SuppliedContextFactory Factory, TenantMembershipRepository Members, Guid Owner, Guid OwnerRole, Guid ViewerRole);

    private SubjectRepository Subjects(Site site) => new(site.Factory, AccountLinkRoutes.Off, time: TimeProvider.System);

    private async Task<Site> SeedSiteAsync(string slug)
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, tenant, $"{slug}-{tenant:N}", "relay-owner-rule");
        var factory = new SuppliedContextFactory(() => Context(tenant));
        var members = new TenantMembershipRepository(factory, AccountLinkRoutes.Off);
        var subjects = new SubjectRepository(factory, AccountLinkRoutes.Off, time: TimeProvider.System);
        var owner = await subjects.CreateAsync(new NewSubject($"{slug}-owner"), Ct);
        await new PasskeyCredentialRepository(factory).CreateAsync(
            new NewPasskeyCredential(owner, Guid.NewGuid().ToByteArray(), [1], 0, [], null, null, Now), Ct);
        await members.SeedRolesAsync(tenant, Ct);
        var ownerRole = (await members.FindRoleIdBySlugAsync(tenant, RoleSeeds.Owner, Ct))!.Value;
        var viewerRole = (await members.FindRoleIdBySlugAsync(tenant, RoleSeeds.Viewer, Ct))!.Value;
        var site = new Site(tenant, factory, members, owner, ownerRole, viewerRole);
        (await members.AddMemberAsync(Member(site, owner, [ownerRole]), Ct)).Should().BeTrue();
        return site;
    }

    private static NewTenantMember Member(Site site, Guid subject, IReadOnlyList<Guid> roles) =>
        new(site.Tenant, subject, roles, null) { How = MembershipJoinHow.Direct, By = null };

    /// <summary>The relay row, signing in as a new client id, so earlier tests' relay identities do not work.</summary>
    private async Task<Guid> SeedRelayAsync(Site site)
    {
        await new OidcProviderRepository(site.Factory).SaveNocturneRelayAsync(RelayIssuer, Guid.NewGuid().ToString("D"), enabled: true, Now, Ct);
        return (await new OidcProviderRepository(site.Factory).FindNocturneRelayAsync(RelayIssuer, Ct))!.Id;
    }

    private async Task<(Guid Id, string Issuer)> SeedDirectProviderAsync(Site site)
    {
        var id = Guid.CreateVersion7();
        var issuer = $"https://idp.example/{id:N}";
        await using var db = Context(site.Tenant);
        db.OidcProviders.Add(new OidcProviderEntity { Id = id, Name = "Direct", IssuerUrl = issuer, ClientId = "c" });
        await db.SaveChangesAsync(Ct);
        return (id, issuer);
    }

    private async Task<Guid> RelayOnlyPersonAsync(Site site, Guid relay, string name)
    {
        var subjects = Subjects(site);
        var person = await subjects.CreateAsync(new NewSubject(name), Ct);
        await subjects.AddOidcIdentityAsync(new NewSubjectOidcIdentity(person, relay, $"pairwise-{person:N}", RelayIssuer, null, Now), Ct);
        return person;
    }

    private static async Task Refused(Func<Task> write) =>
        (await FluentActions.Awaiting(write).Should().ThrowAsync<RelayOnlyOwnerException>())
            .Which.Message.Should().Be(RelayOnlyOwnerException.Detail);

    private static async Task<T> InUnitAsync<T>(Site site, Func<TenantMembershipRepository, Task<T>> work)
    {
        await using var unit = DbUnitOfWork.Own(await site.Factory.CreateForTenantAsync(site.Tenant, Ct));
        var result = default(T)!;
        await unit.CommitAsync(async token =>
        {
            result = await work(new TenantMembershipRepository(unit, AccountLinkRoutes.Off));
            await unit.Context.SaveChangesAsync(token);
        }, ct: Ct);
        return result;
    }

    [Fact]
    public async Task APersonWhoSignsInOnlyThroughTheRelay_IsMadeNoOwner_UntilTheyAddAPasskey()
    {
        var site = await SeedSiteAsync("relayowner");
        var relay = await SeedRelayAsync(site);
        var person = await RelayOnlyPersonAsync(site, relay, "Relay only");

        await Refused(() => site.Members.AddMemberAsync(Member(site, person, [site.OwnerRole]), Ct));
        await Refused(() => site.Members.AddDirectMemberAsync(Member(site, person, [site.OwnerRole]), Now, Ct));
        (await site.Members.FindMemberAsync(site.Tenant, person, Ct)).Should().BeNull("a refused write leaves nothing behind");

        (await site.Members.AddMemberAsync(Member(site, person, [site.ViewerRole]), Ct)).Should().BeTrue();
        var member = (await site.Members.FindMemberAsync(site.Tenant, person, Ct))!.Id;
        await Refused(() => InUnitAsync(site, members => members.ReplaceRolesUnlessLastOwnerAsync(
            site.Tenant, member, [site.ViewerRole], [site.OwnerRole], Now, Ct)));

        await new PasskeyCredentialRepository(site.Factory).CreateAsync(
            new NewPasskeyCredential(person, Guid.NewGuid().ToByteArray(), [1], 0, [], null, null, Now), Ct);
        (await InUnitAsync(site, members => members.ReplaceRolesUnlessLastOwnerAsync(
            site.Tenant, member, [site.ViewerRole], [site.OwnerRole], Now, Ct))).Should().Be(OwnerGuardedChange.Changed);
    }

    [Fact]
    public async Task WhileRelaySignInIsOff_APersonWhoSignsInOnlyThroughTheRelay_IsStillMadeNoOwner()
    {
        var site = await SeedSiteAsync("relayoff");
        var providers = new OidcProviderRepository(site.Factory);
        var clientId = Guid.NewGuid().ToString("D");
        await providers.SaveNocturneRelayAsync(RelayIssuer, clientId, enabled: true, Now, Ct);
        var relay = (await providers.FindNocturneRelayAsync(RelayIssuer, Ct))!.Id;
        var person = await RelayOnlyPersonAsync(site, relay, "Relay off");
        await providers.SaveNocturneRelayAsync(RelayIssuer, clientId, enabled: false, Now, Ct);

        (await Subjects(site).GetRelayPasskeyStandingAsync(person, Ct)).SignsInOnlyThroughRelay
            .Should().BeTrue("the creation-link redeem refuses on this standing");
        await Refused(() => site.Members.AddMemberAsync(Member(site, person, [site.OwnerRole]), Ct));
        (await site.Members.AddMemberAsync(Member(site, person, [site.ViewerRole]), Ct)).Should().BeTrue();
        var member = (await site.Members.FindMemberAsync(site.Tenant, person, Ct))!.Id;
        await Refused(() => InUnitAsync(site, members => members.ReplaceRolesUnlessLastOwnerAsync(
            site.Tenant, member, [site.ViewerRole], [site.OwnerRole], Now, Ct)));

        await providers.SaveNocturneRelayAsync(RelayIssuer, clientId, enabled: true, Now, Ct);
        (await Subjects(site).GetRelayPasskeyStandingAsync(person, Ct)).Should().Be(
            new RelayPasskeyStanding(IsOwner: false, Passkeys: 0, RelayIdentities: 1, OtherIdentities: 0),
            "turning relay sign-in back on leaves no relay-only owner");
    }

    [Fact]
    public async Task AFactorRemovalWaitsForAnOwnerGrantThatHoldsTheSubject_ThenSeesTheOwner()
    {
        var site = await SeedSiteAsync("removalrace");
        var relay = await SeedRelayAsync(site);
        var person = await RelayOnlyPersonAsync(site, relay, "Racing");
        var passkey = await new PasskeyCredentialRepository(site.Factory).CreateAsync(
            new NewPasskeyCredential(person, Guid.NewGuid().ToByteArray(), [1], 0, [], null, null, Now), Ct);
        (await site.Members.AddMemberAsync(Member(site, person, [site.ViewerRole]), Ct)).Should().BeTrue();
        var member = (await site.Members.FindMemberAsync(site.Tenant, person, Ct))!.Id;

        Task<FactorRemovalResult>? removal = null;
        await using var grant = DbUnitOfWork.Own(await site.Factory.CreateForTenantAsync(site.Tenant, Ct));
        await grant.CommitAsync(async token =>
        {
            await TenantMembershipRepository.LockOwnerChangeAsync(grant, site.Tenant, person, token);
            (await new TenantMembershipRepository(grant, AccountLinkRoutes.Off).ReplaceRolesUnlessLastOwnerAsync(
                site.Tenant, member, [site.ViewerRole], [site.OwnerRole], Now, token))
                .Should().Be(OwnerGuardedChange.Changed, "the person holds a passkey when the grant checks");
            await grant.Context.SaveChangesAsync(token);

            removal = Task.Run(() => Subjects(site).TryRemoveFactorAsync(person, new SignInFactor.Passkey(passkey), Ct));
            (await Task.WhenAny(removal, Task.Delay(TimeSpan.FromSeconds(2), token))).Should().NotBeSameAs(removal,
                "the removal waits for the grant's hold on the subject");
        }, ct: Ct);

        (await removal!).Should().Be(FactorRemovalResult.OwnerPasskeyRequired);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAnswerToAnIdentityOffer_RacingTheRemovalOfTheOwnersOtherIdentity_NeverLeavesOnlyTheRelay(bool relaySignInOn)
    {
        var site = await SeedSiteAsync("offerrace");
        var providers = new OidcProviderRepository(site.Factory);
        var clientId = Guid.NewGuid().ToString("D");
        await providers.SaveNocturneRelayAsync(RelayIssuer, clientId, enabled: true, Now, Ct);
        var relay = (await providers.FindNocturneRelayAsync(RelayIssuer, Ct))!.Id;
        var (held, offered) = (await SeedDirectProviderAsync(site), await SeedDirectProviderAsync(site));
        var subjects = Subjects(site);
        var links = new PendingIdentityLinkRepository(site.Factory);
        var people = new List<(Guid Id, Guid Identity, Guid Offer)>();
        for (var i = 0; i < 12; i++)
        {
            var person = await RelayOnlyPersonAsync(site, relay, $"Racing {i}");
            var identity = await subjects.AddOidcIdentityAsync(
                new NewSubjectOidcIdentity(person, held.Id, $"held-{person:N}", held.Issuer, null, Now), Ct);
            (await site.Members.AddMemberAsync(Member(site, person, [site.OwnerRole]), Ct)).Should().BeTrue();
            var offer = await links.CreateAsync(
                new PendingIdentityLink(person, offered.Id, $"offered-{person:N}", offered.Issuer, $"{person:N}@example.test",
                    null, BoundTenantId: null, DateTime.UtcNow, DateTime.UtcNow.AddMinutes(15)), Ct);
            people.Add((person, identity, offer));
        }
        await providers.SaveNocturneRelayAsync(RelayIssuer, clientId, relaySignInOn, Now, Ct);

        foreach (var (person, identity, offer) in people)
        {
            using var start = new ManualResetEventSlim();
            var answer = Task.Run(async () =>
            {
                start.Wait(Ct);
                (await links.DeleteAsync(offer, Ct)).Should().BeTrue();
                await Subjects(site).AddOidcIdentityAsync(
                    new NewSubjectOidcIdentity(person, offered.Id, $"offered-{person:N}", offered.Issuer, null, Now), Ct);
            });
            var removal = Task.Run(() =>
            {
                start.Wait(Ct);
                return Subjects(site).TryRemoveFactorAsync(person, new SignInFactor.OidcIdentity(identity), Ct);
            });
            start.Set();
            await Task.WhenAll(answer, removal);

            // With relay sign-in off the relay identity is no factor, so the held one is the last there is.
            (await removal).Should().BeOneOf(
                FactorRemovalResult.Removed,
                relaySignInOn ? FactorRemovalResult.OwnerPasskeyRequired : FactorRemovalResult.LastPrimaryFactor);
            var standing = await subjects.GetRelayPasskeyStandingAsync(person, Ct);
            standing.Should().Be(new RelayPasskeyStanding(
                IsOwner: true, Passkeys: 0, RelayIdentities: 1,
                OtherIdentities: await removal == FactorRemovalResult.Removed ? 1 : 2));
            standing.SignsInOnlyThroughRelay.Should().BeFalse();
        }
    }

    [Fact]
    public async Task AnOwnerWhoseRelayIdentityNoLongerWorks_IsNoRelayOnlyPerson()
    {
        var site = await SeedSiteAsync("stalerelay");
        var relay = await SeedRelayAsync(site);
        var person = await RelayOnlyPersonAsync(site, relay, "Stale relay");
        await SeedRelayAsync(site);

        (await Subjects(site).GetRelayPasskeyStandingAsync(person, Ct)).Should().Be(
            new RelayPasskeyStanding(IsOwner: false, Passkeys: 0, RelayIdentities: 0, OtherIdentities: 0),
            "connecting as a new instance changed the relay's pairwise subjects");
        await using var db = Context(site.Tenant);
        (await site.Members.AddMemberAsync(Member(site, person, [site.ViewerRole]), Ct)).Should().BeTrue();
        (await db.OrphanedSubjectsOf(site.Tenant, AccountLinkRoutes.Off).Select(s => s.Id).ToListAsync(Ct)).Should().Contain(person,
            "member recovery sees a person whose only relay identity stopped working");
    }

    [Fact]
    public async Task TheLastOwnerRule_DoesNotCountAnOwnerWhoSignsInOnlyThroughTheRelay()
    {
        var site = await SeedSiteAsync("lastowner");
        var relay = await SeedRelayAsync(site);
        var relayOnly = await RelayOnlyPersonAsync(site, relay, "Relay owner");
        await new PasskeyCredentialRepository(site.Factory).CreateAsync(
            new NewPasskeyCredential(relayOnly, Guid.NewGuid().ToByteArray(), [1], 0, [], null, null, Now), Ct);
        (await site.Members.AddMemberAsync(Member(site, relayOnly, [site.OwnerRole]), Ct)).Should().BeTrue();
        var owner = (await site.Members.FindMemberAsync(site.Tenant, site.Owner, Ct))!.Id;

        await using (var db = Context(site.Tenant))
            (await db.IsLastOwnerAsync(site.Tenant, owner, AccountLinkRoutes.Off, Ct))
                .Should().BeFalse("the other owner holds a passkey");

        await using (var conn = await NpgsqlTestCommands.OpenAsync(database.MigratorConnectionString))
            await conn.ExecuteAsync("DELETE FROM passkey_credentials WHERE subject_id = @id;", ("id", relayOnly));

        await using (var db = Context(site.Tenant))
            (await db.IsLastOwnerAsync(site.Tenant, owner, AccountLinkRoutes.Off, Ct))
                .Should().BeTrue("the other owner signs in only through the relay, which stops when its plan ends");
    }
}
