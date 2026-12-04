using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// <see cref="V4ToLegacyProjectionService.GetStateSpanTombstonesAsync"/> on PostgreSQL under the
/// runtime role: the deleted spans a treatment id names are those a served category holds under it,
/// and neither a live span nor a deleted span of a category no treatment is served from.
/// </summary>
[Trait("Category", "Integration")]
public class V4ToLegacyProjectionServiceTombstonePostgresTests(V4ToLegacyProjectionServiceTombstonePostgresTests.Database database)
    : IClassFixture<V4ToLegacyProjectionServiceTombstonePostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("state_span_tombstones");

    private const string TreatmentId = "override-1";

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private V4ToLegacyProjectionService Projection(Guid tenant) => new(
        Mock.Of<IBolusRepository>(), Mock.Of<ICarbIntakeRepository>(), Mock.Of<IBGCheckRepository>(),
        Mock.Of<INoteRepository>(), Mock.Of<IDeviceEventRepository>(), Mock.Of<ITempBasalRepository>(),
        Mock.Of<IBolusCalculationRepository>(), Mock.Of<IProfileActivationRepository>(),
        Mock.Of<ITreatmentFoodService>(), new SuppliedContextFactory(() => Context(tenant)),
        NullLogger<V4ToLegacyProjectionService>.Instance);

    private static StateSpanEntity Span(Guid tenant, StateSpanCategory category, DateTime? deletedAt) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        Category = category.ToString(),
        State = "Active",
        StartTimestamp = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc),
        LegacyId = TreatmentId,
        MetadataJson = StateSpanMetadataExtensions.TreatmentsCollectionJson,
        DeletedAt = deletedAt,
    };

    [Fact]
    public async Task GetStateSpanTombstonesAsync_AnswersOnlyTheDeletedSpansOfAServedCategory()
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, tenant);
        var deleted = Span(tenant, StateSpanCategory.Override, DateTime.UtcNow);
        await using (var db = Context(tenant))
        {
            db.StateSpans.AddRange(
                deleted,
                Span(tenant, StateSpanCategory.Override, null),
                Span(tenant, StateSpanCategory.PumpMode, DateTime.UtcNow));
            db.Entry(deleted).Property<bool>(NocturneDbContext.DeletedByUserProperty).CurrentValue = true;
            await db.SaveChangesAsync();
        }

        var tombstones = await Projection(tenant).GetStateSpanTombstonesAsync(TreatmentId);

        tombstones.Should().ContainSingle().Which.Should().Be(
            new StoredTombstone("state_spans", deleted.Id, null, DeletedByUser: true));
    }
}
