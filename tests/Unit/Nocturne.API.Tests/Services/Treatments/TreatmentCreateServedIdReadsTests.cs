using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// A client re-sending treatments it read back (AAPS's nightscoutId, Loop's objectIdCache) sends the
/// ids reads served, which a create keys to the stored records with the same reads however many it sends.
/// The response a create names each treatment by is read the same way.
/// </summary>
public class TreatmentCreateServedIdReadsTests
{
    private readonly List<Mock> _stores = [];

    [Fact]
    public async Task AResendOfFiftyServedIdsReadsWhatAResendOfOneReads()
    {
        var one = await ReadsAsync(1);
        var fifty = await ReadsAsync(50);

        fifty.Should().Be(one);
        one.Should().Be(LegacyTreatmentTables.ByServedPrecedence.Count + 1,
            "each table is read once for every served id, and the state spans once for those no record holds");
    }

    [Fact]
    public async Task ACreateOfFiftyCarbOnlyTreatmentsReadsWhatACreateOfOneReads()
    {
        var one = (await CreateCarbsAsync(1)).Reads;
        var fifty = await CreateCarbsAsync(50);

        fifty.Reads.Should().Be(one);
        fifty.Created.Should().HaveCount(50);
    }

    [Fact]
    public async Task ACreateOfCarbsNamesEachByTheBolusItIsServedWith()
    {
        var created = await CreateCarbsAsync(3);

        created.Created.Select(c => c.Id).Should().Equal(created.Served.Select(b => b.Id.ToString()));
        created.Stored.OfType<StoredTreatment.Named>().Select(n => n.Mills)
            .Should().Equal(created.Served.Select(b => b.Mills));
    }

    [Fact]
    public async Task ReadingBackFiftyCarbsWhoseBolusHasAnotherTimeReadsWhatReadingBackOneReads()
    {
        await CreateCarbsAsync(1);
        var one = _readBackReads;
        var fifty = await CreateCarbsAsync(50);

        _readBackReads.Should().Be(one);
        _readBack!.Served.Select(t => t?.Id).Should().Equal(fifty.Served.Select(b => b.Id.ToString()));
    }

    [Fact]
    public async Task ACreateOfFiftyOverridesReadsWhatACreateOfOneReads()
    {
        var one = (await CreateOverridesAsync(1)).Reads;
        var fifty = await CreateOverridesAsync(50);

        fifty.Reads.Should().Be(one);
        fifty.Created.Select(c => c.Id).Should().Equal(fifty.Spans.Values.Select(s => s.Id));
    }

    [Fact]
    public async Task AResendOfIdsDuplicateGroupsAreServedUnderLooksUpTheirPrimariesOnceForTheBatch()
    {
        var one = await ResendGroupIdsAsync(1);
        var fifty = await ResendGroupIdsAsync(50);

        fifty.Lookups.Should().Be(one.Lookups);
        fifty.BolusReads.Should().Be(one.BolusReads);
        one.Lookups.Should().Be(1, "the primaries of every group named are looked up together");
        fifty.Keys.Should().Equal(fifty.PrimaryKeys, "each treatment is written onto the primary its id reaches");
    }

    /// <returns>
    /// The lookups of the primaries the ids reach, the bolus reads, which find the named records and
    /// then their primaries, the keys the treatments were decomposed under, and the primaries' keys.
    /// </returns>
    private async Task<(int Lookups, int BolusReads, List<string?> Keys, List<string?> PrimaryKeys)> ResendGroupIdsAsync(int count)
    {
        var named = Enumerable.Range(0, count)
            .Select(i => new Bolus { Id = Guid.CreateVersion7(), LegacyId = $"relay-{i}", Insulin = 1, Timestamp = DateTime.UnixEpoch.AddMilliseconds(1_780_000_000_000 + i) })
            .ToList();
        var primaries = named.ToDictionary(
            b => b.Id, b => new Bolus { Id = Guid.CreateVersion7(), LegacyId = $"pump-{b.LegacyId}", Insulin = 1, Timestamp = b.Timestamp });
        var resent = named
            .Select(b => new Treatment { Id = MongoObjectId.FromGuid(b.Id), EventType = "Correction Bolus", Insulin = 1, Mills = b.Mills })
            .ToList();

        var keys = new List<string?>();
        await CreateAsync(resent, treatment =>
        {
            keys.Add(treatment.Id);
            return new DecompositionResult();
        }, boluses: [.. named, .. primaries.Values], primaryOf: primaries.ToDictionary(p => p.Key, p => p.Value.Id));

        return (Calls(nameof(IV4ToLegacyProjectionService.GetServedPrimaryIdsAsync)),
            _bolusReads!.Invocations.Count(i => i.Method.Name == nameof(IBolusRepository.GetByServedIdsAsync)),
            keys, [.. named.Select(b => primaries[b.Id].LegacyId)]);
    }

