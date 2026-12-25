using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>An edit of the bolus of a meal, as <see cref="V4TreatmentWrites"/> sends it once the action has ended.</summary>
[Trait("Category", "Unit")]
public class V4TreatmentWritesTests
{
    private static readonly DateTime At = new(2026, 9, 30, 10, 0, 0, DateTimeKind.Utc);

    private readonly Mock<ITreatmentUpstream> _upstream = new();
    private readonly Mock<ITreatmentStore> _store = new();
    private readonly Mock<IWriteBackSentRecords> _sent = new();
    private readonly Mock<IBolusRepository> _boluses = new();
    private readonly Mock<ICarbIntakeRepository> _carbs = new();
    private readonly List<Treatment> _updates = [];
    private readonly List<BolusCalculation> _calculations = [];
    private readonly HashSet<Guid> _connectors = [];
    private readonly HashSet<Guid> _unsent = [];

    private readonly RecentWrites _recent = new(TimeProvider.System);
    private readonly ITenantAccessor _tenant = Mock.Of<ITenantAccessor>(t => t.TenantId == Guid.CreateVersion7());
    private bool _deleted;
    private bool _carbsGone;

    /// <summary>What another write does while the first document is on its way.</summary>
    private Action? _duringTheSend;
    private Guid? _moved;
    private Func<V4TreatmentWrites> _sender = null!;
    private Task _waiting = Task.CompletedTask;

    private readonly Bolus _bolus = new() { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 4, CorrelationId = Guid.CreateVersion7() };

    public V4TreatmentWritesTests() =>
        _sent.Setup(s => s.GetDeletedSentKeysAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string>());

