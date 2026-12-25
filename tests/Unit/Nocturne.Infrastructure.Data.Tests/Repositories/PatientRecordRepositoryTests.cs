using Nocturne.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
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
    private readonly Mock<IRecordChangePublisher> _publisher = new();

    public PatientRecordRepositoryTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _repo = new PatientRecordRepository(new TestNocturneDbContextFactory(_context), NullLogger<PatientRecordRepository>.Instance, _publisher.Object);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task ACarbAbsorptionRateOfZeroOrLess_IsRefusedAndStoresNothing(int rate)
    {
        var act = () => _repo.SetCarbAbsorptionRateAsync(rate);

        await act.Should().ThrowAsync<InputRefusedException>().WithMessage("Carbs absorbed per hour needs a value above zero.");
        _context.PatientRecords.Should().BeEmpty();
    }

    [Theory]
    [InlineData((DiabetesPopulation)2)]
    [InlineData((DiabetesPopulation)99)]
    public async Task ATargetGroupAPersonCannotChoose_IsRefusedAndStoresNothing(DiabetesPopulation group)
    {
        var act = () => _repo.SetTargetGroupAsync(group);

        await act.Should().ThrowAsync<InputRefusedException>().WithMessage("The target group is not one a person can choose.");
        _context.PatientRecords.Should().BeEmpty();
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

    private async Task StoreTimezoneAsync(string? timezone)
    {
        var record = await _repo.GetOrCreateAsync();
        record.Timezone = timezone;
        await _repo.UpdateAsync(record, WriteOrigin.Live);
        _publisher.Invocations.Clear();
    }

    private void VerifyPublished(int times) =>
        _publisher.Verify(
            p => p.PublishAsync(
                It.Is<RecordsChanged>(b => b.Changes.Count == 1 && b.Changes[0].RecordType == typeof(PatientRecord)),
                It.IsAny<CancellationToken>()),
            Times.Exactly(times));

    [Theory]
    [InlineData(null, "Australia/Sydney")]
    [InlineData("", "Australia/Sydney")]
    [InlineData("Australia/Sydney", "Europe/London")]
    [InlineData("Australia/Sydney", null)]
    [InlineData("Australia/Sydney", "")]
    [InlineData("Australia/Sydney", "australia/sydney")]
    public async Task Update_ThatChangesTheTimezone_PublishesThePatientRecordOnce(string? stored, string? edited)
    {
        await StoreTimezoneAsync(stored);

        await _repo.UpdateAsync(new PatientRecord { Timezone = edited }, WriteOrigin.Live);

        VerifyPublished(1);
        _publisher.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, "")]
    [InlineData("", null)]
    [InlineData("Australia/Sydney", "Australia/Sydney")]
    public async Task Update_ThatLeavesTheTimezone_PublishesNothing(string? stored, string? edited)
    {
        await StoreTimezoneAsync(stored);

        await _repo.UpdateAsync(new PatientRecord { Timezone = edited, PreferredName = "Sam" }, WriteOrigin.Live);

        _publisher.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task TheSettersAndGetOrCreate_PublishNothing()
    {
        await _repo.GetOrCreateAsync();
        await _repo.SetCarbAbsorptionRateAsync(30);
        await _repo.SetTakesNoInsulinAsync(true);

        _publisher.VerifyNoOtherCalls();
    }
}
