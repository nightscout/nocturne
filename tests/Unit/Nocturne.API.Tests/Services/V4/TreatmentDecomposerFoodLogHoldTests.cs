using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// A legacy write that edits a served food log holds it (<see cref="FoodLogCarbHolds"/>), as a V4 edit does:
/// a person's change to a served entry is never served in place.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentDecomposerFoodLogHoldTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTime At = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
    private const string LegacyId = "6500000000000000000000f1";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly TestNocturneDbContextFactory _factory;
    private readonly IAuditContext _audit = new AuditContext();
    private readonly Guid _entryId = Guid.NewGuid();
    private readonly Guid _servedId = Guid.CreateVersion7();

    public TreatmentDecomposerFoodLogHoldTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _factory = new TestNocturneDbContextFactory(_context);
        _context.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = _servedId,
            TenantId = TenantId,
            LegacyId = LegacyId,
            Timestamp = At,
            Carbs = 40,
            FatGrams = 10,
            ProteinGrams = 15,
            DataSource = DataSources.GoogleHealthConnector,
            SyncIdentifier = FoodLogCarbs.Live(_entryId),
        });
        _context.SaveChanges();
        _context.ChangeTracker.Clear();
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private Treatment Carbs(double carbs, int? absorptionTime = null, int? carbTime = null) => new()
    {
        Id = LegacyId,
        EventType = "Carb Correction",
        Mills = new DateTimeOffset(At).ToUnixTimeMilliseconds(),
        Carbs = carbs,
        AbsorptionTime = absorptionTime,
        CarbTime = carbTime,
    };

    private Task<List<CarbIntakeEntity>> AllRowsAsync() =>
        _context.CarbIntakes.IgnoreQueryFilters().AsNoTracking().OrderBy(c => c.Id).ToListAsync();

    [Theory]
    [InlineData(55d, null, null, null, null)]
    [InlineData(40d, 240, null, null, null)]
    [InlineData(40d, null, 15, null, null)]
    [InlineData(40d, null, null, 0d, null)]
    [InlineData(40d, null, null, null, 25d)]
    public async Task A_legacy_edit_of_a_served_food_log_holds_it(
        double carbs, int? absorptionTime, int? carbTime, double? fat, double? protein)
    {
        var decomposer = TreatmentDecomposerDoubles.Stored(_factory, Mock.Of<IDuplicateLinker>(), _audit);

        var edit = Carbs(carbs, absorptionTime, carbTime);
        edit.Fat = fat;
        edit.Protein = protein;
        await decomposer.DecomposeBatchAsync([edit], WriteOrigin.Live);

        var rows = await AllRowsAsync();
        rows.Single(r => r.Id == _servedId).DeletedAt.Should().NotBeNull("a loop that read the served row takes its delete as a removal");
        var held = rows.Single(r => r.Id != _servedId);
        (held.DeletedAt, held.SyncIdentifier, held.DataSource, held.LegacyId)
            .Should().Be(((DateTime?)null, FoodLogCarbs.Held(_entryId), DataSources.GoogleHealthConnector, (string?)null));
        (held.Carbs, held.AbsorptionTime, held.CarbTime).Should().Be((carbs, absorptionTime, (double?)carbTime));
        (held.FatGrams, held.ProteinGrams).Should().Be((fat ?? 10, protein ?? 15));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resending_the_legacy_JSON_keeps_the_food_log_served(bool withPortions)
    {
        var stored = await _context.CarbIntakes.SingleAsync();
        stored.FatGrams = 10.4;
        stored.ProteinGrams = 15.6;
        if (withPortions)
            _context.Add(new TreatmentFoodEntity
            {
                TenantId = TenantId, Id = Guid.CreateVersion7(), CarbIntakeId = _servedId, Portions = 3,
                Food = new FoodEntity { TenantId = TenantId, Id = Guid.CreateVersion7(), Name = "Snack", Fat = 4.1, Protein = 6.2 },
            });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        var foods = new TreatmentFoodService(
            Mock.Of<ICarbIntakeRepository>(), new TreatmentFoodRepository(_factory), Mock.Of<IFoodRepository>(), NullLogger<TreatmentFoodService>.Instance);
        var intake = CarbIntakeMapper.ToDomainModel((await AllRowsAsync()).Single());
        var table = LegacyTreatmentTables.All.Single(t => t.Model == typeof(CarbIntake));
        var projected = table.Project(intake, new CarbFoodIndex(await foods.GetByCarbIntakeIdsAsync([_servedId])));
        var options = NightscoutJsonOptions.Create();
        var resend = JsonSerializer.Deserialize<Treatment>(JsonSerializer.Serialize(projected, options), options)!;
        (resend.Fat, resend.Protein).Should().Be(withPortions ? (12d, 19d) : (10d, 16d));
        var decomposer = TreatmentDecomposerDoubles.Stored(_factory, Mock.Of<IDuplicateLinker>(), _audit, foods: foods);

        await decomposer.DecomposeBatchAsync([resend], WriteOrigin.Live);

        var row = (await AllRowsAsync()).Should().ContainSingle().Subject;
        (row.Id, row.DeletedAt, row.FatGrams, row.ProteinGrams).Should().Be((_servedId, (DateTime?)null, 10.4, 15.6));
    }

    [Fact]
    public async Task A_legacy_resend_of_what_a_served_food_log_holds_keeps_it_served()
    {
        var decomposer = TreatmentDecomposerDoubles.Stored(_factory, Mock.Of<IDuplicateLinker>(), _audit);

        await decomposer.DecomposeBatchAsync([Carbs(40)], WriteOrigin.Live);

        var row = (await AllRowsAsync()).Should().ContainSingle().Subject;
        (row.Id, row.DeletedAt, row.SyncIdentifier, row.FatGrams)
            .Should().Be((_servedId, (DateTime?)null, FoodLogCarbs.Live(_entryId), (double?)10));
    }
}
