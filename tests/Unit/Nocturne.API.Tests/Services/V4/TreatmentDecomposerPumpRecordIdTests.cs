using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>What an edit through v1 or v3 does to the pump record id of a stored dose, which is served only with the pump beside it.</summary>
[Trait("Category", "Unit")]
public class TreatmentDecomposerPumpRecordIdTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private const long At = 1_780_000_000_000;
    private const string Id = "tandem_7";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly TreatmentDecomposer _decomposer;

    public TreatmentDecomposerPumpRecordIdTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _decomposer = TreatmentDecomposerDoubles.Stored(
            new TestNocturneDbContextFactory(_context), Mock.Of<IDuplicateLinker>(), new AuditContext { IsSystem = true });
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private static Treatment Dose(string eventType, double amount, long? pumpId = null, string? pumpSerial = null) => new()
    {
        Id = Id,
        EventType = eventType,
        Mills = At,
        Insulin = eventType == "Temp Basal" ? null : amount,
        Absolute = eventType == "Temp Basal" ? amount : null,
        Duration = eventType == "Temp Basal" ? 30 : null,
        PumpId = pumpId,
        PumpSerial = pumpSerial,
    };

    private async Task<(double? Amount, string? PumpRecordId)> StoredAsync()
    {
        _context.ChangeTracker.Clear();
        return (await _context.Boluses.AsNoTracking().Select(b => new { Amount = (double?)b.Insulin, b.PumpRecordId })
                .Concat(_context.TempBasals.AsNoTracking().Select(b => new { Amount = b.Rate, b.PumpRecordId }))
                .ToListAsync())
            .Select(row => (row.Amount, row.PumpRecordId)).Should().ContainSingle().Subject;
    }

    private async Task<(double? Amount, string? PumpRecordId)> EditedAsync(Treatment edit)
    {
        _context.ChangeTracker.Clear();
        (await _decomposer.EditBatchAsync([edit], WriteOrigin.Live)).ThrowIfRejected(0);
        return await StoredAsync();
    }

    [Theory]
    [InlineData("1100,1101,1102,1300")]
    [InlineData("1300")]
    public async Task An_edit_keeps_the_pump_record_id_of_a_bolus_that_was_served_without_it(string held)
    {
        _context.Boluses.Add(new BolusEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = Id,
            DataSource = DataSources.TConnectSyncConnector,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
            Insulin = 4,
            PumpRecordId = held,
        });
        await _context.SaveChangesAsync();

        (await EditedAsync(Dose("Correction Bolus", 3))).Should().Be((3, held));
    }

    [Fact]
    public async Task An_edit_keeps_the_pump_record_id_of_a_temp_basal_that_was_served_without_it()
    {
        _context.TempBasals.Add(new TempBasalEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = Id,
            DataSource = DataSources.TConnectSyncConnector,
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime.AddMinutes(30),
            Rate = 1,
            Origin = "Algorithm",
            PumpRecordId = "441311",
        });
        await _context.SaveChangesAsync();

        (await EditedAsync(Dose("Temp Basal", 2))).Should().Be((2, "441311"));
    }

    [Theory]
    [InlineData("Correction Bolus")]
    [InlineData("Temp Basal")]
    public async Task An_edit_of_a_dose_that_was_served_with_its_pump_id_stores_the_one_it_sends_or_none(string eventType)
    {
        await _decomposer.DecomposeOneAsync(Dose(eventType, 4, pumpId: 42, pumpSerial: "s"), WriteOrigin.Live);

        (await EditedAsync(Dose(eventType, 3, pumpId: 43, pumpSerial: "s"))).Should().Be((3, "43"));
        (await EditedAsync(Dose(eventType, 3, pumpSerial: "s"))).Should().Be((3, null));
    }
}
