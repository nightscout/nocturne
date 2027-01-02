using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>The rule of <see cref="MirroredRows"/>, for the patient insulins and the patient devices of a mirror.</summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public sealed class MirroredPatientRowsTests : IDisposable
{
    private static readonly Guid Tenant = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid A = Guid.Parse("0199aaaa-0000-7000-8000-00000000000a");
    private static readonly Guid B = Guid.Parse("0199aaaa-0000-7000-8000-00000000000b");

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(Tenant);
    private readonly PatientInsulinRepository _insulins;
    private readonly PatientDeviceRepository _devices;

    public MirroredPatientRowsTests()
    {
        var contexts = new SuppliedContextFactory(_db.CreateContext);
        _insulins = new PatientInsulinRepository(contexts, NullLogger<PatientInsulinRepository>.Instance, TimeProvider.System);
        _devices = new PatientDeviceRepository(contexts, NullLogger<PatientDeviceRepository>.Instance, TimeProvider.System);
    }

    public void Dispose() => _db.Dispose();

    private static PatientInsulin Insulin(
        Guid id, string name = "Humalog", bool primary = false, InsulinRole role = InsulinRole.Bolus, string? notes = null) => new()
        {
            Id = id,
            Name = name,
            InsulinCategory = InsulinCategory.RapidActing,
            Role = role,
            IsPrimary = primary,
            IsCurrent = true,
            Dia = 5,
            Peak = 70,
            Curve = "bilinear",
            Concentration = 200,
            Notes = notes,
            StartDate = new DateOnly(2025, 3, 1),
            IsOwnInsulin = true,
        };

    private static PatientDevice Pump(Guid id, DateOnly? end = null, string serial = "SN-12345", int? rank = null) => new()
    {
        Id = id,
        DeviceCategory = DeviceCategory.InsulinPump,
        Manufacturer = "Tandem",
        Model = "Mobi",
        CatalogId = "tandem-mobi",
        SerialNumber = serial,
        DeviceId = Guid.CreateVersion7(),
        StartDate = new DateOnly(2025, 1, 1),
        EndDate = end,
        IsCurrent = end is null,
        AidAlgorithm = AidAlgorithm.ControlIQ,
        Rank = rank,
        Notes = "left arm",
    };

    /// <summary>A device a person adds here, which names no stored <see cref="Device"/>.</summary>
    private static PatientDevice Own(PatientDevice device)
    {
        device.DeviceId = null;
        return device;
    }

    private async Task<List<PatientInsulin>> InsulinsAsync() => [.. await _insulins.GetAllAsync()];

    private async Task<List<PatientDevice>> DevicesAsync() => [.. await _devices.GetAllAsync()];

    [Fact]
    public async Task AnEmptyTenantCopiesEveryFieldUnderAnIdOfItsOwn()
    {
        var (rows, _) = await _insulins.MirrorAsync([Insulin(A, primary: true, notes: "for the pump")], []);
        var devices = await _devices.MirrorAsync([Pump(B, rank: 3)], []);

        var insulin = (await InsulinsAsync()).Should().ContainSingle().Subject;
        insulin.Should().BeEquivalentTo(Insulin(A, primary: true, notes: "for the pump"),
            o => o.Excluding(i => i.Id).Excluding(i => i.CreatedAt).Excluding(i => i.ModifiedAt));
        insulin.Id.Should().NotBe(A);
        rows.Follows.Should().BeTrue();
        rows.HeldCopyOf(A).Should().Be(insulin.Id);
        rows.HeldCopyOf(B).Should().BeNull();
        rows.CopyOf(B).Should().NotBeNull();

        var device = (await DevicesAsync()).Should().ContainSingle().Subject;
        device.Should().BeEquivalentTo(Pump(B, rank: 3),
            o => o.Excluding(d => d.Id).Excluding(d => d.DeviceId).Excluding(d => d.CreatedAt).Excluding(d => d.ModifiedAt));
        device.Id.Should().NotBe(B);
        device.DeviceId.Should().BeNull("the id names a row of the other instance");
        devices.Written.Should().ContainSingle().Which.Id.Should().Be(device.Id);
    }

    [Fact]
    public async Task ATenantWithRowsOfItsOwnAndNoCopyCopiesNone()
    {
        await _insulins.CreateAsync(Insulin(Guid.Empty, "Fiasp"), WriteOrigin.Live);
        await _devices.CreateAsync(Own(Pump(Guid.Empty)), WriteOrigin.Live);

        var (rows, _) = await _insulins.MirrorAsync([Insulin(A)], []);
        var devices = await _devices.MirrorAsync([Pump(A)], []);

        rows.Follows.Should().BeFalse();
        rows.CopyOf(A).Should().BeNull();
        devices.Rows.Follows.Should().BeFalse();
        (await InsulinsAsync()).Should().ContainSingle().Which.Name.Should().Be("Fiasp");
        (await DevicesAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task ALaterSyncAddsANewRowEndsAnOldOneAndLeavesThePersonsAlone()
    {
        await _devices.MirrorAsync([Pump(A)], []);
        var own = await _devices.CreateAsync(Own(Pump(Guid.Empty, serial: "OWN-1")), WriteOrigin.Live);

        await _devices.MirrorAsync([Pump(A, end: new DateOnly(2025, 3, 31)), Pump(B, serial: "SN-67890")], [A]);

        var stored = await DevicesAsync();
        stored.Should().HaveCount(3);
        stored.Single(d => d.SerialNumber == "SN-12345").Should().Match<PatientDevice>(
            d => d.EndDate == new DateOnly(2025, 3, 31) && !d.IsCurrent);
        stored.Single(d => d.Id == own.Id).Should().BeEquivalentTo(own, o => o.Excluding(d => d.CreatedAt).Excluding(d => d.ModifiedAt));
    }

    [Fact]
    public async Task AChangeMadeHereToACopiedRowIsReplacedAValueTheOtherInstanceClearedIncluded()
    {
        await _insulins.MirrorAsync([Insulin(A, notes: "first")], []);
        var copy = (await InsulinsAsync()).Single();
        copy.Name = "Changed here";
        copy.Dia = 3;
        await _insulins.UpdateAsync(copy.Id, copy, WriteOrigin.Live);

        await _insulins.MirrorAsync([Insulin(A)], []);

        (await InsulinsAsync()).Should().ContainSingle().Which.Should().Match<PatientInsulin>(
            i => i.Id == copy.Id && i.Name == "Humalog" && i.Dia == 5 && i.Notes == null);
    }

    [Fact]
    public async Task ACopyAPersonDeletedStaysDeletedAndTheOthersAreStillFollowed()
    {
        await _insulins.MirrorAsync([Insulin(A), Insulin(B, "Lantus", role: InsulinRole.Basal)], []);
        var deleted = (await InsulinsAsync()).Single(i => i.Name == "Humalog");
        await _insulins.DeleteAsync(deleted.Id, WriteOrigin.Live);

        var (rows, skipped) = await _insulins.MirrorAsync([Insulin(A), Insulin(B, "Basaglar", role: InsulinRole.Basal)], [A, B]);

        (await InsulinsAsync()).Should().ContainSingle().Which.Name.Should().Be("Basaglar");
        skipped.Should().Be(1);
        rows.HeldCopyOf(A).Should().BeNull();
        rows.CopyOf(A).Should().Be(deleted.Id);
    }

    [Fact]
    public async Task ACopyWhoseRowWasErasedAfterADeleteIsNotAddedAgain()
    {
        var (rows, _) = await _insulins.MirrorAsync([Insulin(A)], []);
        await using (var db = _db.CreateContext())
        {
            db.PatientInsulins.RemoveRange(db.PatientInsulins);
            db.RecreationBlocks.Add(new RecreationBlockEntity
            {
                TenantId = Tenant,
                RecordTable = "patient_insulins",
                KeyKind = RecreationBlockKind.Id,
                Key = rows.CopyOf(A)!.Value.ToString(),
            });
            await db.SaveChangesAsync();
        }

        var (_, skipped) = await _insulins.MirrorAsync([Insulin(A)], []);

        skipped.Should().Be(1);
        (await InsulinsAsync()).Should().BeEmpty();
    }

    /// <summary>Every row was replaced there between two syncs, so no id of the list is one of a copy.</summary>
    [Fact]
    public async Task ATenantThatCopiedBeforeFollowsAListWithNoRowItKnows()
    {
        await _insulins.MirrorAsync([Insulin(A, primary: true)], []);

        await _insulins.MirrorAsync([Insulin(B, "Fiasp", primary: true)], [A]);

        var stored = await InsulinsAsync();
        stored.Should().HaveCount(2);
        stored.Should().ContainSingle(i => i.IsPrimary).Which.Name.Should().Be("Fiasp",
            "insulin on board takes its action time from the primary insulin, and the other one is gone there");
    }

    [Fact]
    public async Task ACopyIsPrimaryOnlyWhileNoInsulinThePersonAddedIsForItsRole()
    {
        await _insulins.MirrorAsync([Insulin(A, primary: true), Insulin(B, "Lantus", primary: true, role: InsulinRole.Basal)], []);
        var own = await _insulins.CreateAsync(Insulin(Guid.Empty, "Mine", primary: true), WriteOrigin.Live);
        await _insulins.SetPrimaryAsync(own.Id);

        await _insulins.MirrorAsync([Insulin(A, primary: true), Insulin(B, "Lantus", primary: true, role: InsulinRole.Basal)], [A, B]);
        (await InsulinsAsync()).Where(i => i.IsPrimary).Select(i => i.Name).Should().BeEquivalentTo("Mine", "Lantus");

        own.IsCurrent = false;
        await _insulins.UpdateAsync(own.Id, own, WriteOrigin.Live);
        await _insulins.MirrorAsync([Insulin(A, primary: true), Insulin(B, "Lantus", primary: true, role: InsulinRole.Basal)], [A, B]);
        (await InsulinsAsync()).Single(i => i.Name == "Humalog").IsPrimary.Should().BeTrue();
    }

    [Fact]
    public async Task ACopyForBothStaysThePrimaryBolusInsulinBesideABasalOneThePersonAdded()
    {
        PatientInsulin Both() => Insulin(A, primary: true, role: InsulinRole.Both);
        await _insulins.MirrorAsync([Both()], []);
        var own = await _insulins.CreateAsync(Insulin(Guid.Empty, "Lantus", primary: true, role: InsulinRole.Basal), WriteOrigin.Live);
        await _insulins.SetPrimaryAsync(own.Id);

        await _insulins.MirrorAsync([Both()], [A]);

        (await _insulins.GetPrimaryBolusInsulinAsync())!.Name.Should().Be("Humalog");
        (await InsulinsAsync()).Should().OnlyContain(i => i.IsPrimary);
    }

    [Fact]
    public async Task ABasalCopyLeavesTheMarkToAnInsulinForBothThatIsGoneThere()
    {
        await _insulins.MirrorAsync([Insulin(A, primary: true, role: InsulinRole.Both)], []);

        await _insulins.MirrorAsync([Insulin(B, "Lantus", primary: true, role: InsulinRole.Basal)], [A]);

        (await _insulins.GetPrimaryBolusInsulinAsync())!.Name.Should().Be("Humalog");
    }

    [Fact]
    public async Task ACopyKeepsTheDeviceItWasGivenHereWhileItsHardwareStaysTheSame()
    {
        await _devices.MirrorAsync([Pump(A)], []);
        var copy = (await DevicesAsync()).Single();
        Guid seen;
        await using (var db = _db.CreateContext())
        {
            var device = new DeviceEntity { Id = Guid.CreateVersion7(), TenantId = Tenant, Category = "InsulinPump", Type = "Tandem Mobi", Serial = "SN-12345" };
            db.Devices.Add(device);
            await db.SaveChangesAsync();
            seen = device.Id;
        }
        copy.DeviceId = seen;
        await _devices.UpdateAsync(copy.Id, copy, WriteOrigin.Backfill);

        (await _devices.MirrorAsync([Pump(A, end: new DateOnly(2025, 3, 31))], [A]))
            .Written.Should().ContainSingle().Which.DeviceId.Should().Be(seen);
        (await _devices.MirrorAsync([Pump(A, serial: "SN-99999")], [A]))
            .Written.Should().ContainSingle().Which.DeviceId.Should().BeNull();
    }

    [Fact]
    public async Task CopiesWithNoRankAndOneStartDateKeepTheOrderTheyWereSentIn()
    {
        var sent = Enumerable.Range(0, 8).Select(i => Pump(Guid.CreateVersion7(), serial: $"SN-{i}")).ToList();

        await _devices.MirrorAsync(sent, []);

        (await DevicesAsync()).Select(d => d.SerialNumber).Should().Equal(sent.Select(d => d.SerialNumber));
    }

    [Fact]
    public async Task ASecondSyncOfTheSameRowsWritesNothing()
    {
        await _insulins.MirrorAsync([Insulin(A, primary: true)], []);
        await _devices.MirrorAsync([Pump(B)], []);
        var before = ((await InsulinsAsync()).Single().ModifiedAt, (await DevicesAsync()).Single().ModifiedAt);
        await Task.Delay(5);

        await _insulins.MirrorAsync([Insulin(A, primary: true)], [A]);
        await _devices.MirrorAsync([Pump(B)], [B]);

        ((await InsulinsAsync()).Single().ModifiedAt, (await DevicesAsync()).Single().ModifiedAt).Should().Be(before);
    }

    [Fact]
    public async Task ACopyAPersonNamedThePrimaryCgmHereKeepsItsRankAndTheOthersFollow()
    {
        PatientDevice Cgm(Guid id, int? rank)
        {
            var device = Pump(id, serial: $"SN-{id}", rank: rank);
            device.DeviceCategory = DeviceCategory.CGM;
            return device;
        }
        var named = (await _devices.MirrorAsync([Cgm(A, 1), Cgm(B, 0)], [])).Rows.HeldCopyOf(B)!.Value;
        await _devices.NamePrimaryAsync(named, WriteOrigin.Live);

        await _devices.MirrorAsync([Cgm(A, 3), Cgm(B, 7)], [A, B]);

        (await DevicesAsync()).Should().SatisfyRespectively(
            first => first.Should().Match<PatientDevice>(d => d.Id == named && d.Rank == 0),
            second => second.Rank.Should().Be(3));
        (await _devices.GetNamedPrimaryAsync())!.Device.Id.Should().Be(named);
    }

    [Fact]
    public async Task AnEmptyListCopiesNothingAndTellsATenantWithCopiesWhatItHolds()
    {
        (await _insulins.MirrorAsync([], [])).Rows.Follows.Should().BeFalse();
        await _insulins.MirrorAsync([Insulin(A)], []);

        var (rows, _) = await _insulins.MirrorAsync([], [A]);

        rows.HeldCopyOf(A).Should().Be((await InsulinsAsync()).Should().ContainSingle().Subject.Id);
    }
}
