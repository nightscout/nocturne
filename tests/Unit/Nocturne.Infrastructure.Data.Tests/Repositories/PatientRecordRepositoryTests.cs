using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class PatientRecordRepositoryTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000000b6");

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly PatientRecordRepository _repo;

    public PatientRecordRepositoryTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _repo = new PatientRecordRepository(new TestNocturneDbContextFactory(_context), NullLogger<PatientRecordRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task ClearingTheRateOrTheFlag_OfATenantWithNoRecord_AddsNoRow()
    {
        await _repo.SetCarbAbsorptionRateAsync(null);
        await _repo.SetTakesNoInsulinAsync(false);

        _context.PatientRecords.Should().BeEmpty();
    }

    [Fact]
    public async Task ASetOfATenantWithNoRecord_AddsTheRowOnce_AndALaterSetUpdatesIt()
    {
        await _repo.SetCarbAbsorptionRateAsync(40);
        await _repo.SetTakesNoInsulinAsync(true);
        await _repo.SetCarbAbsorptionRateAsync(null);

        var row = _context.PatientRecords.AsNoTracking().Should().ContainSingle().Subject;
        row.CarbAbsorptionRate.Should().BeNull();
        row.TakesNoInsulin.Should().BeTrue();
    }

    [Fact]
    public async Task GetOrCreate_CreatesTheRecordOnce()
    {
        var first = await _repo.GetOrCreateAsync();
        var second = await _repo.GetOrCreateAsync();

        second.Id.Should().Be(first.Id);
        _context.PatientRecords.Should().ContainSingle();
    }

    [Fact]
    public async Task SettingAFlag_OnAnExistingRow_UpdatesThatRow()
    {
        await _repo.SetCarbAbsorptionRateAsync(25);
        await _repo.SetTakesNoInsulinAsync(true);
        _context.PatientRecords.AsNoTracking().Single().TakesNoInsulin.Should().BeTrue();

        await _repo.SetTakesNoInsulinAsync(false);
        _context.PatientRecords.AsNoTracking().Single().TakesNoInsulin.Should().BeFalse();
    }
}