    private Mock<IBolusRepository>? _bolusReads;
    private TreatmentReadBack? _readBack;
    private int _readBackReads;

    private int Calls(string method) => _stores.Sum(s => s.Invocations.Count(i => i.Method.Name == method));

    private async Task<int> ReadsAsync(int count)
    {
        var resent = Enumerable.Range(0, count)
            .Select(i => new Treatment { Id = MongoObjectId.FromGuid(Guid.CreateVersion7()), EventType = "Note", Notes = $"n{i}", Mills = 1_780_000_000_000 + i })
            .ToList();
        return (await CreateAsync(resent, _ => new DecompositionResult())).Reads;
    }

    private async Task<(int Reads, IReadOnlyList<Treatment> Created, IReadOnlyList<StoredTreatment> Stored, List<Bolus> Served)> CreateCarbsAsync(int count)
    {
        var served = new List<Bolus>();
        var meals = new List<IV4Record>();
        var treatments = Enumerable.Range(0, count)
            .Select(i => new Treatment { Id = $"carb-{i}", EventType = "Carb Correction", Carbs = 20, Mills = 1_780_000_000_000 + i })
            .ToList();
        var result = await CreateAsync(treatments, treatment =>
        {
            var correlationId = Guid.CreateVersion7();
            var carb = new CarbIntake { Id = Guid.CreateVersion7(), CorrelationId = correlationId, Carbs = 20, LegacyId = treatment.Id };
            var bolus = new Bolus { Id = Guid.CreateVersion7(), CorrelationId = correlationId, Insulin = 2, Timestamp = DateTime.UnixEpoch.AddMilliseconds(treatment.Mills + 5) };
            served.Add(bolus);
            meals.Add(bolus);
            meals.Add(carb);
            var decomposed = new DecompositionResult { CorrelationId = correlationId };
            decomposed.CreatedRecords.Add(carb);
            return decomposed;
        }, meals: meals);
        return (result.Reads, result.Created, result.Stored, served);
    }

    private async Task<(int Reads, IReadOnlyList<Treatment> Created, Dictionary<string, Treatment> Spans)> CreateOverridesAsync(int count)
    {
        var treatments = Enumerable.Range(0, count)
            .Select(i => new Treatment { Id = $"override-{i}", EventType = "Temporary Override", Duration = 30, Mills = 1_780_000_000_000 + i })
            .ToList();
        var spans = treatments.ToDictionary(
            t => t.Id!, t => new Treatment { Id = Guid.CreateVersion7().ToString(), EventType = t.EventType, Mills = t.Mills });
        var result = await CreateAsync(treatments, treatment =>
        {
            var decomposed = new DecompositionResult { CorrelationId = Guid.CreateVersion7() };
            decomposed.CreatedRecords.Add(new StateSpan { OriginalId = treatment.Id, Category = StateSpanCategory.Override });
            return decomposed;
        }, spans: spans);
        return (result.Reads, result.Created, spans);
    }

