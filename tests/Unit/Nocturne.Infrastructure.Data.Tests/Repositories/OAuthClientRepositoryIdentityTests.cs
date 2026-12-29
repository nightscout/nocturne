using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// A verified client reads back with its directory entry's name, homepage and logo whatever its row
/// stored, on the client read and on the client a grant names; any other client keeps its own.
/// </summary>
[Trait("Category", "Unit")]
public class OAuthClientRepositoryIdentityTests : IDisposable
{
    private const string Trio = "org.nightscout.trio";
    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly Guid _member = Guid.CreateVersion7();
    private readonly SqliteTestDatabase _db;

    public OAuthClientRepositoryIdentityTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(_tenant);
        using var db = _db.CreateContext();
        db.Subjects.Add(new SubjectEntity { Id = _member, Name = "Member" });
        db.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenant,
            SubjectId = _member,
            DirectPermissions = [Scope.GlucoseRead],
        });
        db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private OAuthClientRepository Clients() => new(new TestNocturneDbContextFactory(_db.CreateContext(_tenant)));

    private OAuthGrantRepository Grants() => new(new TestNocturneDbContextFactory(_db.CreateContext(_tenant)));

    private async Task<Guid> StoreAsync(string clientId, bool isKnown, string softwareId = Trio)
    {
        var id = Guid.CreateVersion7();
        await using var db = _db.CreateContext(_tenant);
        db.OAuthClients.Add(new OAuthClientEntity
        {
            Id = id,
            ClientId = clientId,
            SoftwareId = softwareId,
            ClientName = "Stale name",
            DisplayName = "Stale display",
            ClientUri = "https://stale.example",
            LogoUri = "/logos/stale.svg",
            IsKnown = isKnown,
            RedirectUris = "[]",
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static readonly KnownClientEntry TrioEntry = KnownOAuthClients.MatchBySoftwareId(Trio)!;

    [Fact]
    public async Task AVerifiedClientReadsBackWithTheEntrysIdentity()
    {
        await StoreAsync("verified", isKnown: true);

        var client = (await Clients().FindByClientIdAsync("verified", CancellationToken.None))!;

        (client.DisplayName, client.ClientName, client.ClientUri, client.LogoUri)
            .Should().Be((TrioEntry.DisplayName, TrioEntry.DisplayName, TrioEntry.Homepage, TrioEntry.LogoUri));
    }

    [Fact]
    public async Task AnUnverifiedClientWithAKnownSoftwareIdKeepsItsOwnIdentityWithWebAddressesAlone()
    {
        await StoreAsync("self", isKnown: false);

        var client = (await Clients().FindByClientIdAsync("self", CancellationToken.None))!;

        (client.DisplayName, client.ClientName, client.ClientUri, client.LogoUri)
            .Should().Be(("Stale display", "Stale name", "https://stale.example", (string?)null));
    }

    [Fact]
    public async Task AVerifiedClientWhoseSoftwareIdLeftTheDirectoryKeepsItsOwnIdentity()
    {
        await StoreAsync("gone", isKnown: true, softwareId: "com.example.removed");

        var client = (await Clients().FindByClientIdAsync("gone", CancellationToken.None))!;

        (client.DisplayName, client.LogoUri).Should().Be(("Stale display", "/logos/stale.svg"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheClientOfAGrantIsShownAsTheClientReadIs(bool isKnown)
    {
        var entity = await StoreAsync("granted", isKnown);
        var grantId = await Grants().CreateAsync(
            new NewOAuthGrant(entity, _member, OAuthGrantTypes.App, [Scope.GlucoseRead], null, null, null, null, false),
            CancellationToken.None);

        var shown = (await Grants().GetAsync(grantId, CancellationToken.None))!.Client!;
        var client = (await Clients().FindByClientIdAsync("granted", CancellationToken.None))!;

        (shown.DisplayName, shown.ClientUri, shown.LogoUri)
            .Should().Be((client.DisplayName, client.ClientUri, client.LogoUri));
        shown.DisplayName.Should().Be(isKnown ? TrioEntry.DisplayName : "Stale display");
    }

    [Theory]
    [InlineData(true, "Trio")]
    [InlineData(false, "Stale display")]
    public async Task TheDisplayNameOfAGrantsClientIsTheOneAReaderIsShown(bool isKnown, string expected)
    {
        var entity = await StoreAsync("named", isKnown);
        var grantId = await Grants().CreateAsync(
            new NewOAuthGrant(entity, _member, OAuthGrantTypes.App, [Scope.GlucoseRead], null, null, null, null, false),
            CancellationToken.None);

        var names = await Grants().GetClientDisplayNamesAsync([grantId], CancellationToken.None);

        names[grantId].Should().Be(expected);
    }
}
