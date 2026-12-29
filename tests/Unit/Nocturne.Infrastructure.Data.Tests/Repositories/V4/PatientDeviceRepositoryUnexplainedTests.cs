using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>Which writes list a device in <see cref="IPatientDeviceRepository.GetUnexplainedAsync"/>, and what takes it out.</summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
[Trait("Category", "PatientDevice")]
public sealed class PatientDeviceRepositoryUnexplainedTests : IDisposable
{
    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(Guid.Parse("00000000-0000-0000-0000-000000000001"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly PatientDeviceRepository _repo;

    public PatientDeviceRepositoryUnexplainedTests() =>
        _repo = new PatientDeviceRepository(
            new SuppliedContextFactory(_db.CreateContext), NullLogger<PatientDeviceRepository>.Instance, _clock);

    public void Dispose() => _db.Dispose();

    private static PatientDevice Cgm(Guid id = default) => new()
    {
        Id = id,
        DeviceCategory = DeviceCategory.CGM,
        Manufacturer = "Dexcom",
        Model = "G7",
        CatalogId = "dexcom-g7",
        SerialNumber = "SN-1",
        StartDate = new DateOnly(2026, 1, 1),
    };

    private async Task<PatientDevice> AddFinishedAsync()
    {
        var device = await _repo.CreateAsync(Cgm(), WriteOrigin.Live);
        await FinishAsync();
        return device;
    }

    private async Task FinishAsync()
    {
        foreach (var device in await _repo.GetUnexplainedAsync())
            (await _repo.MarkExplainedAsync(device)).Should().BeTrue();
        (await _repo.GetUnexplainedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_new_device_is_listed_with_the_time_of_its_write()
    {
        var device = await _repo.CreateAsync(Cgm(), WriteOrigin.Live);

        (await _repo.GetUnexplainedAsync()).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new UnexplainedDevice(device, _clock.GetUtcNow().UtcDateTime, IsDeleted: false));
    }

    public static TheoryData<string, bool> Edits => new()
    {
        { "category", true }, { "catalog entry", true }, { "start", true }, { "end", true }, { "manufacturer", true }, { "serial number", true },
        { "model", false }, { "notes", false }, { "rank", false }, { "in use", false }, { "algorithm", false },
    };

    [Theory]
    [MemberData(nameof(Edits))]
    public async Task An_edit_lists_the_device_when_it_changes_which_records_it_explains(string field, bool listed)
    {
        var device = await AddFinishedAsync();
        switch (field)
        {
            case "category": device.DeviceCategory = DeviceCategory.GlucoseMeter; break;
            case "catalog entry": device.CatalogId = "dexcom-g6"; break;
            case "start": device.StartDate = null; break;
            case "end": device.EndDate = new DateOnly(2026, 4, 1); break;
            case "manufacturer": device.Manufacturer = "Abbott"; break;
            case "serial number": device.SerialNumber = "SN-2"; break;
            case "model": device.Model = "G7 upper arm"; break;
            case "notes": device.Notes = "left arm"; break;
            case "rank": device.Rank = 3; break;
            case "in use": device.IsCurrent = !device.IsCurrent; break;
            case "algorithm": device.AidAlgorithm = AidAlgorithm.Loop; break;
        }

        await _repo.UpdateAsync(device.Id, device, WriteOrigin.Live);

        (await _repo.GetUnexplainedAsync()).Should().HaveCount(listed ? 1 : 0);
    }

    [Fact]
    public async Task An_edit_that_changes_no_records_keeps_a_listed_device_listed()
    {
        var device = await _repo.CreateAsync(Cgm(), WriteOrigin.Live);
        var since = (await _repo.GetUnexplainedAsync()).Single().Since;
        _clock.Advance(TimeSpan.FromMinutes(1));
        device.Notes = "left arm";

        await _repo.UpdateAsync(device.Id, device, WriteOrigin.Live);

        (await _repo.GetUnexplainedAsync()).Should().ContainSingle().Which.Since.Should().Be(since);
    }

    [Fact]
    public async Task Finishing_a_change_leaves_a_later_one_and_moves_no_modified_time()
    {
        var device = await _repo.CreateAsync(Cgm(), WriteOrigin.Live);
        var first = (await _repo.GetUnexplainedAsync()).Single();
        _clock.Advance(TimeSpan.FromSeconds(1));
        device.SerialNumber = "SN-2";
        var edited = await _repo.UpdateAsync(device.Id, device, WriteOrigin.Live);

        (await _repo.MarkExplainedAsync(first)).Should().BeFalse();
        (await _repo.GetUnexplainedAsync()).Should().ContainSingle();

        await FinishAsync();
        (await _repo.GetByIdAsync(device.Id))!.ModifiedAt.Should().Be(edited.ModifiedAt);
    }

    [Fact]
    public async Task A_deleted_CGM_is_listed_as_deleted_until_it_is_finished()
    {
        var device = await AddFinishedAsync();
        _clock.Advance(TimeSpan.FromMinutes(1));

        await _repo.DeleteAsync(device.Id, WriteOrigin.Live);

        var listed = (await _repo.GetUnexplainedAsync()).Should().ContainSingle().Subject;
        (listed.Device.Id, listed.Since, listed.IsDeleted).Should().Be((device.Id, _clock.GetUtcNow().UtcDateTime, true));
        await FinishAsync();

        await _repo.MarkUnexplainedAsync(device.Id);
        (await _repo.GetUnexplainedAsync()).Should().ContainSingle().Which.IsDeleted.Should().BeTrue();
    }

    /// <summary>One that is still listed can have been a CGM before, whose sensor sessions were not taken back yet.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_deleted_pump_is_listed_only_when_it_was(bool finished, bool listed)
    {
        var pump = Cgm();
        pump.DeviceCategory = DeviceCategory.InsulinPump;
        var device = await _repo.CreateAsync(pump, WriteOrigin.Live);
        if (finished)
            await FinishAsync();
        _clock.Advance(TimeSpan.FromMinutes(1));

        await _repo.DeleteAsync(device.Id, WriteOrigin.Live);

        (await _repo.GetUnexplainedAsync()).Select(d => (d.IsDeleted, d.Since)).Should()
            .Equal(listed ? [(true, _clock.GetUtcNow().UtcDateTime)] : []);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_restored_device_is_listed(bool bulk)
    {
        var device = await AddFinishedAsync();
        await _repo.DeleteAsync(device.Id, WriteOrigin.Live);
        await FinishAsync();

        if (bulk)
            await _repo.BulkRestoreAsync([device.Id], WriteOrigin.Live);
        else
            await _repo.RestoreAsync(device.Id, WriteOrigin.Live);

        (await _repo.GetUnexplainedAsync()).Should().ContainSingle().Which.IsDeleted.Should().BeFalse();
    }

    [Fact]
    public async Task A_finished_device_can_be_listed_again()
    {
        var device = await AddFinishedAsync();

        await _repo.MarkUnexplainedAsync(device.Id);

        (await _repo.GetUnexplainedAsync()).Should().ContainSingle().Which.Since.Should().Be(_clock.GetUtcNow().UtcDateTime);
    }

    [Fact]
    public async Task A_copy_of_another_instance_is_listed_when_it_is_new_or_changed_or_no_sync_is_known_to_have_copied_it()
    {
        var (kept, ended, unknown) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await _repo.MirrorAsync([Cgm(kept), Cgm(ended), Cgm(unknown)], []);
        (await _repo.GetUnexplainedAsync()).Should().HaveCount(3);
        await FinishAsync();
        var changed = Cgm(ended);
        changed.EndDate = new DateOnly(2026, 4, 1);

        var rows = (await _repo.MirrorAsync([Cgm(kept), changed, Cgm(unknown)], [kept, ended])).Rows;

        (await _repo.GetUnexplainedAsync()).Select(device => (Guid?)device.Device.Id).Should()
            .BeEquivalentTo([rows.HeldCopyOf(ended), rows.HeldCopyOf(unknown)]);
    }
}