    private async Task<(int Reads, IReadOnlyList<Treatment> Created, IReadOnlyList<StoredTreatment> Stored)> CreateAsync(
        IReadOnlyList<Treatment> treatments, Func<Treatment, DecompositionResult> decompose,
        List<IV4Record>? meals = null, IReadOnlyDictionary<string, Treatment>? spans = null,
        IReadOnlyList<Bolus>? boluses = null, IReadOnlyDictionary<Guid, Guid>? primaryOf = null)
    {
        _stores.Clear();
        var decomposer = new Mock<IPerTreatmentDecomposer>().AnswersBatchPerTreatment();
        decomposer.Setup(d => d.DecomposeAsync(It.IsAny<Treatment>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Treatment treatment, WriteOrigin _, CancellationToken _) => decompose(treatment));
        var projection = Store<IV4ToLegacyProjectionService>();
        projection.Setup(p => p.GetStateSpanTreatmentIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>());
        projection.Setup(p => p.GetServedPrimaryIdsAsync(It.IsAny<IReadOnlyCollection<IV4Record>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<IV4Record> records, CancellationToken _) =>
                (IReadOnlyDictionary<Guid, Guid>)records.Where(r => primaryOf?.ContainsKey(r.Id) == true)
                    .ToDictionary(r => r.Id, r => primaryOf![r.Id]));
        projection.Setup(p => p.GetProjectedStateSpanTreatmentsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> keys, CancellationToken _) =>
                (IReadOnlyDictionary<string, Treatment>)keys.ToDictionary(k => k, k => spans![k]));
        var bolusRepository = Table<IBolusRepository, Bolus>();
        _bolusReads = bolusRepository;
        if (boluses is not null)
            bolusRepository.Setup(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) =>
                    boluses.Where(b => ids.Contains(MongoObjectId.FromGuid(b.Id))).ToList());
        bolusRepository.Setup(r => r.GetByCorrelationIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Guid> ids, CancellationToken _) => meals?.OfType<Bolus>().Where(b => ids.Contains(b.CorrelationId!.Value)) ?? []);
        var carbRepository = Table<ICarbIntakeRepository, CarbIntake>();
        carbRepository.Setup(r => r.GetByCorrelationIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Guid> ids, CancellationToken _) => meals?.OfType<CarbIntake>().Where(c => ids.Contains(c.CorrelationId!.Value)) ?? []);
        var service = new TreatmentReadService(
            projection.Object,
            decomposer.Object,
            TestLegacyRepositories.Of(
                tempBasals: Table<ITempBasalRepository, TempBasal>().Object,
                boluses: bolusRepository.Object,
                carbIntakes: carbRepository.Object,
                bgChecks: Table<IBGCheckRepository, BGCheck>().Object,
                notes: Table<INoteRepository, Note>().Object,
                deviceEvents: Table<IDeviceEventRepository, DeviceEvent>().Object,
                bolusCalculations: Table<IBolusCalculationRepository, BolusCalculation>().Object,
                profileActivations: Table<IProfileActivationRepository, ProfileActivation>().Object),
            Mock.Of<IStateSpanService>(),
            new NothingSentRecords(),
            NullLogger<TreatmentReadService>.Instance);

        var stored = new List<StoredTreatment>();
        var created = await service.CreateAsync(treatments, WriteOrigin.Live, CancellationToken.None, stored);

        var reads = _stores.Sum(s => s.Invocations.Count);
        projection.Setup(p => p.GetProjectedOfCorrelationsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> groups, CancellationToken _) =>
            [
                .. (meals ?? []).OfType<Bolus>().Where(b => groups.Contains(b.CorrelationId!.Value)).Select(b => new Treatment
                {
                    Id = b.Id.ToString(), RecordId = b.Id,
                    CarbsRecordId = meals!.OfType<CarbIntake>().Single(c => c.CorrelationId == b.CorrelationId).Id,
                }),
            ]);
        _readBack = await service.ReadBackAsync(stored, CancellationToken.None);
        _readBackReads = _stores.Sum(s => s.Invocations.Count) - reads;
        return (reads, [.. created], stored);
    }

    private Mock<T> Store<T>() where T : class
    {
        var mock = new Mock<T>();
        _stores.Add(mock);
        return mock;
    }

    private Mock<TRepository> Table<TRepository, TRecord>()
        where TRepository : class, ILegacyKeyedRepository<TRecord>
        where TRecord : class, IV4Record
    {
        var mock = Store<TRepository>();
        mock.As<ILegacyKeyedRepository<TRecord>>()
            .Setup(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        return mock;
    }
}
