using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.Infrastructure.Data.Tests.V4Goldens;

/// <summary>
/// A Nightscout import stores every treatment with no data source, so two copies Nightscout holds of one
/// Loop bolus or carb entry (one syncIdentifier, two <c>_id</c>s) both fit the source-scoped unique sync-key
/// index. The Nightscout connector then pulls the same documents and its legacy-id upsert re-attributes each
/// row to <c>nightscout-connector</c>. The first copy to reach that key takes it, and every other copy keeps
/// the key it was stored with.
/// </summary>
[Trait("Category", "Integration")]
[Collection("V4 goldens")]
public class ImportedSyncKeyReattributionTests(V4GoldenFixture fx)
{
    private static readonly DateTime At = new(2026, 5, 7, 21, 42, 50, DateTimeKind.Utc);
    private const string LoopSyncId = "f401d78a923c48a89acde7b840589bff";
    private const string Connector = "nightscout-connector";
    private const string First = "69fd089dab6bcc48295651d2";
    private const string Second = "69fd089dab6bcc48295651d0";

    private static Bolus BolusCopy(string legacyId, string? dataSource) => new()
    {
        Timestamp = At,
        Insulin = 0.5,
        DataSource = dataSource,
        SyncIdentifier = LoopSyncId,
        LegacyId = legacyId,
    };

    private static CarbIntake CarbCopy(string legacyId, string? dataSource) => new()
    {
        Timestamp = At,
        Carbs = 12,
        DataSource = dataSource,
        SyncIdentifier = LoopSyncId,
        LegacyId = legacyId,
    };

    [Fact]
    public async Task BolusResend_OfTwoImportedCopiesInOneBatch_ReattributesOnlyTheFirst()
    {
        var tenant = Guid.NewGuid();
        using var scope = await fx.BeginTenantScopeAsync(tenant);
        var repo = scope.ServiceProvider.GetRequiredService<IBolusRepository>();
        await repo.BulkCreateAsync([BolusCopy(First, null), BolusCopy(Second, null)], WriteOrigin.Backfill, CancellationToken.None);

        var resend = () => repo.BulkUpsertAsync(
            [BolusCopy(First, Connector), BolusCopy(Second, Connector)], WriteOrigin.Backfill, CancellationToken.None);

        await resend.Should().NotThrowAsync();
        var sources = await fx.QueryAsync(tenant, ctx => ctx.Boluses.AsNoTracking()
            .ToDictionaryAsync(b => b.LegacyId!, b => b.DataSource));
        sources.Should().BeEquivalentTo(new Dictionary<string, string?> { [First] = Connector, [Second] = null },
            "the resend updates the stored copies, inserts nothing, and moves only one copy onto the connector's key");
    }

    [Fact]
    public async Task BolusResend_OfAnImportedCopy_WhoseKeyAnotherCopyAlreadyHolds_KeepsItsStoredKey()
    {
        var tenant = Guid.NewGuid();
        using var scope = await fx.BeginTenantScopeAsync(tenant);
        var repo = scope.ServiceProvider.GetRequiredService<IBolusRepository>();
        await repo.BulkCreateAsync([BolusCopy(First, Connector), BolusCopy(Second, null)], WriteOrigin.Backfill, CancellationToken.None);

        var resend = () => repo.BulkUpsertAsync([BolusCopy(Second, Connector)], WriteOrigin.Backfill, CancellationToken.None);

        await resend.Should().NotThrowAsync();
        var sources = await fx.QueryAsync(tenant, ctx => ctx.Boluses.AsNoTracking()
            .ToDictionaryAsync(b => b.LegacyId!, b => b.DataSource));
        sources.Should().BeEquivalentTo(new Dictionary<string, string?> { [First] = Connector, [Second] = null });
    }

    [Fact]
    public async Task CarbIntakeResend_OfTwoImportedCopiesInOneBatch_ReattributesOnlyTheFirst()
    {
        var tenant = Guid.NewGuid();
        using var scope = await fx.BeginTenantScopeAsync(tenant);
        var repo = scope.ServiceProvider.GetRequiredService<ICarbIntakeRepository>();
        await repo.BulkCreateAsync([CarbCopy(First, null), CarbCopy(Second, null)], WriteOrigin.Backfill, CancellationToken.None);

        var resend = () => repo.BulkUpsertAsync(
            [CarbCopy(First, Connector), CarbCopy(Second, Connector)], WriteOrigin.Backfill, CancellationToken.None);

        await resend.Should().NotThrowAsync();
        var sources = await fx.QueryAsync(tenant, ctx => ctx.CarbIntakes.AsNoTracking()
            .ToDictionaryAsync(c => c.LegacyId!, c => c.DataSource));
        sources.Should().BeEquivalentTo(new Dictionary<string, string?> { [First] = Connector, [Second] = null });
    }

    [Fact]
    public async Task CarbIntakeResend_OfAnImportedCopy_WhoseKeyAnotherCopyAlreadyHolds_KeepsItsStoredKey()
    {
        var tenant = Guid.NewGuid();
        using var scope = await fx.BeginTenantScopeAsync(tenant);
        var repo = scope.ServiceProvider.GetRequiredService<ICarbIntakeRepository>();
        await repo.BulkCreateAsync([CarbCopy(First, Connector), CarbCopy(Second, null)], WriteOrigin.Backfill, CancellationToken.None);

        var resend = () => repo.BulkUpsertAsync([CarbCopy(Second, Connector)], WriteOrigin.Backfill, CancellationToken.None);

        await resend.Should().NotThrowAsync();
        var sources = await fx.QueryAsync(tenant, ctx => ctx.CarbIntakes.AsNoTracking()
            .ToDictionaryAsync(c => c.LegacyId!, c => c.DataSource));
        sources.Should().BeEquivalentTo(new Dictionary<string, string?> { [First] = Connector, [Second] = null });
    }
}
