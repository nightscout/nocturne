using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Controllers.V4.TenantAdmin;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Relay;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Controllers.Admin;

/// <summary>
/// The Nocturne Relay row is the relay's to write: a tenant administrator can neither read, edit,
/// test, enable, disable nor delete it, the providers a person picks from list it once and only while
/// this instance offers sign-in through it as the client the row holds, and removing another provider
/// warns when it would leave people signing in only through the relay.
/// </summary>
[Trait("Category", "Unit")]
public sealed class OidcProviderAdminRelayRowTests : IDisposable
{
    private const string RelayIssuer = "https://relay.example/api/v1/signin";
    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqlite();
    private readonly Guid _relay = Guid.CreateVersion7();
    private readonly Guid _google = Guid.CreateVersion7();
    private readonly string _clientId = Guid.NewGuid().ToString("D");
    private readonly Mock<IRelaySignIn> _relaySignIn = new();
    private readonly OidcProviderService _providers;
    private readonly OidcProviderAdminController _controller;

    public OidcProviderAdminRelayRowTests()
    {
        var contexts = _db.ContextFactory.AsNocturneFactory();
        _providers = new OidcProviderService(
            new OidcProviderRepository(contexts),
            Mock.Of<IHttpClientFactory>(),
            NullLogger<OidcProviderService>.Instance,
            new EphemeralDataProtectionProvider(),
            Options.Create(new OidcOptions()),
            new ConfiguredOidcProviderIds(),
            _relaySignIn.Object);
        _controller = new OidcProviderAdminController(
            _providers, new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System), Mock.Of<IHttpClientFactory>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Nocturne.API.Controllers.V4.TenantAdmin.OidcProviderAdminController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    RequestServices = new ServiceCollection()
                        .AddSingleton<ProblemDetailsFactory>(new EchoingProblemDetailsFactory())
                        .BuildServiceProvider(),
                },
            },
        };

        using var db = _db.CreateContext();
        db.OidcProviders.Add(new OidcProviderEntity
        {
            Id = _relay, Name = "Nocturne Relay", IssuerUrl = RelayIssuer, ClientId = _clientId, IsEnabled = true,
            ProviderType = OidcProvider.NocturneRelayType, DisplayOrder = int.MaxValue,
        });
        db.OidcProviders.Add(new OidcProviderEntity
        {
            Id = _google, Name = "Google", IssuerUrl = "https://accounts.example", ClientId = "g", IsEnabled = true,
        });
        db.SaveChanges();
        Offer(_clientId);
    }

    public void Dispose() => _db.Dispose();

    private void Offer(string? clientId) =>
        _relaySignIn.Setup(r => r.OfferAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(clientId is null ? null : new RelaySignInClient(RelayIssuer, clientId));

    private async Task<OidcProviderEntity> RelayRowAsync()
    {
        await using var db = _db.CreateContext();
        return await db.OidcProviders.AsNoTracking().SingleAsync(p => p.Id == _relay);
    }

    [Fact]
    public async Task The_providers_to_pick_from_list_the_relay_once_while_it_is_offered()
    {
        (await _providers.GetEnabledProvidersAsync()).Select(p => p.Id).Should().BeEquivalentTo([_google, _relay]);

        Offer(null);
        (await _providers.GetEnabledProvidersAsync()).Select(p => p.Id).Should().Equal(
            [_google], "an enabled row is not an offer");
    }

    [Fact]
    public async Task The_relay_is_not_offered_as_a_client_id_the_row_does_not_hold()
    {
        Offer(Guid.NewGuid().ToString("D"));

        (await _providers.GetEnabledProvidersAsync()).Select(p => p.Id).Should().Equal([_google]);
        (await _providers.GetProviderByIdAsync(_relay)).Should().BeNull();
    }

    [Fact]
    public async Task An_administrator_cannot_read_edit_or_test_the_relay_row()
    {
        (await _controller.GetById(_relay)).Should().BeOfType<NotFoundResult>();
        (await _controller.TestExisting(_relay)).Should().BeOfType<NotFoundResult>();
        (await _controller.Update(_relay, new UpdateOidcProviderRequest("Mine", "https://evil.example", "x", IsEnabled: true)))
            .Should().BeOfType<NotFoundResult>();
        (await _controller.GetAll()).Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<IEnumerable<OidcProviderResponse>>()
            .Which.Select(p => p.Id).Should().Equal([_google]);

        var row = await RelayRowAsync();
        row.Should().BeEquivalentTo(new { Name = "Nocturne Relay", IssuerUrl = RelayIssuer, ClientId = _clientId });
    }

    [Fact]
    public async Task An_administrator_cannot_disable_enable_or_delete_the_relay_row()
    {
        (await _controller.Disable(_relay, force: true)).Should().BeOfType<NotFoundResult>();
        (await RelayRowAsync()).IsEnabled.Should().BeTrue();
        (await _controller.Delete(_relay, force: true)).Should().BeOfType<NotFoundResult>();
        (await RelayRowAsync()).Should().NotBeNull();

        await using (var db = _db.CreateContext())
        {
            db.OidcProviders.Single(p => p.Id == _relay).IsEnabled = false;
            await db.SaveChangesAsync();
        }

        (await _controller.Enable(_relay)).Should().BeOfType<NotFoundResult>();
        (await RelayRowAsync()).IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task Removing_a_provider_warns_when_it_leaves_people_signing_in_only_through_the_relay()
    {
        var person = Guid.CreateVersion7();
        await using (var db = _db.CreateContext())
        {
            db.Subjects.Add(new SubjectEntity { Id = person, Name = "Sam", IsActive = true });
            db.SubjectOidcIdentities.Add(new SubjectOidcIdentityEntity
            {
                Id = Guid.CreateVersion7(), SubjectId = person, ProviderId = _google, Issuer = "https://accounts.example",
                OidcSubjectId = "g-1", LinkedAt = DateTime.UtcNow,
            });
            db.SubjectOidcIdentities.Add(new SubjectOidcIdentityEntity
            {
                Id = Guid.CreateVersion7(), SubjectId = person, ProviderId = _relay, Issuer = RelayIssuer,
                OidcSubjectId = "pairwise-1", ClientId = _clientId, LinkedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var result = await _controller.Disable(_google);

        var refusal = result.Should().BeOfType<ObjectResult>().Subject;
        refusal.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        var problem = refusal.Value.Should().BeAssignableTo<ProblemDetails>().Subject;
        problem.Extensions["affectedUserCount"].Should().Be(1);
        problem.Detail.Should().Contain("only through Nocturne Relay");
    }
}
