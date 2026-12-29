using FluentAssertions;
using Nocturne.API.Multitenancy;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Multitenancy;

[Trait("Category", "Unit")]
public class OnlySiteTests
{
    [Theory]
    [InlineData(null, true)]
    [InlineData("demo", true)]
    [InlineData("inactive", false)]
    [InlineData("active", false)]
    public async Task ASiteIsTheOnlyOne_besideNoneButTheDemo(string? other, bool only)
    {
        using var db = TestDbContextFactory.CreateSqlite();
        var site = Guid.CreateVersion7();
        await using var context = db.CreateContext(site);
        if (!context.Tenants.Any(t => t.Id == site))
            context.Tenants.Add(new TenantEntity { Id = site, Slug = "mine", DisplayName = "Mine" });
        var otherId = Guid.CreateVersion7();
        if (other is not null)
            context.Tenants.Add(new TenantEntity
            {
                Id = otherId, Slug = "other", DisplayName = "Other", IsDemo = other == "demo", IsActive = other != "inactive",
            });
        await context.SaveChangesAsync();

        (await AskAsync(SettableTenantAccessor.Resolved(site))).Should().Be(only);
        (await AskAsync(SettableTenantAccessor.Resolved(otherId))).Should().BeFalse("a demo is not the site the settings are for");
        (await AskAsync(new SettableTenantAccessor())).Should().BeFalse();

        Task<bool> AskAsync(SettableTenantAccessor tenant) =>
            new OnlySite(tenant, new TenantRepository(context.AsFactory())).IsAsync(CancellationToken.None);
    }
}
