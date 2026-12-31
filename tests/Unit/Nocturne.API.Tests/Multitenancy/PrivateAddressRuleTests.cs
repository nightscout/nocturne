using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Extensions;
using Nocturne.API.Multitenancy;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Outbound;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Multitenancy;

[Trait("Category", "Unit")]
public sealed class PrivateAddressRuleTests : IDisposable
{
    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqlite();
    private readonly NocturneDbContext _context;
    private readonly FakeTimeProvider _time = new();
    private readonly ServiceProvider _services;
    private readonly PrivateAddressRule _rule;

    public PrivateAddressRuleTests()
    {
        var site = Guid.CreateVersion7();
        _context = _db.CreateContext(site);
        if (!_context.Tenants.Any(t => t.Id == site))
            Add("mine");
        _services = new ServiceCollection()
            .AddScoped<ITenantRepository>(_ => new TenantRepository(_context.AsFactory()))
            .AddScoped<ITenantAccessor>(_ => new SettableTenantAccessor())
            .AddScoped<ICategoryReadContext>(_ => new Nocturne.Infrastructure.Data.Services.CategoryReadContext())
            .BuildServiceProvider();
        _rule = new PrivateAddressRule(_services.GetRequiredService<IServiceScopeFactory>(), _time);
    }

    public void Dispose()
    {
        _services.Dispose();
        _context.Dispose();
        _db.Dispose();
    }

    private void Add(string slug, bool isDemo = false)
    {
        _context.Tenants.Add(new TenantEntity { Id = Guid.CreateVersion7(), Slug = slug, DisplayName = slug, IsDemo = isDemo });
        _context.SaveChanges();
    }

    private async Task<bool> PermitsAsync(string target = "http://192.168.1.20:1337/api/v1/status") =>
        await _rule.PermitsAsync(new Uri(target), CancellationToken.None);

    [Fact]
    public async Task A_server_with_one_site_beside_the_demo_permits_every_flow()
    {
        Add("demo", isDemo: true);

        (await PermitsAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task A_server_with_several_sites_permits_only_what_the_permit_of_the_flow_covers()
    {
        Add("other");

        (await PermitsAsync()).Should().BeFalse();
        using (PrivateAddressPermit.Enter(["http://192.168.1.20:1337"]))
        {
            (await PermitsAsync()).Should().BeTrue();
            (await PermitsAsync("http://192.168.1.21:1337/api/v1/status")).Should().BeFalse();
        }

        (await PermitsAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_second_site_counts_once_the_last_count_has_aged()
    {
        (await PermitsAsync()).Should().BeTrue();
        Add("other");

        _time.Advance(PrivateAddressRule.CountLifetime);

        (await PermitsAsync()).Should().BeFalse();
    }

    /// <summary>The connector clients register a rule that permits everything for a host that has no sites to count.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_API_answers_with_this_rule_whatever_registers_first(bool connectorsFirst)
    {
        var services = new ServiceCollection();
        if (connectorsFirst)
            services.AddMigrationServices();
        services.AddAuthenticationAndIdentity(new ConfigurationBuilder().Build());
        if (!connectorsFirst)
            services.AddMigrationServices();

        services.Last(d => d.ServiceType == typeof(IPrivateAddressRule)).ImplementationType.Should().Be<PrivateAddressRule>();
    }
}
