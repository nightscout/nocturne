using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Tests.Rls;

/// <summary>
/// A context reads its scope's reader when each connection opens, not when it is created: one made
/// before authentication is narrowed once the tenant, share and clamp are resolved. A connection
/// already open keeps the state it opened with, which is what
/// <see cref="RlsPinningExtensions.PinTenantAsync"/> is for.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class TenantReadContextLiveReadTests : IAsyncLifetime
{
    private readonly RlsCompletenessFixture _fx;
    private ServiceProvider _provider = null!;
    private Guid _tenant;

    public TenantReadContextLiveReadTests(RlsCompletenessFixture fx) => _fx = fx;

    public async Task InitializeAsync()
    {
        _provider = TenantReaderData.BuildProvider(_fx.AppConnectionString);
        _tenant = await TenantReaderData.SeedTenantAsync(_fx, _provider);
    }

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    [Fact]
    public async Task AContextCreatedBeforeAuthentication_IsNarrowedOnceTheScopeResolves()
    {
        await using var scope = _provider.CreateAsyncScope();
        await using var context = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync();

        (await TenantReaderData.CountAsync(context, _tenant)).Should().Be(ReaderCounts.Nothing,
            "nothing is resolved yet");

        TenantReaderData.Resolve(scope.ServiceProvider, _tenant);
        TenantReaderData.MarkShare(
            scope.ServiceProvider,
            ShareDataCategories.ComputeVisibleCategoriesCsv([Scope.StepCountRead]),
            fullHistory: false);

        (await TenantReaderData.CountAsync(context, _tenant)).Should().Be(
            new ReaderCounts(Steps: 1, Foods: 0, Notes: 0, Spans: 0));
    }

    /// <summary>
    /// One query, before and after the scope learns that its reader is a share: what a share may not have is off each row
    /// from then on, whether the context had read nothing or whole rows.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task AContextUsedBeforeItsReaderIsAShare_WithholdsFieldsFromThenOn(bool tenantKnown, bool tracked)
    {
        await SeedPumpAsync();
        await using var scope = _provider.CreateAsyncScope();
        if (tenantKnown)
            TenantReaderData.Resolve(scope.ServiceProvider, _tenant);
        await using var context = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
        Task<List<PumpSnapshotEntity>> ReadAsync() =>
            (tracked ? context.PumpSnapshots.AsTracking() : context.PumpSnapshots.AsNoTracking()).ToListAsync();

        (await ReadAsync()).Select(pump => pump.ScheduledBasalRate).Should().Equal(tenantKnown ? [1.2] : []);

        if (!tenantKnown)
            TenantReaderData.Resolve(scope.ServiceProvider, _tenant);
        TenantReaderData.MarkShare(
            scope.ServiceProvider,
            ShareDataCategories.ComputeVisibleCategoriesCsv([Scope.DevicesRead]),
            fullHistory: false);

        var served = (await ReadAsync()).Should().ContainSingle().Subject;
        served.Reservoir.Should().Be(90);
        (served.ScheduledBasalRate, served.ActiveProfileName).Should().Be((null, null));
        served.AdditionalPropertiesJson.Should().Contain("TempBasalAbsoluteRate").And.NotContain("BaseBasalRate");
        context.ChangeTracker.HasChanges().Should().BeFalse("what a share is not told must not be written back as empty");
    }

    /// <summary>A tracking query hands out a row it has as it is, so a context with one from before serves a share nothing.</summary>
    [Fact]
    public async Task AContextThatTracksWholeRows_IsRefusedToAShare()
    {
        await SeedPumpAsync();
        await using var scope = _provider.CreateAsyncScope();
        TenantReaderData.Resolve(scope.ServiceProvider, _tenant);
        await using var context = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync();
        (await context.PumpSnapshots.AsTracking().SingleAsync()).ScheduledBasalRate.Should().Be(1.2);

        TenantReaderData.MarkShare(
            scope.ServiceProvider,
            ShareDataCategories.ComputeVisibleCategoriesCsv([Scope.DevicesRead]),
            fullHistory: false);

        await FluentActions.Awaiting(() => context.PumpSnapshots.AsTracking().SingleAsync())
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*tracks rows it read whole*");
    }

    private async Task SeedPumpAsync()
    {
        await using (var seed = await _provider.GetRequiredService<INocturneDbContextFactory>().CreateForTenantAsync(_tenant))
        {
            seed.PumpSnapshots.Add(new PumpSnapshotEntity
            {
                Id = Guid.NewGuid(),
                Timestamp = DateTime.UtcNow,
                Reservoir = 90,
                ScheduledBasalRate = 1.2,
                ActiveProfileName = "Weekend",
                AdditionalPropertiesJson = """{"BaseBasalRate":1.2,"TempBasalAbsoluteRate":0.6}""",
            });
            await seed.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task AMemberClampAppliedAfterTheContextExists_NarrowsItsNextConnection()
    {
        await using var scope = _provider.CreateAsyncScope();
        TenantReaderData.Resolve(scope.ServiceProvider, _tenant);
        await using var context = await scope.ServiceProvider
            .GetRequiredService<INocturneDbContextFactory>().CreateAsync();

        (await TenantReaderData.CountAsync(context, _tenant)).Should().Be(ReaderCounts.Owner);

        scope.ServiceProvider.GetRequiredService<ICategoryReadContext>().ClampMemberHistory();

        (await TenantReaderData.CountAsync(context, _tenant)).Should().Be(ReaderCounts.Clamped);
    }

    [Fact]
    public async Task AnOpenConnection_KeepsTheStateItOpenedWith_UntilPinned()
    {
        await using var scope = _provider.CreateAsyncScope();
        await using var context = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>().CreateAsync();

        await context.Database.OpenConnectionAsync();
        try
        {
            TenantReaderData.Resolve(scope.ServiceProvider, _tenant);

            context.TenantId.Should().Be(_tenant, "the property reads the scope live");
            (await TenantReaderData.CountAsync(context, _tenant)).Should().Be(ReaderCounts.Nothing,
                "the GUC was written when the connection opened, before the tenant was resolved");

            await context.PinTenantAsync(_tenant);

            (await TenantReaderData.CountAsync(context, _tenant)).Should().Be(ReaderCounts.Owner);
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }
}
