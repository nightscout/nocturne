using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services;
using Nocturne.Infrastructure.Shared.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services;

[Trait("Category", "Integration")]
public class PlatformSettingsSavePostgresTests(PlatformSettingsSavePostgresTests.Database database)
    : IClassFixture<PlatformSettingsSavePostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("platform_settings_save");

    [Fact]
    public async Task A_save_that_waited_on_another_keeps_the_field_the_other_replaced()
    {
        var service = new PlatformSettingsService(
            new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, Guid.Empty)),
            new SecretEncryptionService(
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["INSTANCE_KEY"] = "test-instance-key" }).Build(), NullLogger<SecretEncryptionService>.Instance),
            Options.Create(new BaseDomainOptions { BaseDomain = "nocturne.example" }));
        await service.UpsertAsync("slack", true, new() { ["botToken"] = "token-1", ["signingSecret"] = "secret-1" });

        // A row lock on the stored settings holds the first save at its write, after it has read them.
        await using var holding = TestContexts.Context(database.MigratorConnectionString, Guid.Empty);
        await using var held = await holding.Database.BeginTransactionAsync();
        await holding.Database.ExecuteSqlRawAsync("SELECT 1 FROM platform_settings WHERE category = 'slack' FOR UPDATE");

        var first = service.UpsertAsync("slack", true, new() { ["botToken"] = "token-2" });
        await PostgresLockWaits.UntilWaitingAsync(database.AppConnectionString, 1, first);
        var second = service.UpsertAsync("slack", true, new() { ["signingSecret"] = "secret-2" });
        await PostgresLockWaits.UntilWaitingAsync(database.AppConnectionString, 2, first, second);
        await held.RollbackAsync();
        await Task.WhenAll(first, second).WaitAsync(Eventually.DefaultPatience);

        (await service.GetCredentialsAsync("slack"))!.Fields.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["botToken"] = "token-2",
            ["signingSecret"] = "secret-2",
        });
    }
}
