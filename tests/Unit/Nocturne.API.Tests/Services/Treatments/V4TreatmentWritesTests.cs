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

/// <summary>What a V4 action wrote to boluses, carbs and calculations, as <see cref="V4TreatmentWrites"/> sends it once the action has ended.</summary>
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

    /// <summary>The rows reads serve another copy in place of.</summary>
    private readonly HashSet<Guid> _hidden = [];

    /// <summary>The rows upstream has a document of their own for.</summary>
    private readonly HashSet<Guid> _withADocument = [];

    /// <summary>The rows of which Nocturne sent neither the dose nor a copy.</summary>
    private readonly HashSet<Guid> _neverSent = [];

    private readonly List<CopyBehindAConnectors> _behind = [];

    private readonly RecentWrites _recent = new(TimeProvider.System);

    /// <summary>What another write does while the first document is on its way.</summary>
    private Action? _duringTheSend;
    private Guid? _moved;
    private Func<V4TreatmentWrites> _sender = null!;
    private Task _waiting = Task.CompletedTask;

    private readonly Bolus _bolus = new() { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 4, CorrelationId = Guid.CreateVersion7() };

    public V4TreatmentWritesTests()
    {
        Removes(_ => true);
        Copies();
    }

    /// <summary>Has each deleted row that <paramref name="removed"/> picks give the document of its own key.</summary>
    private void Removes(Func<Guid, bool> removed, bool originals = false) =>
        _sent.Setup(s => s.GetDeletedDocumentsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, bool _, CancellationToken _) =>
            [
                .. ids.Where(removed).Select(id => new DeletedDocument(id, new SentDocument(_keys.GetValueOrDefault(id) ?? id.ToString(), IsNocturnes: !originals), HeldLive: false)),
            ]);

    private readonly Dictionary<Guid, string> _keys = [];

    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly Dictionary<Guid, Treatment> _servedOtherwise = [];
    private readonly List<IReadOnlyCollection<SentDocument>> _absorbed = [];
    private readonly List<Treatment> _creates = [];
    private IReadOnlyList<IV4Record> _stored = [];
    private Func<Treatment, Task> _answer = _ => Task.CompletedTask;

    private Task SendAsync(CarbIntake carbs, V4TreatmentChanges changes) => SendAsync(changes, _bolus, carbs);

    private async Task SendAsync(V4TreatmentChanges changes, params IV4Record[] stored)
    {
        _stored = [.. stored, .. _calculations];
        _boluses.Setup(r => r.GetByIdsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) => [.. _stored.OfType<Bolus>().Where(r => ids.Contains(r.Id))]);
        _boluses.Setup(r => r.GetByCorrelationIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Guid> groups, CancellationToken _) => InGroups<Bolus>(groups));
        _boluses.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<string> ids, CancellationToken _) => UnderIds<Bolus>(ids));
        _carbs.Setup(r => r.GetByIdsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) => [.. _stored.OfType<CarbIntake>().Where(r => ids.Contains(r.Id))]);
        _carbs.Setup(r => r.GetByCorrelationIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Guid> groups, CancellationToken _) => InGroups<CarbIntake>(groups));
        _carbs.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<string> ids, CancellationToken _) => UnderIds<CarbIntake>(ids));
        var (calculations, bgChecks, notes, deviceEvents, tempBasals) = (
            Holding<IBolusCalculationRepository, BolusCalculation>(), Holding<IBGCheckRepository, BGCheck>(), Holding<INoteRepository, Note>(),
            Holding<IDeviceEventRepository, DeviceEvent>(), Holding<ITempBasalRepository, TempBasal>());
        deviceEvents.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<string> ids, CancellationToken _) => UnderIds<DeviceEvent>(ids));
        calculations.Setup(r => r.GetByCorrelationIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Guid> groups, CancellationToken _) => InGroups<BolusCalculation>(groups));
        calculations.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<string> ids, CancellationToken _) => UnderIds<BolusCalculation>(ids));
        _store.Setup(s => s.WithBesideAsync(It.IsAny<Treatment>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Treatment dose, string _, CancellationToken _) => dose);
        _store.Setup(s => s.ReadBackAsync(It.IsAny<IReadOnlyList<StoredTreatment>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<StoredTreatment> rows, CancellationToken _) =>
                new TreatmentReadBack([.. rows.Select(row => Guid.Parse(row.Created.Id!)).Select(id => _hidden.Contains(id) ? null : _servedOtherwise.GetValueOrDefault(id) ?? ServedAs(id))], new HashSet<Guid>()));
        _sent.Setup(s => s.GetCopiesBehindConnectorsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_behind);
        _sent.Setup(s => s.GetRowsOnlyTheirDocumentHoldsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid>());
        _sent.Setup(s => s.GetRowsInTheirDocumentAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) => ids.Intersect(_withADocument).ToHashSet());
        _sent.Setup(s => s.GetDeletedRowsWithADocumentAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) => ids.ToHashSet());
        _sent.Setup(s => s.GetRowsWithASentCopyAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) => ids.Except(_neverSent).ToHashSet());
        _sent.Setup(s => s.GetStayedDocumentsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, IReadOnlyList<SentDocument>>());
        _sent.Setup(s => s.GetSentDeletedRowsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) => ids.ToHashSet());
        _sent.Setup(s => s.GetSentRowsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) => ids.Except(_unsent).ToHashSet());
        _sent.Setup(s => s.GetConnectorsOwnRowsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) => ids.Intersect(_connectors).ToHashSet());
        _upstream.Setup(u => u.IsReadyAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _upstream.Setup(u => u.OnCreatedAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<Treatment> sent, CancellationToken _) => _creates.AddRange(sent))
            .Returns(Task.CompletedTask);
        _upstream.Setup(u => u.AbsorbAsync(It.IsAny<Treatment>(), It.IsAny<IReadOnlyCollection<SentDocument>>(), It.IsAny<CancellationToken>()))
            .Returns(async (Treatment sent, IReadOnlyCollection<SentDocument> absorbed, CancellationToken _) =>
            {
                await _answer(sent);
                _updates.Add(sent);
                _absorbed.Add(absorbed);
                if (_duringTheSend is not { } change)
                    return true;
                _duringTheSend = null;
                change();
                Writes().Note([_moved ?? _bolus.Id]);
                return true;
            });

        _sender = () => new V4TreatmentWrites(
            _store.Object,
            new LegacyTreatmentRepositories(
                _boluses.Object, _carbs.Object, bgChecks.Object, notes.Object, deviceEvents.Object,
                tempBasals.Object, calculations.Object, Holding<IProfileActivationRepository, ProfileActivation>().Object,
                Mock.Of<ISitePlacementRepository>()),
            _sent.Object,
            Mock.Of<ITenantAccessor>(t => t.TenantId == _tenant),
            _upstream.Object,
            Writes());
        await _sender().SendAsync(changes);
        await _waiting;
    }

    private Mock<TRepository> Holding<TRepository, TRecord>()
        where TRepository : class, IV4Repository<TRecord>
        where TRecord : class, IV4Record
    {
        var repository = new Mock<TRepository>();
        repository.Setup(r => r.GetByIdsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) => [.. _stored.OfType<TRecord>().Where(r => ids.Contains(r.Id))]);
        return repository;
    }

    private List<T> InGroups<T>(IEnumerable<Guid> groups) where T : IV4Record =>
        [.. _stored.OfType<T>().Where(r => r.CorrelationId is { } group && groups.Contains(group))];

    private List<T> UnderIds<T>(IEnumerable<string> ids) where T : IV4Record =>
        [.. _stored.OfType<T>().Where(r => r.LegacyId is { } id && ids.Contains(id))];

    /// <summary>The treatment reads serve a stored row as: a dose with its group's other half and calculation.</summary>
    private Treatment? ServedAs(Guid id)
    {
        if (_stored.FirstOrDefault(r => r.Id == id) is not { } row)
            return null;
        if (row is DeviceEvent)
            return LegacyTreatmentTables.ProjectAlone(row);

        var group = _stored.Where(r => r.Id == id || (r.CorrelationId is not null && r.CorrelationId == row.CorrelationId)).ToList();
        var dose = row is BolusCalculation calculation ? LegacyTreatmentTables.DoseOf(calculation, group) : row;
        if (dose is CarbIntake carbs && carbs == LegacyTreatmentTables.MealHalf(group.OfType<CarbIntake>()))
            dose = (IV4Record?)LegacyTreatmentTables.MealHalf(group.OfType<Bolus>()) ?? carbs;
        return LegacyTreatmentTables.AssembleWritten(group).SingleOrDefault(t => t.RecordId == dose?.Id);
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

    private OverlappingWrites Writes() => new(_recent, Mock.Of<ITenantAccessor>(t => t.TenantId == _tenant), NullLogger<OverlappingWrites>.Instance);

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
        _duringTheSend = () => _stored = [];
        Removes(id => named && id == _bolus.Id);

        await SendAsync(Carbs(DataSources.NightscoutConnector), Edited(4));

        _updates.Should().ContainSingle();
        _upstream.Verify(u => u.DeleteUpstreamAsync(
            It.Is<Treatment>(t => t.RecordId == _bolus.Id), It.Is<IReadOnlyCollection<SentDocument>>(keys => keys.Single().Id == key),
            It.IsAny<CancellationToken>()), Times.Exactly(named ? 1 : 0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMealDeletedDuringItsSend_LeavesTheOriginalALocalDeleteLeaves(bool goesUpstream)
    {
        _duringTheSend = () =>
        {
            _stored = [];
            if (goesUpstream)
                Writes().NoteUpstreamDelete([_bolus.Id]);
        };
        Removes(id => id == _bolus.Id, originals: true);

        await SendAsync(Carbs(DataSources.NightscoutConnector), Edited(4));

        _upstream.Verify(u => u.DeleteUpstreamAsync(
            It.IsAny<Treatment>(), It.IsAny<IReadOnlyCollection<SentDocument>>(), It.IsAny<CancellationToken>()), Times.Exactly(goesUpstream ? 1 : 0));
    }

    /// <summary>The carbs would count twice, in the original and in the document of their own they get.</summary>
    [Fact]
    public async Task WhatIsLeftOfAMealALocalDeleteTookTheBolusOf_TakesThePlaceOfItsOriginal()
    {
        var carbs = Carbs("phone");
        _upstream.Setup(u => u.HoldsAnothersAsync(carbs.Id.ToString(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        _duringTheSend = () => _stored = [carbs];
        Removes(id => id == _bolus.Id, originals: true);

        await SendAsync(carbs, Edited(4));

        _updates.Select(t => (t.Insulin, t.Carbs)).Should().Equal((4d, 25d), (null, 25d));
        _absorbed[^1].Should().Equal(new SentDocument(_bolus.Id.ToString(), IsNocturnes: false));
    }

    /// <summary>The original never held the carbs, whose own is there, so nothing counts twice beside it.</summary>
    [Fact]
    public async Task WhatIsLeftOfAMealALocalDeleteTookTheBolusOf_LeavesAnOriginalSentWithoutIt()
    {
        var carbs = Carbs(DataSources.NightscoutConnector);
        _duringTheSend = () => _stored = [carbs];
        Removes(id => id == _bolus.Id, originals: true);

        await SendAsync(carbs, Edited(4));

        _updates[0].Carbs.Should().BeNull();
        _updates.Should().HaveCount(2);
        _absorbed.Should().AllSatisfy(absorbed => absorbed.Should().BeEmpty());
        _upstream.Verify(u => u.DeleteUpstreamAsync(
            It.IsAny<Treatment>(), It.IsAny<IReadOnlyCollection<SentDocument>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>A bulk delete took the bolus while its carbs were live, which a single delete then took from the original too.</summary>
    [Fact]
    public async Task AnOriginalALocalDeleteLeft_GoesOnceItsLastRowIsDeletedUpstream()
    {
        var carbs = Carbs("phone");
        carbs.LegacyId = _bolus.LegacyId = "meal";
        var heldLive = true;
        _duringTheSend = () =>
        {
            _stored = [carbs];
            _duringTheSend = () =>
            {
                (_stored, heldLive, _moved) = ([], false, carbs.Id);
                Writes().NoteUpstreamDelete([carbs.Id]);
            };
        };
        _sent.Setup(s => s.GetDeletedDocumentsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, bool _, CancellationToken _) =>
                [.. ids.Select(id => new DeletedDocument(id, new SentDocument("meal", IsNocturnes: false), heldLive))]);

        await SendAsync(carbs, Edited(4));

        _upstream.Verify(u => u.DeleteUpstreamAsync(
            It.IsAny<Treatment>(), It.Is<IReadOnlyCollection<SentDocument>>(documents => documents.Single().Id == "meal"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ADelete_TellsOverlappingSendsThatItGoesUpstream_BeforeItReadsWhatWasSent()
    {
        var other = Writes();
        bool? told = null;
        _sent.Setup(s => s.GetDeletedDocumentsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() => told ??= other.IsDeletedUpstream(_bolus.Id, null)).ReturnsAsync([]);
        var changes = Collecting();
        changes.Deleted[_bolus.Id] = V4TreatmentChanges.RowOf(_bolus)!;

        await SendAsync(changes);

        told.Should().BeTrue();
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

    /// <summary>
    /// The edit commits while the first send is on its way, and that send looks for changes before the action of the edit
    /// has ended. The action sends its row once it has.
    /// </summary>
    [Fact]
    public async Task ARowAnActionThatHasNotEndedWrote_IsSentByThatActionAlone()
    {
        var edit = new V4TreatmentChanges(
            Mock.Of<IServiceScopeFactory>(), Mock.Of<ITenantAccessor>(t => t.TenantId == _tenant), NullLogger<V4TreatmentChanges>.Instance);
        edit.Begin();
        _duringTheSend = () =>
        {
            _bolus.Insulin = 6;
            edit.OnChangedAsync(RecordsChanged.Of<Bolus>(WriteOrigin.Live, updated: [_bolus]), CancellationToken.None);
        };

        await SendAsync(Carbs(DataSources.NightscoutConnector), Edited(4));
        await _sender().SendAsync(edit);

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
            _stored = [];
        };
        await SendAsync(Carbs(DataSources.NightscoutConnector), Edited(4));

        _upstream.Verify(u => u.DeleteUpstreamAsync(
            It.IsAny<Treatment>(), It.Is<IReadOnlyCollection<SentDocument>>(keys => keys.Single().Id == key), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CarbsAWaitingActionWrote_ThatAreTakenOutSince_LeaveTheMeal()
    {
        var carbs = Carbs("phone");
        carbs.LegacyId = _bolus.LegacyId = "meal";
        _moved = carbs.Id;
        _duringTheSend = () =>
        {
            _waiting = _sender().SendAsync(EditedCarbs(carbs));
            _stored = [_bolus];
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
        _duringTheSend = () => _stored = [_bolus];

        await SendAsync(carbs, EditedCarbs(carbs));

        _updates.Select(t => (t.Insulin, t.Carbs)).Should().Equal((4d, 25d), (4d, null));
    }

    [Fact]
    public async Task AMealNothingChangesDuringItsSend_IsSentOnce()
    {
        await SendAsync(Carbs(DataSources.NightscoutConnector), Edited(4));

        _updates.Should().ContainSingle();
        _sent.Verify(s => s.GetDeletedDocumentsAsync(It.Is<IReadOnlyCollection<Guid>>(asked => asked.Count > 0), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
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

    /// <summary>Reads serve another copy of the bolus, and the document of the meal holds it, or never did.</summary>
    [Theory]
    [InlineData(true, null, true, 4d)]
    [InlineData(true, null, null, 4d)]
    [InlineData(true, null, false, null)]
    [InlineData(false, DataSources.NightscoutConnector, true, 4d)]
    [InlineData(false, null, true, null)]
    public async Task AnEditOfTheCarbsOfAHiddenBolus_SendsTheMealWhole_WhenItsDocumentHoldsIt(bool sent, string? source, bool? isThere, double? insulin)
    {
        _upstream.Setup(u => u.HoldsAsync("meal", It.IsAny<CancellationToken>())).ReturnsAsync(isThere);
        var carbs = Carbs(source);
        (_bolus.LegacyId, carbs.LegacyId, _bolus.DataSource) = ("meal", "meal", source);
        _servedOtherwise[carbs.Id] = LegacyTreatmentTables.AssembleWritten([carbs])[0];
        _hidden.Add(_bolus.Id);
        if (sent)
            _withADocument.Add(_bolus.Id);
        else
            _unsent.Add(_bolus.Id);

        await SendAsync(carbs, EditedCarbs(carbs));

        Updates.Should().Equal(("meal", insulin, 25d));
    }

    /// <summary>A new bolus that reads hide behind another copy goes up when nothing there holds the dose.</summary>
    /// <param name="sent">Whether Nocturne sent a copy of it.</param>
    /// <param name="ofAConnector">Whether a connector stored the bolus itself.</param>
    /// <param name="pulled">Whether the document of a pulled copy is still there; null when there is no such copy.</param>
    /// <param name="goes">Whether it is sent.</param>
    [Theory]
    [InlineData(false, false, null, true)]
    [InlineData(false, false, false, true)]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, null, false)]
    [InlineData(false, true, null, false)]
    public async Task ANewHiddenBolus_IsSent_WhenNoDocumentHoldsIt(bool sent, bool ofAConnector, bool? pulled, bool goes)
    {
        _hidden.Add(_bolus.Id);
        _unsent.Add(_bolus.Id);
        if (!sent)
            _neverSent.Add(_bolus.Id);
        if (ofAConnector)
            _connectors.Add(_bolus.Id);
        if (pulled is not null)
        {
            _sent.Setup(s => s.GetHeldCopyKeyAsync(_bolus.Id, It.IsAny<CancellationToken>())).ReturnsAsync("app-1");
            _upstream.Setup(u => u.HoldsAsync("app-1", It.IsAny<CancellationToken>())).ReturnsAsync(pulled);
        }

        await SendAsync(Created(_bolus), _bolus);

        _creates.Select(t => t.Insulin).Should().Equal(goes ? [4d] : new double?[] { });
        _updates.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, false, null, true)]
    [InlineData(false, false, false, true)]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, null, false)]
    [InlineData(false, true, null, false)]
    public async Task NewHiddenCarbs_AreSent_WhenNoDocumentHoldsThem(bool sent, bool ofAConnector, bool? pulled, bool go)
    {
        var carbs = Carbs(null);
        carbs.CorrelationId = null;
        _hidden.Add(carbs.Id);
        _unsent.Add(carbs.Id);
        if (!sent)
            _neverSent.Add(carbs.Id);
        if (ofAConnector)
            _connectors.Add(carbs.Id);
        if (pulled is not null)
        {
            _sent.Setup(s => s.GetHeldCopyKeyAsync(carbs.Id, It.IsAny<CancellationToken>())).ReturnsAsync("app-1");
            _upstream.Setup(u => u.HoldsAsync("app-1", It.IsAny<CancellationToken>())).ReturnsAsync(pulled);
        }

        await SendAsync(Created(carbs), carbs);

        _creates.Select(t => t.Carbs).Should().Equal(go ? [25d] : new double?[] { });
        _updates.Should().BeEmpty();
    }

    /// <summary>The bolus reads back for its hidden carbs too, without them.</summary>
    [Fact]
    public async Task HiddenCarbs_GoWithTheirBolus()
    {
        var carbs = Carbs(null);
        _servedOtherwise[_bolus.Id] = _servedOtherwise[carbs.Id] = new Treatment { Id = _bolus.Id.ToString(), RecordId = _bolus.Id, Insulin = 4, Mills = _bolus.Mills };
        _unsent.Add(carbs.Id);
        _neverSent.Add(carbs.Id);

        await SendAsync(carbs, Created(carbs));

        _updates.Should().ContainSingle();
        (_updates[0].Insulin, _updates[0].Carbs, _updates[0].CarbsRecordId).Should().Be((4, 25, carbs.Id));
    }

    /// <summary>A connector takes back its record of carbs that a person's document holds.</summary>
    [Theory]
    [InlineData(25, false, false)]
    [InlineData(25, true, true)]
    [InlineData(26, false, true)]
    public async Task CarbsAConnectorTakesBack_AreWrittenAgain_OnlyWhenItGaveThemOtherwise(double grams, bool isEdited, bool written)
    {
        var carbs = Carbs(null);
        carbs.CorrelationId = null;
        var pumps = new CarbIntake
        {
            Id = Guid.CreateVersion7(), Timestamp = At, Carbs = grams, LegacyId = "pump-1", DataSource = DataSources.GlookoConnector,
            EditedFields = isEdited ? [nameof(CarbIntake.AbsorptionTime)] : null,
        };
        Copies(new TakenBackCopy(pumps.Id, "pump-1", IsSentAgain: false, carbs.Id, HadDocument: false, CopyHeldIn.ItsOwn));
        _sent.Setup(s => s.GetRowsWithLiveCopiesAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new HashSet<Guid> { pumps.Id });
        Removes(_ => false);
        var changes = new V4TreatmentChanges(
            Mock.Of<IServiceScopeFactory>(), Mock.Of<ITenantAccessor>(), NullLogger<V4TreatmentChanges>.Instance)
        { OnlySent = true, AreTakenBack = true };
        changes.Deleted[pumps.Id] = V4TreatmentChanges.RowOf(pumps)!;

        await SendAsync(changes, carbs);

        _updates.Select(t => t.Carbs).Should().Equal(written ? [25d] : new double?[] { });
    }

    /// <summary>A hidden dose its duplicate group is known by reads back as the connector's.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEditOfAHiddenDoseThatReadsBackAsTheConnectors_StaysInItsDocument(bool isTheBolus)
    {
        var carbs = Carbs(null);
        (_bolus.CorrelationId, carbs.CorrelationId) = (null, null);
        IV4Record own = isTheBolus ? _bolus : carbs;
        V4RecordBase shown = isTheBolus ? new Bolus { Insulin = 6 } : new CarbIntake { Carbs = 40 };
        (shown.Id, shown.LegacyId, shown.DataSource, shown.Timestamp) = (Guid.CreateVersion7(), "pump-1", DataSources.GlookoConnector, At);
        _servedOtherwise[own.Id] = new Treatment
        {
            Id = own.Id.ToString(), RecordId = shown.Id, LegacyId = "pump-1", Mills = shown.Mills,
            Insulin = isTheBolus ? 6 : null, Carbs = isTheBolus ? null : 40,
        };
        _behind.Add(new CopyBehindAConnectors(shown.Id, own.Id, IsSent: true));
        _withADocument.Add(own.Id);

        var changes = Collecting();
        Wrote(changes, own);
        await SendAsync(changes, own, shown);

        _updates.Should().ContainSingle();
        (_updates[0].RecordId, _updates[0].LegacyId, _updates[0].Insulin, _updates[0].Carbs).Should()
            .Be((own.Id, null, isTheBolus ? 6 : null, isTheBolus ? null : 40));
    }

    [Fact]
    public async Task AnEditOfAConnectorsCarbs_IsWrittenOntoTheDocumentOfTheCopyBehindThem()
    {
        var carbs = Carbs(null);
        var shown = new CarbIntake
        {
            Id = Guid.CreateVersion7(),
            LegacyId = "pump-1",
            DataSource = DataSources.GlookoConnector,
            Timestamp = At.AddSeconds(20),
            Carbs = 40,
            AbsorptionTime = 180,
        };
        _hidden.Add(carbs.Id);
        _servedOtherwise[_bolus.Id] = new Treatment { Id = _bolus.Id.ToString(), RecordId = _bolus.Id, Insulin = 4, Mills = _bolus.Mills };
        _upstream.Setup(u => u.HoldsAnothersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        _behind.Add(new CopyBehindAConnectors(shown.Id, carbs.Id, IsSent: true));

        var changes = Collecting();
        Wrote(changes, shown);
        await SendAsync(changes, _bolus, carbs, shown);

        _updates.Should().ContainSingle();
        var sent = _updates[0];
        (sent.RecordId, sent.Insulin, sent.CarbsRecordId, sent.Carbs, sent.AbsorptionTime).Should().Be((_bolus.Id, 4, carbs.Id, 40, 180));
        sent.Mills.Should().Be(_bolus.Mills);
    }

    /// <summary>Nightscout has the bolus from another app, so that nothing of the meal was sent before its carbs.</summary>
    [Fact]
    public async Task NewCarbsBesideABolusOnlyAnotherAppsDocumentHolds_GoAsANewMeal()
    {
        var carbs = Carbs(null);
        _unsent.Add(_bolus.Id);
        _sent.Setup(s => s.GetHeldCopyKeyAsync(_bolus.Id, It.IsAny<CancellationToken>())).ReturnsAsync("app-1");

        await SendAsync(carbs, Created(carbs));

        _creates.Select(t => (t.Insulin, t.Carbs)).Should().Equal((4d, 25d));
        _updates.Should().BeEmpty();
    }

    /// <summary>Another app sent the carbs of the pulled meal too, and reads show its row in place of the meal's.</summary>
    [Fact]
    public async Task ABolusWhoseCarbsAreServedAsAnotherAppsCopy_IsSentAlone()
    {
        _bolus.LegacyId = "pulled-meal";
        _bolus.DataSource = DataSources.NightscoutConnector;
        var carbs = Carbs(DataSources.NightscoutConnector);
        carbs.LegacyId = "pulled-meal";
        var changes = Collecting();
        changes.Regrouped(
            new Bolus { Id = _bolus.Id, Timestamp = At, Insulin = 4, CorrelationId = _bolus.CorrelationId, LegacyId = _bolus.LegacyId, DataSource = _bolus.DataSource },
            null);

        _servedOtherwise[carbs.Id] = new Treatment
        { Id = carbs.Id.ToString(), LegacyId = "copy", Mills = carbs.Mills, EventType = TreatmentTypes.CarbCorrection, Carbs = 25 };
        _servedOtherwise[_bolus.Id] = new Treatment
        {
            Id = _bolus.Id.ToString(),
            RecordId = _bolus.Id,
            Mills = _bolus.Mills,
            EventType = TreatmentTypes.MealBolus,
            LegacyId = _bolus.LegacyId,
            Insulin = _bolus.Insulin,
        };
        await SendAsync(carbs, changes);

        _updates.Should().ContainSingle(sent => sent.Insulin == 4);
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyADoseThatLeavesAGroup_HasTheRestOfItSentAgain(bool dose)
    {
        var changes = Collecting();
        var (id, group) = (Guid.CreateVersion7(), Guid.NewGuid());

        changes.Regrouped(dose ? new Bolus { Id = id, Timestamp = At } : new Note { Id = id, Timestamp = At }, group);

        changes.Written.Should().ContainKey(id);
        changes.LeftGroups.Keys.Should().HaveCount(dose ? 1 : 0);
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
            u => u.AbsorbAsync(It.IsAny<Treatment>(), It.Is<IReadOnlyCollection<SentDocument>>(keys => keys.Any(k => k.Id == "calculation")), It.IsAny<CancellationToken>()),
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
            u => u.DeleteUpstreamAsync(It.IsAny<Treatment>(), It.Is<IReadOnlyCollection<SentDocument>>(keys => keys.Any(k => k.Id == deleted.Id.ToString())), It.IsAny<CancellationToken>()),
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
                It.IsAny<Treatment>(), It.Is<IReadOnlyCollection<SentDocument>>(keys => keys.Any(k => k.Id == deleted.Id.ToString())), It.IsAny<CancellationToken>()),
            Times.Exactly(anothers is null ? 0 : 1));
        _upstream.Verify(
            u => u.DeleteUpstreamAsync(It.IsAny<Treatment>(), It.IsAny<IReadOnlyCollection<SentDocument>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>A second upload can bring the dose back before the send of its take-back reads what is stored.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABolusTakenBack_LosesItsDocument_UnlessItWasSentAgain(bool sentAgain)
    {
        var deleted = new Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 4, LegacyId = "app-1" };
        var again = new Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 4, LegacyId = "app-1" };
        _unsent.Add(again.Id);
        _keys[deleted.Id] = "app-1";
        _sent.Setup(s => s.GetRowsWithLiveCopiesAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid>());
        var changes = new V4TreatmentChanges(
            Mock.Of<IServiceScopeFactory>(), Mock.Of<ITenantAccessor>(), NullLogger<V4TreatmentChanges>.Instance)
        {
            Touched = new HashSet<Guid>(),
            AreTakenBack = true,
        };
        changes.Deleted[deleted.Id] = V4TreatmentChanges.RowOf(deleted)!;

        IV4Record[] stored = sentAgain ? [_bolus, Carbs("phone"), again] : [_bolus, Carbs("phone")];
        await SendAsync(changes, stored);

        _upstream.Verify(
            u => u.DeleteUpstreamAsync(It.IsAny<Treatment>(), It.Is<IReadOnlyCollection<SentDocument>>(keys => keys.Single().Id == "app-1"), It.IsAny<CancellationToken>()),
            Times.Exactly(sentAgain ? 0 : 1));
    }

    /// <summary>
    /// A connector deletes the bolus of an id and keeps its carbs. What it stored is never sent, so the document of the id was
    /// the bolus's; one a person wrote may be in it.
    /// </summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task ABolusAConnectorDeletes_LosesTheDocumentOfItsId_UnlessWhatIsLeftMayHoldIt(bool carbsAreTheConnectors, int removals)
    {
        var deleted = new Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 4, LegacyId = "event-1", DataSource = "pump-connector" };
        var left = new CarbIntake { Id = Guid.CreateVersion7(), Timestamp = At, Carbs = 40, LegacyId = "event-1", DataSource = "pump-connector" };
        _unsent.Add(left.Id);
        if (carbsAreTheConnectors)
            _connectors.Add(left.Id);
        _sent.Setup(s => s.GetDeletedDocumentsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, bool _, CancellationToken _) =>
                ids.Contains(deleted.Id) ? [new DeletedDocument(deleted.Id, new SentDocument("event-1", IsNocturnes: true), HeldLive: true)] : []);
        _sent.Setup(s => s.GetRowsWithLiveCopiesAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid>());
        var changes = new V4TreatmentChanges(
            Mock.Of<IServiceScopeFactory>(), Mock.Of<ITenantAccessor>(), NullLogger<V4TreatmentChanges>.Instance)
        { OnlySent = true, AreTakenBack = true };
        changes.Deleted[deleted.Id] = V4TreatmentChanges.RowOf(deleted)!;

        await SendAsync(changes, left);

        _upstream.Verify(
            u => u.DeleteUpstreamAsync(It.IsAny<Treatment>(), It.Is<IReadOnlyCollection<SentDocument>>(keys => keys.Single().Id == "event-1"), It.IsAny<CancellationToken>()),
            Times.Exactly(removals));
    }

    /// <summary>
    /// A dose a pump never had sent takes the place of the app's document that had stayed for it. Once the app has sent its
    /// own again, that has the document, and the pump's is as little sent as any other of a connector.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACorrectionByAConnector_TakesThePlaceOfTheDocumentThatStayed(bool sentAgain)
    {
        var again = new Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 2, LegacyId = "app-1" };
        var pump = new Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 3, LegacyId = "pump-1", DataSource = "pump-connector" };
        var other = new Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 5, LegacyId = "pump-2", DataSource = "pump-connector" };
        _unsent.UnionWith([pump.Id, other.Id]);
        _connectors.UnionWith([pump.Id, other.Id]);
        SentDocument stayed = new("app-1", IsNocturnes: true);
        var changes = new V4TreatmentChanges(
            Mock.Of<IServiceScopeFactory>(), Mock.Of<ITenantAccessor>(), NullLogger<V4TreatmentChanges>.Instance)
        { OnlySent = true, Stayed = new Dictionary<Guid, IReadOnlyList<SentDocument>> { [pump.Id] = [stayed] } };
        changes.Written[pump.Id] = V4TreatmentChanges.RowOf(pump)!;
        changes.Written[other.Id] = V4TreatmentChanges.RowOf(other)!;

        await SendAsync(changes, sentAgain ? [pump, other, again] : [pump, other]);

        if (sentAgain)
        {
            _updates.Should().BeEmpty();
            return;
        }

        _updates.Should().ContainSingle().Which.Insulin.Should().Be(3);
        _absorbed.Should().ContainSingle().Which.Should().Equal(stayed);
    }

    /// <summary>A connector can link thousands of foods to its own carbs, none of which goes upstream.</summary>
    [Fact]
    public async Task TheFoodOfAConnectorsOwnCarbs_WaitsForNoOtherSend()
    {
        var own = new CarbIntake { Id = Guid.CreateVersion7(), Timestamp = At, Carbs = 20, LegacyId = "pump-1", DataSource = "pump-connector" };
        _connectors.Add(own.Id);
        var hung = new TaskCompletionSource();
        _answer = _ => hung.Task;
        var other = SendAsync(Edited(5), _bolus);
        var food = new V4TreatmentChanges(
            Mock.Of<IServiceScopeFactory>(), Mock.Of<ITenantAccessor>(), NullLogger<V4TreatmentChanges>.Instance)
        { OnlySent = true };
        food.CarbsWithFoods[own.Id] = 0;

        await _sender().SendAsync(food).WaitAsync(TimeSpan.FromSeconds(30));

        other.IsCompleted.Should().BeFalse();
        hung.SetResult();
        await other;
        _updates.Should().ContainSingle().Which.Carbs.Should().BeNull();
    }

    private static DeviceEvent SiteChange(string? source = null) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = At,
        EventType = DeviceEventType.SiteChange,
        DataSource = source,
    };

    /// <summary>No repository reports the event of a site that was written on its own, so the site alone has it sent.</summary>
    [Fact]
    public async Task ASiteWrittenOnItsOwn_SendsItsEvent()
    {
        var change = SiteChange();
        var changes = Collecting();
        changes.IsEmpty.Should().BeTrue();

        changes.SiteWritten(change.Id);

        changes.IsEmpty.Should().BeFalse("a send with nothing in it is not made");
        await SendAsync(changes, change);
        _updates.Should().ContainSingle().Which.RecordId.Should().Be(change.Id);
    }

    /// <summary>An event upstream never accepted gives it nothing new for a site that is not a person's write.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASiteOfAnEvent_ThatOnlyCorrects_IsSentOnlyWhenUpstreamHoldsTheEvent(bool held)
    {
        var change = SiteChange();
        if (!held)
            _unsent.Add(change.Id);
        var changes = new V4TreatmentChanges(
            Mock.Of<IServiceScopeFactory>(), Mock.Of<ITenantAccessor>(), NullLogger<V4TreatmentChanges>.Instance)
        { OnlySent = true };
        changes.EventsWithSites[change.Id] = 0;

        await SendAsync(changes, change);

        _updates.Select(t => t.RecordId).Should().Equal(held ? [change.Id] : new Guid?[] { });
    }

    /// <summary>A connector's own carbs leave the send before it waits, and the event of a site stays in it.</summary>
    [Fact]
    public async Task TheSiteOfAnEvent_BesideTheFoodOfAConnectorsOwnCarbs_IsSent()
    {
        var change = SiteChange();
        var own = new CarbIntake { Id = Guid.CreateVersion7(), Timestamp = At, Carbs = 20, LegacyId = "pump-1", DataSource = "pump-connector" };
        _connectors.Add(own.Id);
        var changes = new V4TreatmentChanges(
            Mock.Of<IServiceScopeFactory>(), Mock.Of<ITenantAccessor>(), NullLogger<V4TreatmentChanges>.Instance)
        { OnlySent = true };
        changes.CarbsWithFoods[own.Id] = 0;
        changes.EventsWithSites[change.Id] = 0;

        await SendAsync(changes, change, own);

        _updates.Should().ContainSingle().Which.RecordId.Should().Be(change.Id);
    }

    /// <summary>Another write deletes the event before the send reads it, and that write takes its document away.</summary>
    [Fact]
    public async Task TheSiteOfAnEventDeletedSince_SendsNothing()
    {
        var changes = Collecting();
        changes.SiteWritten(Guid.CreateVersion7());

        await SendAsync(changes);

        _updates.Should().BeEmpty();
        _creates.Should().BeEmpty();
    }

    /// <summary>The document sent carries what the app sent again, so the app's own would count that twice.</summary>
    [Fact]
    public async Task ACorrectionByAConnector_ThatCarriesWhatTheAppSentAgain_TakesThePlaceOfItsDocument()
    {
        var pump = new Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 3, LegacyId = "pump-1", DataSource = "pump-connector", CorrelationId = Guid.CreateVersion7() };
        var again = new CarbIntake { Id = Guid.CreateVersion7(), Timestamp = At, Carbs = 20, LegacyId = "app-1", DataSource = "phone", CorrelationId = pump.CorrelationId };
        _upstream.Setup(u => u.HoldsAnothersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        SentDocument stayed = new("app-1", IsNocturnes: true);
        var changes = new V4TreatmentChanges(
            Mock.Of<IServiceScopeFactory>(), Mock.Of<ITenantAccessor>(), NullLogger<V4TreatmentChanges>.Instance)
        { OnlySent = true, Stayed = new Dictionary<Guid, IReadOnlyList<SentDocument>> { [pump.Id] = [stayed] } };
        changes.Written[pump.Id] = V4TreatmentChanges.RowOf(pump)!;

        await SendAsync(changes, pump, again);

        var sent = _updates.Should().ContainSingle().Subject;
        (sent.Insulin, sent.Carbs).Should().Be((3, 20));
        _absorbed.Should().ContainSingle().Which.Should().Equal(stayed);
    }

    /// <summary>An app sends its dose again while the document of the one it took back is removed, which may have taken the new one.</summary>
    [Fact]
    public async Task ADoseStoredAgainDuringARemoval_IsSentAgain()
    {
        var deleted = new Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 4, LegacyId = "app-1" };
        var again = new Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 4.5, LegacyId = "app-1" };
        _unsent.Add(again.Id);
        _keys[deleted.Id] = "app-1";
        _sent.Setup(s => s.GetRowsWithLiveCopiesAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid>());
        _upstream.Setup(u => u.DeleteUpstreamAsync(It.IsAny<Treatment>(), It.IsAny<IReadOnlyCollection<SentDocument>>(), It.IsAny<CancellationToken>()))
            .Callback(() => _stored = [again])
            .Returns(Task.CompletedTask);
        var changes = new V4TreatmentChanges(
            Mock.Of<IServiceScopeFactory>(), Mock.Of<ITenantAccessor>(), NullLogger<V4TreatmentChanges>.Instance)
        { Touched = new HashSet<Guid>(), AreTakenBack = true };
        changes.Deleted[deleted.Id] = V4TreatmentChanges.RowOf(deleted)!;

        await SendAsync(changes);

        _updates.Should().ContainSingle().Which.Insulin.Should().Be(4.5);
    }

    private void Copies(params TakenBackCopy[] copies) =>
        _sent.Setup(s => s.GetCopiesOfTakenBackAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> keys, CancellationToken _) => [.. copies.Where(copy => keys.Contains(copy.Key))]);

    private static V4TreatmentChanges SentAgain(params string[] keys) => new(
        Mock.Of<IServiceScopeFactory>(), Mock.Of<ITenantAccessor>(), NullLogger<V4TreatmentChanges>.Instance)
    { SentAgain = keys };

    /// <summary>The app's document had held the pump's dose, which is another one than the app sends now.</summary>
    [Fact]
    public async Task ADoseSentAgain_IsWrittenFirst_AndTheDoseItsDocumentHadStayedForGetsItsOwn()
    {
        var pump = new Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 3, LegacyId = "pump-1", DataSource = "pump-connector" };
        var again = new Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 2, LegacyId = "app-1" };
        _connectors.Add(pump.Id);
        _unsent.Add(pump.Id);
        Copies(new TakenBackCopy(Guid.CreateVersion7(), "app-1", IsSentAgain: false, pump.Id, HadDocument: true, CopyHeldIn.NoOther));

        await SendAsync(SentAgain("app-1"), pump, again);

        _updates.Select(t => (t.LegacyId, t.Insulin)).Should().Equal(("app-1", 2), ("pump-1", 3));
    }

    /// <summary>Upstream refused the app's dose, so nothing there was the pump's, which is as little sent as any of a connector.</summary>
    [Fact]
    public async Task ADoseSentAgain_ThatUpstreamNeverHeld_SendsNoOther()
    {
        var pump = new Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 3, LegacyId = "pump-1", DataSource = "pump-connector" };
        var again = new Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 2, LegacyId = "app-1" };
        Copies(new TakenBackCopy(Guid.CreateVersion7(), "app-1", IsSentAgain: false, pump.Id, HadDocument: false, CopyHeldIn.NoOther));

        await SendAsync(SentAgain("app-1"), pump, again);

        _updates.Should().BeEmpty();
    }

    /// <summary>A pump's sync extends the temp basal that runs, while a send waits for an upstream that hangs.</summary>
    [Fact]
    public async Task AConnectorsChangeOfWhatUpstreamDoesNotHold_WaitsForNoOtherSend()
    {
        var own = new Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 1, LegacyId = "pump-1", DataSource = "pump-connector" };
        _unsent.Add(own.Id);
        var hung = new TaskCompletionSource();
        _answer = _ => hung.Task;
        var other = SendAsync(Edited(5), _bolus, own);
        var changes = new V4TreatmentChanges(
            Mock.Of<IServiceScopeFactory>(), Mock.Of<ITenantAccessor>(), NullLogger<V4TreatmentChanges>.Instance)
        { OnlySent = true };
        Wrote(changes, own);

        await _sender().SendAsync(changes).WaitAsync(TimeSpan.FromSeconds(30));

        other.IsCompleted.Should().BeFalse();
        hung.SetResult();
        await other;
        _updates.Should().ContainSingle();
    }

    /// <summary>The first send of a dose is under way when its connector changes it: that send finds the change.</summary>
    [Fact]
    public async Task AConnectorsChangeOfADoseOnItsWay_IsSentByThatSend()
    {
        _unsent.Add(_bolus.Id);
        Removes(_ => false);
        _answer = async sent =>
        {
            if (sent.Insulin != 4)
                return;
            _bolus.Insulin = 6;
            var changes = new V4TreatmentChanges(
                Mock.Of<IServiceScopeFactory>(), Mock.Of<ITenantAccessor>(), NullLogger<V4TreatmentChanges>.Instance)
            { OnlySent = true };
            Wrote(changes, _bolus);
            await _sender().SendAsync(changes);
        };

        await SendAsync(Edited(4), _bolus);

        _updates.Select(t => t.Insulin).Should().Equal(4, 6);
    }

    /// <summary>The service scope of the send cannot be opened, so the action never sends its row, and the next send does.</summary>
    [Fact]
    public async Task ARowOfAnActionWhoseSendFailed_IsSentAgainByAnother()
    {
        var edit = new V4TreatmentChanges(
            Mock.Of<IServiceScopeFactory>(), Mock.Of<ITenantAccessor>(t => t.TenantId == _tenant), NullLogger<V4TreatmentChanges>.Instance);
        edit.Begin();
        await edit.OnChangedAsync(RecordsChanged.Of<Bolus>(WriteOrigin.Live, updated: [_bolus]), CancellationToken.None);
        await edit.EndAsync();
        _duringTheSend = () => _bolus.Insulin = 6;

        await SendAsync(Carbs(DataSources.NightscoutConnector), Edited(4));

        _updates.Select(t => t.Insulin).Should().Equal(4, 6);
    }

    /// <summary>Another app's meal went onto the document, and the document of the dose sent again, or of a third app, holds that of the meal.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADoseSentAgain_LeavesOutOnlyTheCarbsOfAMealWhoseDoseIsHeld(bool inItsOwn)
    {
        var group = Guid.CreateVersion7();
        var meal = new Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 2, LegacyId = "loop-1", CorrelationId = group };
        var carbs = new CarbIntake { Id = Guid.CreateVersion7(), Timestamp = At, Carbs = 30, LegacyId = "loop-1", CorrelationId = group };
        var again = new Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 2, LegacyId = "app-1" };
        _unsent.UnionWith([meal.Id, carbs.Id]);
        Copies(
            new TakenBackCopy(
                Guid.CreateVersion7(), "app-1", IsSentAgain: false, meal.Id, HadDocument: true, inItsOwn ? CopyHeldIn.NoOther : CopyHeldIn.AnotherCopys),
            new TakenBackCopy(inItsOwn ? again.Id : Guid.CreateVersion7(), inItsOwn ? "app-1" : "none", IsSentAgain: true, meal.Id, HadDocument: false, CopyHeldIn.NoOther));

        await SendAsync(SentAgain("app-1"), meal, carbs, again);

        _updates.Select(t => (t.LegacyId, t.Insulin, t.Carbs)).Should().Equal(("app-1", 2d, null), ("loop-1", null, 30d));
    }

    [Fact]
    public async Task ADoseSentAgainThatHadStayedForNone_WaitsForNoOtherSend()
    {
        Copies();
        var hung = new TaskCompletionSource();
        _answer = _ => hung.Task;
        var other = SendAsync(Edited(5), _bolus);

        await _sender().SendAsync(SentAgain("app-1")).WaitAsync(TimeSpan.FromSeconds(30));

        other.IsCompleted.Should().BeFalse();
        hung.SetResult();
        await other;
        _updates.Should().ContainSingle();
    }

    /// <summary>
    /// A meal went onto the document that had stayed for a pump's dose, and its app takes it back. The dose is written there
    /// without the carbs, unless a report that has no document of its own still holds them there.
    /// </summary>
    [Theory]
    [InlineData(true, null, true)]
    [InlineData(true, CopyHeldIn.NoOther, false)]
    [InlineData(true, CopyHeldIn.ItsOwn, true)]
    [InlineData(false, null, false)]
    public async Task ADoseStillReported_IsWrittenOntoTheDocumentAMealTakenBackLeavesCarbsIn(bool wasOnIt, CopyHeldIn? carbsStillIn, bool written)
    {
        var group = Guid.CreateVersion7();
        var bolus = new Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 2, LegacyId = "loop-1", CorrelationId = group };
        var carbs = new CarbIntake { Id = Guid.CreateVersion7(), Timestamp = At, Carbs = 30, LegacyId = "loop-1", CorrelationId = group };
        var pump = new Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 2, LegacyId = "pump-1", DataSource = "pump-connector" };
        var pumpsCarbs = new CarbIntake { Id = Guid.CreateVersion7(), Timestamp = At, Carbs = 30, LegacyId = "pump-2", DataSource = "pump-connector" };
        var carbsStillReported = carbsStillIn is not null;
        Copies([
            new TakenBackCopy(bolus.Id, "loop-1", IsSentAgain: false, pump.Id, HadDocument: true, CopyHeldIn.NoOther),
            .. carbsStillReported ? new[] { new TakenBackCopy(carbs.Id, "loop-1", IsSentAgain: false, pumpsCarbs.Id, HadDocument: true, carbsStillIn!.Value) } : []]);
        _sent.Setup(s => s.GetHeldCopyKeyAsync(pump.Id, It.IsAny<CancellationToken>())).ReturnsAsync(wasOnIt ? "app-1" : null);
        _sent.Setup(s => s.GetRowsWithLiveCopiesAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(carbsStillReported ? [bolus.Id, carbs.Id] : new HashSet<Guid> { bolus.Id });
        _connectors.UnionWith([pump.Id, pumpsCarbs.Id]);
        _unsent.UnionWith([bolus.Id, carbs.Id, pump.Id, pumpsCarbs.Id]);
        Removes(_ => false);
        var changes = new V4TreatmentChanges(
            Mock.Of<IServiceScopeFactory>(), Mock.Of<ITenantAccessor>(), NullLogger<V4TreatmentChanges>.Instance)
        { Touched = new HashSet<Guid>(), AreTakenBack = true };
        foreach (var half in new IV4Record[] { bolus, carbs })
            changes.Deleted[half.Id] = V4TreatmentChanges.RowOf(half)!;

        await SendAsync(changes, pump, pumpsCarbs);

        _updates.Where(t => t.LegacyId == "pump-1").Select(t => (t.Insulin, t.Carbs)).Should().Equal(written ? [(2d, (double?)null)] : new (double?, double?)[] { });
    }

    /// <summary>
    /// Another app reports the meal too, in a document of its own that takes the place of the one that stayed. Written
    /// after it, the pump's dose would be there a second time.
    /// </summary>
    [Fact]
    public async Task AMealStillReported_IsWrittenAfterThePumpsDose()
    {
        // The rows come in the order of their ids' hashes.
        for (var run = 0; run < 12; run++)
        {
            var (group, others) = (Guid.CreateVersion7(), Guid.CreateVersion7());
            var bolus = new Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 2, LegacyId = "loop-1", CorrelationId = group };
            var carbs = new CarbIntake { Id = Guid.CreateVersion7(), Timestamp = At, Carbs = 30, LegacyId = "loop-1", CorrelationId = group };
            var pump = new Bolus { Id = Guid.NewGuid(), Timestamp = At, Insulin = 2, LegacyId = "pump-1", DataSource = "pump-connector" };
            var another = new Bolus { Id = Guid.NewGuid(), Timestamp = At, Insulin = 2, LegacyId = "app-2", CorrelationId = others };
            var itsCarbs = new CarbIntake { Id = Guid.NewGuid(), Timestamp = At, Carbs = 30, LegacyId = "app-2", CorrelationId = others };
            Copies(
                new TakenBackCopy(bolus.Id, "loop-1", IsSentAgain: false, pump.Id, HadDocument: true, CopyHeldIn.NoOther),
                new TakenBackCopy(bolus.Id, "loop-1", IsSentAgain: false, another.Id, HadDocument: true, CopyHeldIn.ItsOwn));
            foreach (var reported in new[] { pump.Id, another.Id })
                _sent.Setup(s => s.GetHeldCopyKeyAsync(reported, It.IsAny<CancellationToken>())).ReturnsAsync("loop-1");
            _sent.Setup(s => s.IsWrittenOntoAsync("app-2", It.IsAny<CancellationToken>())).ReturnsAsync(true);
            _sent.Setup(s => s.GetRowsWithLiveCopiesAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HashSet<Guid> { bolus.Id });
            _hidden.Add(another.Id);
            _servedOtherwise[itsCarbs.Id] = LegacyTreatmentTables.AssembleWritten([itsCarbs])[0];
            _withADocument.Add(another.Id);
            _connectors.Add(pump.Id);
            Removes(_ => false);
            var changes = new V4TreatmentChanges(
                Mock.Of<IServiceScopeFactory>(), Mock.Of<ITenantAccessor>(), NullLogger<V4TreatmentChanges>.Instance)
            { Touched = new HashSet<Guid>(), AreTakenBack = true };
            foreach (var half in new IV4Record[] { bolus, carbs })
                changes.Deleted[half.Id] = V4TreatmentChanges.RowOf(half)!;
            _updates.Clear();

            await SendAsync(changes, pump, another, itsCarbs);

            Updates.Where(sent => sent.Key != "loop-1").Should().Equal(("pump-1", 2d, null), ("app-2", 2d, 30d));
        }
    }

    /// <summary>A meal is taken back whose carbs the pump reports, and whose dose is a bolus or the extended part of one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CarbsStillReported_AreWrittenOntoTheDocumentAMealTakenBackLeavesItsInsulinIn(bool extended)
    {
        var group = Guid.CreateVersion7();
        var carbs = new CarbIntake { Id = Guid.CreateVersion7(), Timestamp = At, Carbs = 30, LegacyId = "loop-1", CorrelationId = group };
        IV4Record insulin = extended
            ? new TempBasal { Id = Guid.CreateVersion7(), StartTimestamp = At, EndTimestamp = At.AddHours(1), ExtendedBolusRate = 1, LegacyId = "loop-1", CorrelationId = group }
            : new Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 2, LegacyId = "loop-1", CorrelationId = group };
        var pumps = new CarbIntake { Id = Guid.CreateVersion7(), Timestamp = At, Carbs = 30, LegacyId = "pump-2", DataSource = "pump-connector" };
        Copies(new TakenBackCopy(carbs.Id, "loop-1", IsSentAgain: false, pumps.Id, HadDocument: false, CopyHeldIn.NoOther));
        _sent.Setup(s => s.GetHeldCopyKeyAsync(pumps.Id, It.IsAny<CancellationToken>())).ReturnsAsync("app-1");
        _sent.Setup(s => s.GetRowsWithLiveCopiesAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid> { carbs.Id });
        _connectors.Add(pumps.Id);
        _unsent.Add(pumps.Id);
        Removes(_ => false);
        var changes = new V4TreatmentChanges(
            Mock.Of<IServiceScopeFactory>(), Mock.Of<ITenantAccessor>(), NullLogger<V4TreatmentChanges>.Instance)
        { Touched = new HashSet<Guid>(), AreTakenBack = true };
        foreach (var half in new[] { insulin, carbs })
            changes.Deleted[half.Id] = V4TreatmentChanges.RowOf(half)!;

        await SendAsync(changes, pumps);

        _updates.Where(t => t.LegacyId == "pump-2").Select(t => (t.Insulin, t.Carbs)).Should().Equal(((double?)null, (double?)30));
    }

    private static void Wrote(V4TreatmentChanges changes, params IV4Record[] records)
    {
        foreach (var record in records)
            changes.Written[record.Id] = V4TreatmentChanges.RowOf(record)!;
    }

    private static V4TreatmentChanges Created(params IV4Record[] records)
    {
        var changes = Collecting();
        Wrote(changes, records);
        foreach (var record in records)
            changes.Created[record.Id] = 0;
        return changes;
    }

    private IEnumerable<(string? Key, double? Insulin, double? Carbs)> Updates =>
        _updates.Select(t => (t.LegacyId ?? t.RecordId?.ToString(), t.Insulin, t.Carbs));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHalfThatLeavesAMeal_SendsWhatIsLeftOfTheMealToo(bool bolusLeaves)
    {
        var left = _bolus.CorrelationId!.Value;
        var carbs = Carbs(null);
        IV4Record moved = bolusLeaves ? _bolus : carbs;
        moved.CorrelationId = Guid.CreateVersion7();
        var changes = Collecting();
        changes.Regrouped(moved, left);

        await SendAsync(carbs, changes);

        Updates.Should().BeEquivalentTo(new (string?, double?, double?)[] { (_bolus.Id.ToString(), 4, null), (carbs.Id.ToString(), null, 25) });
    }

    [Fact]
    public async Task CarbsServedWithAnotherBolus_StayInTheDocumentOfTheirLegacyId_WhenItsBolusIsEdited()
    {
        var other = new Bolus { Id = Guid.CreateVersion7(), Timestamp = At.AddMinutes(30), Insulin = 6, CorrelationId = Guid.CreateVersion7() };
        var carbs = Carbs(null);
        (_bolus.LegacyId, carbs.LegacyId) = ("meal", "meal");
        carbs.CorrelationId = other.CorrelationId;

        await SendAsync(Edited(4), _bolus, carbs, other);

        Updates.Should().BeEquivalentTo(new (string?, double?, double?)[] { ("meal", 4, 25), (other.Id.ToString(), 6, null) });
    }

    [Fact]
    public async Task HalvesOfOneLegacyIdInTwoGroups_GoAsOneMeal_WithTheCarbsAtTheirOwnTime()
    {
        var carbs = Carbs(null);
        (_bolus.LegacyId, carbs.LegacyId) = ("meal", "meal");
        carbs.CorrelationId = Guid.CreateVersion7();
        carbs.Timestamp = At.AddMinutes(15);

        await SendAsync(carbs, Edited(4));

        var meal = _updates.Should().ContainSingle().Subject;
        (meal.Mills, meal.Insulin, meal.Carbs, meal.PreBolus).Should().Be((_bolus.Mills, 4, 25, 15));
    }

    [Fact]
    public async Task AnEditOfAWizardsBolus_RemovesNoDocument()
    {
        _bolus.LegacyId = "wizard";
        var calculation = new BolusCalculation { Id = Guid.CreateVersion7(), Timestamp = At, CorrelationId = _bolus.CorrelationId, LegacyId = "wizard" };

        await SendAsync(Edited(4), _bolus, calculation);

        Updates.Should().Equal(("wizard", 4, null));
        _absorbed.Should().ContainSingle().Which.Should().BeEmpty();
    }

    [Fact]
    public async Task CarbsAddedToASentBolus_AreAnEditOfItsDocument()
    {
        var carbs = Carbs(null);

        await SendAsync(carbs, Created(carbs));

        _creates.Should().BeEmpty();
        Updates.Should().Equal((_bolus.Id.ToString(), 4, 25));
    }

    [Fact]
    public async Task AMealCreatedWhole_IsSentAsNew_AlsoWhenUpstreamCannotBeSearched()
    {
        var carbs = Carbs(null);
        _upstream.Setup(u => u.HoldsAnothersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((bool?)null);

        await SendAsync(carbs, Created(_bolus, carbs));

        _creates.Select(t => (t.Insulin, t.Carbs)).Should().Equal((4, 25));
        _updates.Should().BeEmpty();
    }

    [Fact]
    public async Task AnEditOfCarbsAnotherAppsDocumentHolds_KeepsTheirFatInIt()
    {
        var carbs = Carbs(DataSources.NightscoutConnector);
        (carbs.LegacyId, carbs.FatGrams) = ("pulled", 12);
        var changes = Collecting();
        Wrote(changes, carbs);

        await SendAsync(carbs, changes);

        var sent = _updates.Should().ContainSingle(t => t.LegacyId == "pulled").Subject;
        (sent.Insulin, sent.Carbs, sent.Fat).Should().Be((null, 25, 12));
    }

    [Fact]
    public async Task TwoSendsAtOnce_LeaveTheLastEditUpstream()
    {
        Bolus Of(double units) => new() { Id = _bolus.Id, Timestamp = At, Insulin = units };
        var answered = new TaskCompletionSource();
        _answer = sent => sent.Insulin == 3 ? answered.Task : Task.CompletedTask;

        var first = SendAsync(Edited(3), Of(3));
        var second = SendAsync(Edited(4), Of(4));
        answered.SetResult();
        await Task.WhenAll(first, second);

        _updates.Select(t => t.Insulin).Should().Equal(3, 4);
    }
}
