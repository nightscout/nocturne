using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// A treatment's state span stored under the upper case of a uuid, before the legacy id backfill reached
/// it, is found by either case of that uuid and not mistaken for another span stored beside it.
/// </summary>
[Trait("Category", "Unit")]
public class ProjectedStateSpanLegacyIdCaseTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-00000000000d");

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly V4ToLegacyProjectionService _projection;

    public ProjectedStateSpanLegacyIdCaseTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _projection = new V4ToLegacyProjectionService(
            Mock.Of<IBolusRepository>(), Mock.Of<ICarbIntakeRepository>(), Mock.Of<IBGCheckRepository>(),
            Mock.Of<INoteRepository>(), Mock.Of<IDeviceEventRepository>(), Mock.Of<ITempBasalRepository>(),
            Mock.Of<IBolusCalculationRepository>(), ProfileActivationTestDeps.Repository(_context),
            Mock.Of<ITreatmentFoodService>(), _context.AsFactory(), NullLogger<V4ToLegacyProjectionService>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task StoreUpperAsync(string legacyId, string state)
    {
        var span = new StateSpanEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            Category = nameof(StateSpanCategory.Override),
            State = state,
            StartTimestamp = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc),
            Source = "loop",
            LegacyId = legacyId,
            MetadataJson = StateSpanMetadataExtensions.TreatmentsCollectionJson,
        };
        _context.StateSpans.Add(span);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        await _context.Database.ExecuteSqlRawAsync(
            "UPDATE state_spans SET original_id = upper(original_id) WHERE id = {0}", span.Id);
    }

    [Theory]
    [InlineData("0b8e9f7a1c2d4e3f8a9b0c1d2e3f4a5b", false)]
    [InlineData("0b8e9f7a1c2d4e3f8a9b0c1d2e3f4a5b", true)]
    [InlineData("0b8e9f7a-1c2d-4e3f-8a9b-0c1d2e3f4a5b", false)]
    [InlineData("0b8e9f7a-1c2d-4e3f-8a9b-0c1d2e3f4a5b", true)]
    public async Task ASpanStoredUnderTheUpperCaseOfAUuidIsFoundByEitherCase(string uuid, bool sentUpper)
    {
        await StoreUpperAsync("1c9f0a8b2d3e4f5a9b0c1d2e3f4a5b6c", "Unrelated");
        await StoreUpperAsync(uuid, "Wanted");
        var sent = sentUpper ? uuid.ToUpperInvariant() : uuid;

        (await _projection.GetStateSpanTreatmentIdAsync(sent)).Should().Be(uuid);
        (await _projection.GetStateSpanTreatmentIdsAsync([sent])).Values.Should().Equal(uuid);
    }
}
