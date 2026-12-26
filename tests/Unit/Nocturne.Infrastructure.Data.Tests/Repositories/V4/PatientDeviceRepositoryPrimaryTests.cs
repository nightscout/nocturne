using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>Naming one CGM the primary, and its place before the others.</summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
[Trait("Category", "PatientDevice")]
public class PatientDeviceRepositoryPrimaryTests : IDisposable
{
    private static readonly Guid TestTenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private readonly SqliteTestDatabase _db;
    private readonly PatientDeviceRepository _repo;

    public PatientDeviceRepositoryPrimaryTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TestTenantId);
        _repo = new PatientDeviceRepository(
            new TestNocturneDbContextFactory(_db.CreateContext()),
            NullLogger<PatientDeviceRepository>.Instance, time: TimeProvider.System);
    }

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private Guid Seed(int? rank, string category = "CGM", bool deleted = false)
    {
        using var db = _db.CreateContext();
        var id = PatientDeviceIds.Next();
        db.PatientDevices.Add(new PatientDeviceEntity
        {
            Id = id,
            TenantId = TestTenantId,
            DeviceCategory = category,
            Manufacturer = "Test",
            Model = "Device",
            IsCurrent = true,
            Rank = rank,
            DeletedAt = deleted ? DateTime.UtcNow : null,
        });
        db.SaveChanges();
        return id;
    }

    private async Task<Dictionary<Guid, int?>> RanksAsync() =>
        (await _repo.GetAllAsync()).ToDictionary(d => d.Id, d => d.Rank);

    [Fact]
    public async Task NamingACgm_MovesItBeforeEveryOtherDevice_AndLeavesTheirRanks()
    {
        var libre = Seed(0);
        var pump = Seed(1, "InsulinPump");
        var dexcom = Seed(2);
        var unranked = Seed(null);

        await _repo.NamePrimaryAsync(dexcom, WriteOrigin.Live);

        (await _repo.GetNamedPrimaryAsync())!.Device.Id.Should().Be(dexcom);
        (await _repo.GetAllAsync()).Select(d => d.Id).Should().Equal(dexcom, libre, pump, unranked);
        (await RanksAsync()).Should().Contain(libre, 0).And.Contain(pump, 1).And.Contain(unranked, null);
    }

    [Fact]
    public async Task NamingAmongUnrankedCgms_RanksTheNamedOneOnly()
    {
        var older = Seed(null);
        var named = Seed(null);

        await _repo.NamePrimaryAsync(named, WriteOrigin.Live);
        await _repo.NamePrimaryAsync(older, WriteOrigin.Live);
        await _repo.NamePrimaryAsync(named, WriteOrigin.Live);

        (await _repo.GetAllAsync()).Select(d => d.Id).Should().Equal(named, older);
    }

    /// <summary>A connector adds devices with no rank, newest first among those.</summary>
    [Fact]
    public async Task NamingTheOnlyCgm_KeepsItBeforeOneAddedLater()
    {
        var named = Seed(null);
        await _repo.NamePrimaryAsync(named, WriteOrigin.Live);

        var added = await _repo.CreateAsync(
            new PatientDevice { DeviceCategory = DeviceCategory.CGM, StartDate = new DateOnly(2026, 12, 1) }, WriteOrigin.Live);

        (await _repo.GetAllAsync()).Select(d => d.Id).Should().Equal(named, added.Id);
    }

    [Fact]
    public async Task NamingAnother_TakesTheNameFromTheFirst_AndNamingNoneMovesNothing()
    {
        var a = Seed(0);
        var b = Seed(1);

        await _repo.NamePrimaryAsync(a, WriteOrigin.Live);
        await _repo.NamePrimaryAsync(b, WriteOrigin.Live);
        (await _repo.GetNamedPrimaryAsync())!.Device.Id.Should().Be(b);
        using (var db = _db.CreateContext())
            (await db.PatientDevices.CountAsync(d => d.IsPrimary)).Should().Be(1);

        await _repo.NamePrimaryAsync(null, WriteOrigin.Live);

        (await _repo.GetNamedPrimaryAsync()).Should().BeNull();
        (await _repo.GetAllAsync()).Select(d => d.Id).Should().Equal(b, a);
    }

    [Fact]
    public async Task TheNameStaysOnADeletedDevice_UntilAnotherIsNamed()
    {
        var gone = Seed(0);
        var next = Seed(1);
        await _repo.NamePrimaryAsync(gone, WriteOrigin.Live);

        await _repo.DeleteAsync(gone, WriteOrigin.Live);
        (await _repo.GetNamedPrimaryAsync()).Should().BeEquivalentTo(new { Device = new { Id = gone }, IsDeleted = true });

        await _repo.NamePrimaryAsync(next, WriteOrigin.Live);
        (await _repo.GetNamedPrimaryAsync()).Should().BeEquivalentTo(new { Device = new { Id = next }, IsDeleted = false });
    }

    [Fact]
    public async Task ADeletedOrUnknownDevice_CannotBeNamed_AndTheNameStaysWhereItWas()
    {
        var named = Seed(0);
        var deleted = Seed(1, deleted: true);
        await _repo.NamePrimaryAsync(named, WriteOrigin.Live);

        foreach (var id in new[] { deleted, Guid.NewGuid() })
            await _repo.Invoking(r => r.NamePrimaryAsync(id, WriteOrigin.Live)).Should().ThrowAsync<KeyNotFoundException>();

        (await _repo.GetNamedPrimaryAsync())!.Device.Id.Should().Be(named);
    }

    [Fact]
    public async Task AnEditOfTheDevice_KeepsTheName()
    {
        var named = Seed(0);
        await _repo.NamePrimaryAsync(named, WriteOrigin.Live);

        var device = (await _repo.GetByIdAsync(named))!;
        device.Notes = "edited";
        await _repo.UpdateAsync(named, device, WriteOrigin.Live);

        (await _repo.GetNamedPrimaryAsync())!.Device.Notes.Should().Be("edited");
    }

    [Fact]
    public async Task MoveFirst_PassesADeletedCgmToo_SoARestoredOneDoesNotLead_AndThenDoesNothing()
    {
        Seed(-3, deleted: true);
        Seed(-9, "InsulinPump");
        var device = Seed(4);

        (await _repo.MoveFirstAsync(device, WriteOrigin.Live))!.Rank.Should().Be(-10);
        (await _repo.MoveFirstAsync(device, WriteOrigin.Live)).Should().BeNull();
    }
}