    private async Task SendAsync(CarbIntake carbs, V4TreatmentChanges changes)
    {
        _boluses.Setup(r => r.GetByIdsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _deleted ? [] : [_bolus]);
        _boluses.Setup(r => r.GetByCorrelationIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _deleted ? [] : [_bolus]);
        _carbs.Setup(r => r.GetByCorrelationIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _deleted || _carbsGone ? [] : [carbs]);
        var calculations = new Mock<IBolusCalculationRepository>();
        calculations.Setup(r => r.GetByCorrelationIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>())).ReturnsAsync(_calculations);
        _store.Setup(s => s.ReadBackAsync(It.IsAny<IReadOnlyList<StoredTreatment>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<StoredTreatment> rows, CancellationToken _) => new TreatmentReadBack(
                [
                    .. rows.Select(row => _deleted || (_carbsGone && row.Created.Id == carbs.Id.ToString()) ? null : new Treatment
                    {
                        Id = _bolus.Id.ToString(), LegacyId = _bolus.LegacyId, RecordId = _bolus.Id, Mills = _bolus.Mills, EventType = TreatmentTypes.MealBolus,
                        Insulin = _bolus.Insulin, Carbs = _carbsGone ? null : carbs.Carbs,
                    }),
                ],
                new HashSet<Guid>()));
        _sent.Setup(s => s.GetSentDeletedRowsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) => ids.ToHashSet());
        _sent.Setup(s => s.GetSentRowsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) => ids.Except(_unsent).ToHashSet());
        _sent.Setup(s => s.GetConnectorsOwnRowsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) => ids.Intersect(_connectors).ToHashSet());
        _upstream.Setup(u => u.IsReadyAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _upstream.Setup(u => u.AbsorbAsync(It.IsAny<Treatment>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .Callback((Treatment sent, IReadOnlyCollection<string> _, CancellationToken _) =>
            {
                _updates.Add(sent);
                if (_duringTheSend is not { } change)
                    return;
                _duringTheSend = null;
                change();
                Writes().Note([_moved ?? _bolus.Id]);
            });

        _sender = () => new V4TreatmentWrites(
            _store.Object,
            new LegacyTreatmentRepositories(
                _boluses.Object, _carbs.Object, Mock.Of<IBGCheckRepository>(), Mock.Of<INoteRepository>(), Mock.Of<IDeviceEventRepository>(),
                Mock.Of<ITempBasalRepository>(), calculations.Object, Mock.Of<IProfileActivationRepository>(),
                Mock.Of<ISitePlacementRepository>()),
            _sent.Object,
            _tenant,
            _upstream.Object,
            Writes());
        await _sender().SendAsync(changes);
        await _waiting;
    }

    /// <summary>Upstream holds the changed bolus or it does not, and a change of a connector gives it nothing new.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChangeOfAConnector_IsSent_OnlyWhenUpstreamHoldsTheRecord(bool held)
    {
        var carbs = Carbs("pump-connector");
        _connectors.Add(carbs.Id);
        _unsent.Add(carbs.Id);
        if (!held)
        {
            _connectors.Add(_bolus.Id);
            _unsent.Add(_bolus.Id);
        }

        var changes = new V4TreatmentChanges(
            Mock.Of<IServiceScopeFactory>(), Mock.Of<ITenantAccessor>(), NullLogger<V4TreatmentChanges>.Instance)
        { OnlySent = true };
        changes.Written[_bolus.Id] = V4TreatmentChanges.RowOf(_bolus)!;
        await SendAsync(carbs, changes);

        _updates.Select(t => (t.Insulin, t.Carbs)).Should().Equal(held ? [(4d, (double?)null)] : new (double?, double?)[] { });
    }

    private static V4TreatmentChanges Collecting(IReadOnlySet<Guid>? touched = null)
    {
        var changes = new V4TreatmentChanges(
            Mock.Of<IServiceScopeFactory>(), Mock.Of<ITenantAccessor>(), NullLogger<V4TreatmentChanges>.Instance)
        {
            Touched = touched,
        };
        changes.Begin();
        return changes;
    }

    private V4TreatmentChanges Edited(double units)
    {
        var changes = Collecting();
        changes.Regrouped(new Bolus { Id = _bolus.Id, Timestamp = At, Insulin = units, CorrelationId = _bolus.CorrelationId }, null);
        return changes;
    }

    private CarbIntake Carbs(string? source) =>
        new() { Id = Guid.CreateVersion7(), Timestamp = At, Carbs = 25, CorrelationId = _bolus.CorrelationId, DataSource = source };

    [Fact]
    public async Task ABolusSentApartFromAnotherAppsCarbs_IsReadAgain()
    {
        await SendAsync(Carbs(DataSources.NightscoutConnector), Edited(3));

        var sent = _updates.Should().ContainSingle().Subject;
        sent.Insulin.Should().Be(4);
        sent.Carbs.Should().BeNull();
    }

    private OverlappingWrites Writes() => new(_recent, _tenant, NullLogger<OverlappingWrites>.Instance);

    [Fact]
    public async Task AMealEditedDuringItsSend_IsSentAgainAsItIsStored()
    {
        _duringTheSend = () => _bolus.Insulin = 6;

        await SendAsync(Carbs(DataSources.NightscoutConnector), Edited(4));

        _updates.Select(t => t.Insulin).Should().Equal(4, 6);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMealDeletedDuringItsSend_LeavesNoCopy_WhenTheStoreNamesOne(bool named)
    {
        var key = _bolus.Id.ToString();
        _duringTheSend = () => _deleted = true;
        _sent.Setup(s => s.GetDeletedSentKeysAsync(
                It.Is<IReadOnlyCollection<Guid>>(rows => rows.Contains(_bolus.Id)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(named ? new HashSet<string> { key } : []);

        await SendAsync(Carbs(DataSources.NightscoutConnector), Edited(4));

        _updates.Should().ContainSingle();
        _upstream.Verify(u => u.DeleteUpstreamAsync(
            It.Is<Treatment>(t => t.RecordId == _bolus.Id), It.Is<IReadOnlyCollection<string>>(keys => keys.Single() == key),
            It.IsAny<CancellationToken>()), Times.Exactly(named ? 1 : 0));
    }

    [Fact]
    public async Task ARowAWaitingActionWrote_IsSentByThatActionAlone()
    {
        _duringTheSend = () =>
        {
            _bolus.Insulin = 6;
            _waiting = _sender().SendAsync(Edited(6));
        };

        await SendAsync(Carbs(DataSources.NightscoutConnector), Edited(4));

        _updates.Select(t => t.Insulin).Should().Equal(4, 6);
    }

    /// <summary>The waiting action finds nothing of its row to send.</summary>
    [Fact]
    public async Task ARowAWaitingActionWrote_ThatIsDeletedSince_LeavesNoCopy()
    {
        var key = _bolus.Id.ToString();
        _duringTheSend = () =>
        {
            _waiting = _sender().SendAsync(Edited(6));
            _deleted = true;
        };
        _sent.Setup(s => s.GetDeletedSentKeysAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string> { key });

        await SendAsync(Carbs(DataSources.NightscoutConnector), Edited(4));

        _upstream.Verify(u => u.DeleteUpstreamAsync(
            It.IsAny<Treatment>(), It.Is<IReadOnlyCollection<string>>(keys => keys.Single() == key), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CarbsAWaitingActionWrote_ThatAreTakenOutSince_LeaveTheMeal()
    {
        var carbs = Carbs("phone");
        carbs.LegacyId = _bolus.LegacyId = "meal";
        _moved = carbs.Id;
        _carbs.Setup(r => r.GetByIdsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _carbsGone ? [] : [carbs]);
        _duringTheSend = () =>
        {
            _waiting = _sender().SendAsync(EditedCarbs(carbs));
            _carbsGone = true;
        };

        await SendAsync(carbs, EditedCarbs(carbs));

        _updates.Select(t => (t.Insulin, t.Carbs)).Should().Equal((4d, 25d), (4d, null));
    }

    private static V4TreatmentChanges EditedCarbs(CarbIntake carbs)
    {
        var changes = Collecting();
        changes.Regrouped(carbs, null);
        return changes;
    }

    /// <summary>The edit was of the carbs alone, and the write that dropped them names no copy to remove: the bolus holds the document.</summary>
    [Fact]
    public async Task AMealThatLosesItsCarbsDuringItsSend_IsSentAgainWithoutThem()
    {
        var carbs = Carbs("phone");
        carbs.LegacyId = _bolus.LegacyId = "meal";
        _moved = carbs.Id;
        _duringTheSend = () => _carbsGone = true;
        _carbs.Setup(r => r.GetByIdsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _carbsGone ? [] : [carbs]);

        await SendAsync(carbs, EditedCarbs(carbs));

        _updates.Select(t => (t.Insulin, t.Carbs)).Should().Equal((4d, 25d), (4d, null));
    }

    [Fact]
    public async Task AMealNothingChangesDuringItsSend_IsSentOnce()
    {
        await SendAsync(Carbs(DataSources.NightscoutConnector), Edited(4));

        _updates.Should().ContainSingle();
        _sent.Verify(s => s.GetDeletedSentKeysAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMeal_IsSentWhole_Apart_OrNotAtAll_AsUpstreamSaysOfItsCarbs(bool? anothers)
    {
        var carbs = Carbs("phone");
        _upstream.Setup(u => u.HoldsAnothersAsync(carbs.Id.ToString(), It.IsAny<CancellationToken>())).ReturnsAsync(anothers);

        await SendAsync(carbs, Edited(4));

        _updates.Select(t => (t.Insulin, t.Carbs)).Should().Equal(anothers switch
        {
            null => [],
            true => [(4d, (double?)null)],
            false => new (double?, double?)[] { (4, 25) },
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AConnectorsHalf_StaysHere_WhileItIsTheConnectorsOwn(bool own)
    {
        var carbs = Carbs("pump-connector");
        if (own)
            _connectors.Add(carbs.Id);
        _upstream.Setup(u => u.HoldsAnothersAsync(carbs.Id.ToString(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        await SendAsync(carbs, Edited(4));

        _updates.Select(t => (t.Insulin, t.Carbs, t.IsHalfOfItsId)).Should().Equal((4d, own ? null : 25d, false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASentMeal_NamesTheRowsItCarries(bool own)
    {
        var carbs = Carbs("pump-connector");
        if (own)
            _connectors.Add(carbs.Id);
        _upstream.Setup(u => u.HoldsAnothersAsync(carbs.Id.ToString(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        await SendAsync(carbs, Edited(4));

        _updates.Should().ContainSingle().Which.CarriedRows
            .Should().BeEquivalentTo(own ? new[] { _bolus.Id } : new[] { _bolus.Id, carbs.Id });
    }

    private BolusCalculation Calculated(string source, string? legacyId = "calculation")
    {
        var calculation = new BolusCalculation
        {
            Id = Guid.CreateVersion7(),
            Timestamp = At,
            CarbRatio = 9,
            LegacyId = legacyId,
            CorrelationId = _bolus.CorrelationId,
            DataSource = source,
        };
        _calculations.Add(calculation);
        return calculation;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACalculation_GoesWithAnAddedBolus_UnlessItIsTheConnectorsOwn(bool own)
    {
        var carbs = Carbs("pump-connector");
        var calculation = Calculated(own ? "pump-connector" : "phone");
        _connectors.UnionWith(own ? [carbs.Id, calculation.Id] : [carbs.Id]);

        await SendAsync(carbs, Edited(4));

        _updates.Select(t => (t.Insulin, t.Carbs, t.CR)).Should().Equal((4d, (double?)null, own ? null : 9d));
    }

    /// <summary>Its own document may be another app's, which a later send would take the place of.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACalculation_IsKeptAsSent_OnlyUnderTheKeyOfItsDose(bool ofItsDose)
    {
        var carbs = Carbs("phone");
        var calculation = Calculated("phone", ofItsDose ? _bolus.Id.ToString() : "calculation");
        _upstream.Setup(u => u.HoldsAnothersAsync(carbs.Id.ToString(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        await SendAsync(carbs, Edited(4));

        _updates.Should().ContainSingle().Which.CarriedRows!.Contains(calculation.Id).Should().Be(ofItsDose);
    }

    [Fact]
    public async Task AddedCarbs_TakeThePlaceOfTheDocumentOfACalculationThatWasSentApart()
    {
        _bolus.DataSource = "pump-connector";
        var carbs = Carbs("phone");
        _connectors.Add(_bolus.Id);
        Calculated("pump-connector");
        var changes = Collecting();
        changes.Regrouped(carbs, null);
        _carbs.Setup(r => r.GetByIdsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>())).ReturnsAsync([carbs]);

        await SendAsync(carbs, changes);

        _updates.Select(t => (t.Insulin, t.Carbs, t.CR)).Should().Equal(((double?)null, 25d, (double?)null));
        _upstream.Verify(
            u => u.AbsorbAsync(It.IsAny<Treatment>(), It.Is<IReadOnlyCollection<string>>(keys => keys.Contains("calculation")), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>The calculation gives its bolus the type of a wizard, which is not the type an edit gave both halves.</summary>
    [Fact]
    public async Task CarbsSentApartFromAWizardsBolus_HaveTheEventTypeOfCarbs()
    {
        var uploaded = new Treatment { EventType = TreatmentTypes.MealBolus };
        var carbs = Carbs(DataSources.NightscoutConnector);
        _bolus.AdditionalProperties = TreatmentUploadedEventType.AddTo(null, uploaded, TreatmentTypes.CorrectionBolus);
        carbs.AdditionalProperties = TreatmentUploadedEventType.AddTo(null, uploaded, TreatmentTypes.CarbCorrection);
        Calculated("phone").AdditionalProperties =
            TreatmentUploadedEventType.AddTo(null, new Treatment { EventType = TreatmentTypes.BolusWizard }, string.Empty);
        var changes = Edited(4);
        changes.Regrouped(carbs, null);
        _carbs.Setup(r => r.GetByIdsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>())).ReturnsAsync([carbs]);

        await SendAsync(carbs, changes);

        _updates.Select(t => (t.Insulin, t.Carbs, t.EventType)).Should().BeEquivalentTo(new (double?, double?, string?)[]
        {
            (4, null, TreatmentTypes.BolusWizard), (null, 25, TreatmentTypes.CarbCorrection),
        });
    }

    [Fact]
    public async Task ABolusSentWithoutItsCarbs_HasTheEventTypeOfABolus()
    {
        var carbs = Carbs("pump-connector");
        _connectors.Add(carbs.Id);
        var uploaded = new Treatment { EventType = TreatmentTypes.CarbCorrection };
        _bolus.AdditionalProperties = TreatmentUploadedEventType.AddTo(null, uploaded, TreatmentTypes.CorrectionBolus);

        await SendAsync(carbs, Edited(4));

        _updates.Should().ContainSingle().Which.EventType.Should().Be(TreatmentTypes.CorrectionBolus);
    }

    /// <summary>The write names the meal by its bolus, which the connector gave.</summary>
    [Fact]
    public async Task CarbsAWriteGaveAConnectorsBolus_AreSentAlone()
    {
        _bolus.DataSource = "pump-connector";
        var carbs = Carbs("phone");
        _connectors.Add(_bolus.Id);
        _unsent.UnionWith([_bolus.Id, carbs.Id]);
        var changes = Collecting(touched: new HashSet<Guid> { carbs.Id });
        changes.Written[_bolus.Id] = V4TreatmentChanges.RowOf(_bolus)!;

        await SendAsync(carbs, changes);

        _updates.Select(t => (t.Insulin, t.Carbs)).Should().Equal(((double?)null, 25d));
    }

    [Fact]
    public async Task AHalfUnderTheConnectorsId_IsStampedApartFromIt()
    {
        var carbs = Carbs("pump-connector");
        _bolus.LegacyId = carbs.LegacyId = "pump-1";
        _connectors.Add(carbs.Id);

        await SendAsync(carbs, Edited(4));

        _updates.Select(t => (t.Insulin, t.Carbs, t.IsHalfOfItsId)).Should().Equal((4d, (double?)null, true));
    }

    [Fact]
    public async Task AMealOfWhichNothingButAConnectorsHalfIsLeft_IsNotSent()
    {
        _bolus.DataSource = "pump-connector";
        var carbs = Carbs("pump-connector");
        _connectors.UnionWith([_bolus.Id, carbs.Id]);
        _unsent.UnionWith([_bolus.Id, carbs.Id]);
        var changes = Collecting();
        var deleted = new Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 6, CorrelationId = _bolus.CorrelationId };
        changes.Deleted[deleted.Id] = V4TreatmentChanges.RowOf(deleted)!;

        await SendAsync(carbs, changes);

        _updates.Should().BeEmpty();
        _upstream.Verify(
            u => u.DeleteUpstreamAsync(It.IsAny<Treatment>(), It.Is<IReadOnlyCollection<string>>(keys => keys.Contains(deleted.Id.ToString())), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task ADeletedBolus_KeepsItsDocument_WhileUpstreamCannotSayOfTheCarbsLeft(bool? anothers)
    {
        var carbs = Carbs("phone");
        var deleted = new Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 6, CorrelationId = _bolus.CorrelationId };
        var changes = Collecting();
        changes.Deleted[deleted.Id] = V4TreatmentChanges.RowOf(deleted)!;
        _upstream.Setup(u => u.HoldsAnothersAsync(carbs.Id.ToString(), It.IsAny<CancellationToken>())).ReturnsAsync(anothers);

        await SendAsync(carbs, changes);

        _upstream.Verify(
            u => u.AbsorbAsync(
                It.IsAny<Treatment>(), It.Is<IReadOnlyCollection<string>>(keys => keys.Contains(deleted.Id.ToString())), It.IsAny<CancellationToken>()),
            Times.Exactly(anothers is null ? 0 : 1));
        _upstream.Verify(
            u => u.DeleteUpstreamAsync(It.IsAny<Treatment>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
