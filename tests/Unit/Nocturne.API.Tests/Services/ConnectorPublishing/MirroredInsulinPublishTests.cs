using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>The copied insulins and the doses that refer to them, through the real publisher and store.</summary>
[Trait("Category", "Unit")]
public sealed class MirroredInsulinPublishTests : IDisposable
{
    private const string Source = DataSources.NocturneRemoteConnector;
    private static readonly Guid Remote = Guid.Parse("0199aaaa-0000-7000-8000-000000000001");

    private readonly SqliteTreatmentStore _store = new();

    public void Dispose() => _store.Dispose();

    private static PatientInsulin Diluted() => new()
    {
        Id = Remote, Name = "Humalog", IsOwnInsulin = true, IsCurrent = true, IsPrimary = true, Role = InsulinRole.Bolus, Dia = 6, Peak = 90,
    };

    private Task<bool> PublishBolusAsync(Guid insulin) => _store.Publisher.PublishBolusesAsync(
        [
            new Bolus
            {
                LegacyId = "remote-bolus", Timestamp = new DateTime(2026, 1, 3, 9, 0, 0, DateTimeKind.Utc), Insulin = 1.5, DataSource = Source,
                InsulinContext = new TreatmentInsulinContext { PatientInsulinId = insulin, InsulinName = "Humalog", Dia = 6, Peak = 90 },
            },
        ], Source, WriteOrigin.Backfill);

    [Fact]
    public async Task ADoseThatRefersToACopyAddsNoSecondInsulin()
    {
        var rows = await _store.Publisher.MirrorPatientInsulinsAsync([Diluted()], [], Source);

        (await PublishBolusAsync(rows!.CopyOf(Remote)!.Value)).Should().BeTrue();

        (await _store.Insulins.GetAllAsync()).Should().ContainSingle().Which.IsPrimary.Should().BeTrue();
        _store.Context.Boluses.Single().InsulinContextJson.Should().Contain(rows.CopyOf(Remote).ToString());
    }

    [Fact]
    public async Task ATenantHasInsulinsOnceADoseOrACopyAddedOne()
    {
        (await _store.Publisher.HasPatientInsulinsAsync()).Should().BeFalse();

        await PublishBolusAsync(Guid.Empty);

        (await _store.Publisher.HasPatientInsulinsAsync()).Should().BeTrue();
        (await _store.Publisher.MirrorPatientInsulinsAsync([Diluted()], [], Source))!.Follows.Should().BeFalse();
    }

    [Fact]
    public async Task ACopyThePersonDeletedIsCountedAsSkipped()
    {
        var rows = await _store.Publisher.MirrorPatientInsulinsAsync([Diluted()], [], Source);
        await _store.Insulins.DeleteAsync(rows!.CopyOf(Remote)!.Value, WriteOrigin.Live);

        await _store.Publisher.MirrorPatientInsulinsAsync([Diluted()], [Remote], Source);

        _store.Skips.SkippedDeleted.Should().Be(1);
        (await _store.Insulins.GetAllAsync()).Should().BeEmpty();
    }
}
