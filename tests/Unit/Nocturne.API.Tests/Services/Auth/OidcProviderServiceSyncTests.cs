using Nocturne.API.Services.Relay;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Infrastructure.Data.Extensions;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Xunit;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// Exercises <see cref="OidcProviderService.SyncConfigProvidersAsync"/> against a real
/// EF InMemory <see cref="IDbContextFactory{TContext}"/>.
/// </summary>
public class OidcProviderServiceSyncTests
{
    private static ServiceProvider BuildServices(string databaseName, params OidcProviderConfig[] providers)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<OidcOptions>(options =>
        {
            foreach (var provider in providers)
            {
                options.Providers.Add(provider);
            }
        });
        services.AddDbContextFactory<NocturneDbContext>(options =>
            options.UseInMemoryDatabase(databaseName));
        services.AddDataServices();
        services.AddSingleton(AccountLinkRoutes.Off);
        services.AddSingleton<ConfiguredOidcProviderIds>();
        return services.BuildServiceProvider();
    }

    private static OidcProviderService ServiceOver(ServiceProvider services) => new(
        services.GetRequiredService<IOidcProviderRepository>(),
        Mock.Of<IHttpClientFactory>(),
        NullLogger<OidcProviderService>.Instance,
        new EphemeralDataProtectionProvider(),
        services.GetRequiredService<IOptions<OidcOptions>>(),
        services.GetRequiredService<ConfiguredOidcProviderIds>(),
        Mock.Of<IRelaySignIn>());

    private static OidcProviderConfig Config(string issuer) => new()
    {
        Name = issuer,
        IssuerUrl = issuer,
        ClientId = "nocturne",
    };

    private static async Task SeedProviderAsync(
        IDbContextFactory<NocturneDbContext> factory, string issuer, bool isEnabled)
    {
        await using var db = await factory.CreateDbContextAsync();
        db.OidcProviders.Add(new OidcProviderEntity
        {
            Id = OidcProviderService.CreateDeterministicGuid(issuer),
            Name = issuer,
            IssuerUrl = issuer,
            ClientId = "nocturne",
            IsEnabled = isEnabled,
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SyncConfigProvidersAsync_DisablesDbProviderAbsentFromConfig()
    {
        var databaseName = $"OidcSync_{Guid.NewGuid()}";
        var configuredIssuer = "https://a.example";
        var absentIssuer = "https://b.example";
        using var services = BuildServices(databaseName, Config(configuredIssuer));
        var factory = services.GetRequiredService<IDbContextFactory<NocturneDbContext>>();
        await SeedProviderAsync(factory, absentIssuer, isEnabled: true);

        await OidcProviderService.SyncConfigProvidersAsync(services);

        await using var db = await factory.CreateDbContextAsync();
        var configured = await db.OidcProviders.SingleAsync(p => p.IssuerUrl == configuredIssuer);
        configured.IsEnabled.Should().BeTrue();
        var absent = await db.OidcProviders.SingleAsync(p => p.IssuerUrl == absentIssuer);
        absent.IsEnabled.Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SyncConfigProvidersAsync_WithNoConfiguredProviders_LeavesDbProvidersEnabled()
    {
        var databaseName = $"OidcSync_{Guid.NewGuid()}";
        var dbManagedIssuer = "https://b.example";
        using var services = BuildServices(databaseName);
        var factory = services.GetRequiredService<IDbContextFactory<NocturneDbContext>>();
        await SeedProviderAsync(factory, dbManagedIssuer, isEnabled: true);

        await OidcProviderService.SyncConfigProvidersAsync(services);

        await using var db = await factory.CreateDbContextAsync();
        var row = await db.OidcProviders.SingleAsync(p => p.IssuerUrl == dbManagedIssuer);
        row.IsEnabled.Should().BeTrue();
    }

    [Theory]
    [InlineData("https://a.example/", "https://a.example")]
    [InlineData("https://a.example", "https://a.example/")]
    [Trait("Category", "Unit")]
    public async Task SyncConfigProvidersAsync_KeepsOneProviderAndItsLinkedIdentitiesWhenTheTrailingSlashChanges(
        string firstSpelling, string secondSpelling)
    {
        var databaseName = $"OidcSync_{Guid.NewGuid()}";
        Guid subjectId;
        Guid providerId;

        using (var first = BuildServices(databaseName, Config(firstSpelling)))
        {
            await OidcProviderService.SyncConfigProvidersAsync(first);
            var factory = first.GetRequiredService<IDbContextFactory<NocturneDbContext>>();
            await using var db = await factory.CreateDbContextAsync();
            providerId = (await db.OidcProviders.SingleAsync()).Id;
            subjectId = Guid.CreateVersion7();
            db.Subjects.Add(new SubjectEntity { Id = subjectId, Name = "linked" });
            db.SubjectOidcIdentities.Add(new SubjectOidcIdentityEntity
            {
                Id = Guid.CreateVersion7(),
                SubjectId = subjectId,
                ProviderId = providerId,
                OidcSubjectId = "sub",
                Issuer = "https://a.example",
                LinkedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        using var second = BuildServices(databaseName, Config(secondSpelling));
        await OidcProviderService.SyncConfigProvidersAsync(second);

        await using var check = await second.GetRequiredService<IDbContextFactory<NocturneDbContext>>().CreateDbContextAsync();
        var provider = await check.OidcProviders.SingleAsync();
        provider.Id.Should().Be(providerId);
        provider.IssuerUrl.Should().Be("https://a.example");
        provider.IsEnabled.Should().BeTrue();
        (await check.SubjectOidcIdentities.SingleAsync()).ProviderId.Should().Be(providerId);
    }

    [Theory]
    [InlineData("https://dup.example", "https://dup.example/")]
    [InlineData("https://dup.example", " https://dup.example ")]
    [InlineData("https://dup.example", "https://dup.example")]
    [Trait("Category", "Unit")]
    public void TwoProvidersWhoseIssuersAreTheSameOnceStoredAreRefusedAtBinding(string first, string second)
    {
        using var services = ServicesWithProviders(first, second);

        var reading = () => services.GetRequiredService<IOptions<OidcOptions>>().Value;

        reading.Should().Throw<OptionsValidationException>()
            .Which.Message.Should().Contain("Oidc:Providers:0 (Idp 0) and Oidc:Providers:1 (Idp 1) have the same issuer https://dup.example.");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ProvidersWithDifferentIssuersAreAcceptedAtBinding()
    {
        using var services = ServicesWithProviders("https://a.example", "https://b.example");

        var reading = () => services.GetRequiredService<IOptions<OidcOptions>>().Value;

        reading.Should().NotThrow();
    }

    private static ServiceProvider ServicesWithProviders(params string[] issuers)
    {
        var settings = new Dictionary<string, string?>();
        for (var i = 0; i < issuers.Length; i++)
        {
            settings[$"Oidc:Providers:{i}:Name"] = $"Idp {i}";
            settings[$"Oidc:Providers:{i}:IssuerUrl"] = issuers[i];
        }
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new ServiceCollection().AddAuthenticationAndIdentity(config).BuildServiceProvider();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task A_configured_provider_is_served_under_the_id_of_the_row_the_sync_kept_and_not_before_it()
    {
        using var services = BuildServices($"OidcSync_{Guid.NewGuid()}", Config("https://a.example"));
        var keptId = Guid.CreateVersion7();
        var factory = services.GetRequiredService<IDbContextFactory<NocturneDbContext>>();
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.OidcProviders.Add(new OidcProviderEntity
            {
                Id = keptId,
                Name = "old",
                IssuerUrl = "https://a.example/",
                ClientId = "nocturne",
                IsEnabled = true,
            });
            await db.SaveChangesAsync();
        }
        var service = ServiceOver(services);
        (await service.GetEnabledProvidersAsync()).Should().BeEmpty("no row is synced yet, so no id can be served");

        await OidcProviderService.SyncConfigProvidersAsync(services);

        keptId.Should().NotBe(OidcProviderService.CreateDeterministicGuid("https://a.example"));
        (await service.GetEnabledProvidersAsync()).Single().Id.Should().Be(keptId);
        (await service.GetAllProvidersAsync()).Single().Id.Should().Be(keptId);
        (await service.GetProviderByIdAsync(keptId))!.IssuerUrl.Should().Be("https://a.example");
        (await service.GetProviderByIdAsync(OidcProviderService.CreateDeterministicGuid("https://a.example"))).Should().BeNull();
    }
}
