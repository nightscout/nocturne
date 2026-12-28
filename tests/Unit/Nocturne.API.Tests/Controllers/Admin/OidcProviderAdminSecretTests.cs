using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Controllers.V4.TenantAdmin;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.Admin;

/// <summary>What an update does to the stored client secret: keeps it, replaces it, or removes it.</summary>
[Trait("Category", "Unit")]
public sealed class OidcProviderAdminSecretTests : IDisposable
{
    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqlite();
    private readonly OidcProviderService _service;
    private readonly OidcProviderAdminController _controller;

    public OidcProviderAdminSecretTests()
    {
        _service = new OidcProviderService(
            new OidcProviderRepository(TestDbContextFactory.ForOptions(_db.Options)),
            Mock.Of<IHttpClientFactory>(),
            NullLogger<OidcProviderService>.Instance,
            new EphemeralDataProtectionProvider(),
            Options.Create(new OidcOptions()),
            new ConfiguredOidcProviderIds(),
            Mock.Of<IRelaySignIn>());
        _controller = new OidcProviderAdminController(
            _service, Mock.Of<ISubjectRepository>(), Mock.Of<IHttpClientFactory>(),
            NullLogger<OidcProviderAdminController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    public void Dispose() => _db.Dispose();

    private async Task<Guid> ProviderAsync() =>
        (await _service.CreateProviderAsync(new OidcProvider
        {
            Name = "IdP",
            IssuerUrl = "https://idp.example",
            ClientId = "c",
            ClientSecret = "stored",
            IsEnabled = true,
        })).Id;

    private static UpdateOidcProviderRequest Request(
        string? secret = null, bool remove = false, OidcProviderType type = OidcProviderType.Oidc,
        string issuer = "https://idp.example", string? tokenEndpoint = null) =>
        new("IdP", issuer, "c", ClientSecret: secret, ProviderType: type, RemoveClientSecret: remove,
            OAuth2: tokenEndpoint is null ? null : new OAuth2ProviderSettings { TokenEndpoint = tokenEndpoint });

    private async Task<string?> StoredSecretAsync(Guid id) => (await _service.GetProviderByIdAsync(id))!.ClientSecret;

    [Theory]
    [InlineData(null, false, "stored")]
    [InlineData("", false, "stored")]
    [InlineData("new", false, "new")]
    [InlineData(null, true, null)]
    [InlineData("", true, null)]
    public async Task An_update_keeps_replaces_or_removes_the_secret(string? sent, bool remove, string? stored)
    {
        var id = await ProviderAsync();

        var result = await _controller.Update(id, Request(sent, remove));

        result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<OidcProviderResponse>()
            .Which.HasSecret.Should().Be(stored is not null);
        (await StoredSecretAsync(id)).Should().Be(stored);
    }

    [Theory]
    [InlineData("new", OidcProviderType.Oidc)]
    [InlineData(null, OidcProviderType.Apple)]
    public async Task A_removal_beside_a_new_secret_or_for_Apple_is_refused_and_changes_nothing(
        string? sent, OidcProviderType type)
    {
        var id = await ProviderAsync();

        (await _controller.Update(id, Request(sent, remove: true, type))).ShouldBeProblem(StatusCodes.Status400BadRequest);

        (await StoredSecretAsync(id)).Should().Be("stored");
        (await _service.GetProviderByIdAsync(id))!.ProviderType.Should().Be(OidcProviderType.Oidc);
    }

    [Theory]
    [InlineData("https://other.example", OidcProviderType.Oidc, null)]
    [InlineData("https://idp.example", OidcProviderType.OAuth2, "https://other.example/token")]
    public async Task A_provider_moved_to_another_server_asks_for_the_secret_again(
        string issuer, OidcProviderType type, string? tokenEndpoint)
    {
        var id = await ProviderAsync();
        UpdateOidcProviderRequest Moved(string? secret = null, bool remove = false) =>
            Request(secret, remove, type, issuer, tokenEndpoint);

        (await _controller.Update(id, Moved())).ShouldBeProblem(StatusCodes.Status400BadRequest);
        (await _service.GetProviderByIdAsync(id))!.IssuerUrl.Should().Be("https://idp.example");
        (await StoredSecretAsync(id)).Should().Be("stored");

        (await _controller.Update(id, Moved("new"))).Should().BeOfType<OkObjectResult>();
        (await StoredSecretAsync(id)).Should().Be("new");
    }

    [Fact]
    public async Task A_provider_moved_to_another_server_may_drop_its_secret()
    {
        var id = await ProviderAsync();

        (await _controller.Update(id, Request(remove: true, issuer: "https://other.example"))).Should().BeOfType<OkObjectResult>();

        (await StoredSecretAsync(id)).Should().BeNull();
    }

    /// <summary>The secret read for the edit can be older than the stored one, so it is not written back.</summary>
    [Theory]
    [InlineData("https://idp.example")]
    [InlineData("https://idp.example/")]
    public async Task An_edit_without_a_secret_writes_none(string issuer)
    {
        var id = await ProviderAsync();
        var providers = new Mock<IOidcProviderService>();
        providers.Setup(p => p.GetProviderByIdAsync(id)).Returns(() => _service.GetProviderByIdAsync(id));
        string? written = "not called";
        providers.Setup(p => p.UpdateProviderAsync(It.IsAny<OidcProvider>(), false))
            .Callback((OidcProvider p, bool _) => written = p.ClientSecret)
            .ReturnsAsync((OidcProvider p, bool _) => p);
        var controller = new OidcProviderAdminController(
            providers.Object, Mock.Of<ISubjectRepository>(), Mock.Of<IHttpClientFactory>(),
            NullLogger<OidcProviderAdminController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        await controller.Update(id, Request(issuer: issuer));

        written.Should().BeNull();
    }
}
