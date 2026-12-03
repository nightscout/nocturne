using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// Two first saves of a tenant's matching settings, the first held uncommitted until the second is
/// blocked. Without the save lock the second inserts a row of its own and fails on the primary key
/// once the first commits.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class MyFitnessPalMatchingSettingsConcurrencyTests : ApiIntegrationTestBase
{
    public MyFitnessPalMatchingSettingsConcurrencyTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    [Fact]
    public async Task SaveSettingsAsync_TwoFirstSavesWhileFirstUncommitted_TheSecondLands()
    {
        await using (var clear = Fixture.CreateDbContext(Fixture.TenantId))
        {
            await clear.MyFitnessPalMatchingSettings.ExecuteDeleteAsync();
        }

        await using var seed = Fixture.CreateDbContext(Fixture.TenantId);
        var contexts = new TestNocturneDbContextFactory(seed);
        var held = contexts.CreateUndisposed();
        var racer = contexts.CreateUndisposed();
        Task? secondTask = null;
        try
        {
            await racer.Database.OpenConnectionAsync();
            var racerPid = await racer.Database
                .SqlQuery<int>($"""SELECT pg_backend_pid() AS "Value" """)
                .SingleAsync();

            await held.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var transaction = await held.Database.BeginTransactionAsync();
                await Service(new SuppliedContextFactory(() => held))
                    .SaveSettingsAsync(Settings(windowMinutes: 15));

                secondTask = Service(new SuppliedContextFactory(() => racer))
                    .SaveSettingsAsync(Settings(windowMinutes: 45));
                await PostgresLockWaits.UntilSessionBlockedAsync(Fixture.AppConnectionString, racerPid, secondTask);

                await transaction.CommitAsync();
            });
            await secondTask!.WaitAsync(Eventually.DefaultPatience);
        }
        finally
        {
            await held.Database.CloseConnectionAsync();
            await racer.Database.CloseConnectionAsync();
        }

        await using var read = Fixture.CreateDbContext(Fixture.TenantId);
        var stored = await Service(new TestNocturneDbContextFactory(read)).GetSettingsAsync();
        stored!.MatchTimeWindowMinutes.Should().Be(45);
    }

    private static MyFitnessPalMatchingSettings Settings(int windowMinutes) =>
        new() { MatchTimeWindowMinutes = windowMinutes };

    private static MyFitnessPalMatchingSettingsService Service(INocturneDbContextFactory contexts) =>
        new(new MyFitnessPalMatchingSettingsRepository(contexts), NullLogger<MyFitnessPalMatchingSettingsService>.Instance);
}
