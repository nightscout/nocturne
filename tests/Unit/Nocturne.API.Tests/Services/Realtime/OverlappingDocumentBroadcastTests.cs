using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Entries;
using Nocturne.API.Services.Health;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Realtime;

/// <summary>
/// A client that applies every live event of a legacy collection in order holds what reads serve, when a second write
/// of a document commits after the first and sends its events before it.
/// </summary>
[Trait("Category", "Unit")]
public sealed class OverlappingDocumentBroadcastTests
{
    private const string Id = "5f8d0c1e8a7b4c3d9e5f0001";
    private const string OtherId = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";

    private readonly ServedDocumentsDouble _served = new();
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();
    private readonly List<(string Action, object? Document)> _sent = [];
    private readonly Dictionary<string, object> _held = [];
    private Func<Task>? _beforeTheFirstEvent;

    public OverlappingDocumentBroadcastTests()
    {
        _broadcast.Setup(b => b.BroadcastStorageCreateAsync(It.IsAny<string>(), It.IsAny<object>()))
            .Returns<string, object>((_, payload) => ReceiveAsync("create", DocumentOf(payload)));
        _broadcast.Setup(b => b.BroadcastStorageUpdateAsync(It.IsAny<string>(), It.IsAny<object>()))
            .Returns<string, object>((_, payload) => ReceiveAsync("update", DocumentOf(payload)));
        _broadcast.Setup(b => b.BroadcastStorageDeleteAsync(It.IsAny<string>(), It.IsAny<object>()))
            .Returns<string, object>((_, _) => ReceiveAsync("delete", null));
    }

    public static TheoryData<string> Kinds =>
        ["entries", "devicestatus", "activity", "profiles", "food", "heartrate", "stepcount", "bodyweight", "fluidintake"];

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task An_edit_a_later_edit_overtakes_leaves_the_later_one(string kind)
    {
        var (first, second) = (Document(kind), Document(kind));
        _held[Id] = first;
        _beforeTheFirstEvent = () => EditAsync(second);

        await EditAsync(first);

        _sent.Should().Equal(("update", second), ("update", first), ("update", second));
        _held[Id].Should().BeSameAs(second);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task An_edit_a_delete_overtakes_does_not_bring_the_document_back(string kind)
    {
        var edited = Document(kind);
        _held[Id] = edited;
        _beforeTheFirstEvent = () => DeleteAsync(edited);

        await EditAsync(edited);

        _sent.Select(s => s.Action).Should().Equal("delete", "update", "delete");
        _held.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_create_a_delete_overtakes_leaves_nothing(string kind)
    {
        var created = Document(kind);
        _beforeTheFirstEvent = () => DeleteAsync(created);

        await CreateAsync(created);

        _held.Should().BeEmpty();
    }

    /// <summary>A client that dropped the document takes no update of it, and one that holds it adds a create beside it.</summary>
    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_delete_a_create_overtakes_leaves_one_document(string kind)
    {
        var (deleted, stored) = (Document(kind), Document(kind));
        _held[Id] = deleted;
        _beforeTheFirstEvent = () => CreateAsync(stored);

        await DeleteAsync(deleted);

        _sent.Select(s => s.Action).Should().Equal("create", "delete", "delete", "create");
        _held[Id].Should().BeSameAs(stored);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_write_nothing_overlaps_sends_its_event_and_reads_nothing(string kind)
    {
        var document = Document(kind);

        await CreateAsync(document);
        await EditAsync(document);
        await DeleteAsync(document);

        _sent.Select(s => s.Action).Should().Equal("create", "update", "delete");
        _served.Reads.Should().Be(0);
    }

    [Fact]
    public async Task A_document_that_cannot_be_read_again_stays_as_it_was_sent()
    {
        _beforeTheFirstEvent = async () =>
        {
            await EditAsync(Document("food"));
            _served.Fails = new DbUpdateException();
        };

        await EditAsync(Document("food"));

        _sent.Select(s => s.Action).Should().Equal("update", "update");
    }

    /// <summary>A person marked it as no glucose: it is not deleted, and its edit tells clients nothing.</summary>
    [Fact]
    public async Task An_entry_that_is_stored_and_not_served_is_not_deleted()
    {
        _beforeTheFirstEvent = async () =>
        {
            await EditAsync(Document("entries"));
            _served.Served.Clear();
            _served.StoredUnserved.Add(Id);
        };

        await EditAsync(Document("entries"));

        _sent.Select(s => s.Action).Should().Equal("update", "update");
    }

    [Fact]
    public async Task An_edit_that_overlaps_a_delete_of_many_does_not_bring_the_document_back()
    {
        var edited = Document("food");
        _beforeTheFirstEvent = () =>
        {
            _served.Served.Clear();
            return Subscriber().OnChangedAsync(
                RecordsChanged.Of<Food>(
                    WriteOrigin.Live, deleted: [.. Enumerable.Range(0, 600).Select(i => new Food { Id = $"{i}" }), (Food)edited]),
                CancellationToken.None);
        };

        await EditAsync(edited);

        _held.Should().BeEmpty();
        _sent.Should().HaveCount(3, "the delete of many is one event");
    }

    /// <summary>One write names the document by the id it is stored under, and the other by the one that serves it.</summary>
    [Fact]
    public async Task Writes_that_name_a_document_by_different_ids_find_each_other()
    {
        const string stored = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
        var (first, second) = (new Food { Id = stored }, new Food { Id = MongoObjectId.Coerce(stored) });
        _beforeTheFirstEvent = () =>
        {
            _served.Served[stored] = second;
            return Subscriber().OnChangedAsync(RecordsChanged.Of<Food>(WriteOrigin.Live, updated: [second]), CancellationToken.None);
        };

        await Subscriber().OnChangedAsync(RecordsChanged.Of<Food>(WriteOrigin.Live, updated: [first]), CancellationToken.None);

        _sent.Should().Equal(("update", second), ("update", first), ("update", second));
    }

    /// <summary>A record is found by the uuid of its row too, and clients hold it by the id that serves it.</summary>
    [Fact]
    public async Task A_health_record_deleted_by_its_row_is_the_one_a_create_sends()
    {
        var created = new BodyWeight { Id = Id, WeightKg = 70 };
        _beforeTheFirstEvent = () =>
        {
            var repository = new Mock<IHealthSeriesRepository<BodyWeight>>();
            repository.Setup(r => r.GetByIdAsync(OtherId, It.IsAny<CancellationToken>())).ReturnsAsync(created);
            repository.Setup(r => r.DeleteAsync(OtherId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            _served.Served.Clear();
            return new BodyWeightService(repository.Object, Mock.Of<IDocumentProcessingService>(), _broadcast.Object, _served.OfARequest())
                .DeleteBodyWeightAsync(OtherId);
        };

        await CreateAsync(created);

        _sent.Select(s => s.Action).Should().Equal("delete", "create", "delete");
        _broadcast.Verify(b => b.BroadcastStorageDeleteAsync("bodyweight", It.Is<StorageDeleteEvent>(e => e.Identifier == Id)), Times.Exactly(2));
    }

    /// <summary>AAPS runs a command in a setting when its event arrives.</summary>
    [Fact]
    public async Task A_setting_is_never_sent_again()
    {
        _beforeTheFirstEvent = () => EditAsync(new Settings { Id = Id, Key = "command" });

        await EditAsync(new Settings { Id = Id, Key = "command" });

        _sent.Should().HaveCount(2);
    }

    /// <summary>One that only opened an override is stored as its span.</summary>
    [Fact]
    public async Task A_status_that_no_read_finds_and_nobody_deleted_is_not_deleted()
    {
        _beforeTheFirstEvent = async () =>
        {
            await EditAsync(Document("devicestatus"));
            _served.Served.Clear();
            _served.StoredUnserved.Add(Id);
        };

        await EditAsync(Document("devicestatus"));

        _sent.Select(s => s.Action).Should().Equal("update", "update");
    }

    [Fact]
    public async Task An_activity_whose_id_two_kinds_share_is_not_sent_as_the_other()
    {
        _served.SharedByTwoKinds = true;
        _beforeTheFirstEvent = () => EditAsync(Document("activity"));

        await EditAsync(Document("activity"));

        _sent.Select(s => s.Action).Should().Equal("update", "update");
    }

    private static object Document(string kind) => kind switch
    {
        "entries" => new Entry { Id = Id, Type = "sgv" },
        "devicestatus" => new DeviceStatus { Id = Id },
        "activity" => new Activity { Id = Id },
        "profiles" => new Profile { Id = Id },
        "heartrate" => new HeartRate { Id = Id },
        "stepcount" => new StepCount { Id = Id },
        "bodyweight" => new BodyWeight { Id = Id, WeightKg = 70 },
        "fluidintake" => new FluidIntake { Id = Id },
        _ => new Food { Id = Id },
    };

    private Task CreateAsync(object document) => WriteAsync(document, created: true);

    private Task EditAsync(object document) => WriteAsync(document, created: false);

    /// <summary>A write of a request of its own: it commits, then announces.</summary>
    private Task WriteAsync(object document, bool created)
    {
        var (entries, activities, subscriber) = (Entries(), Activities(document), Subscriber());
        var series = Series(document);
        _served.Served[Id] = document;
        if (series is not null)
            return created ? series.Create() : series.Edit();

        return document switch
        {
            Entry entry => created ? entries.OnCreatedAsync([entry]) : entries.OnUpdatedAsync(entry),
            Activity activity => created
                ? activities.CreateActivitiesAsync([activity], WriteOrigin.Live)
                : activities.UpdateActivityAsync(Id, activity, WriteOrigin.Live),
            _ => subscriber.OnChangedAsync(
                new RecordsChanged(
                    [new RecordTypeChange(document.GetType(), WriteOrigin.Live, created ? [document] : [], created ? [] : [document], [])]),
                CancellationToken.None),
        };
    }

    private Task DeleteAsync(object document)
    {
        var (entries, activities, subscriber) = (Entries(), Activities(document), Subscriber());
        var series = Series(document);
        _served.Served.Remove(Id);
        if (series is not null)
            return series.Delete();

        return document switch
        {
            Entry entry => entries.OnDeletedAsync(entry),
            Activity => activities.AnnounceDeletedAsync([Id]),
            _ => subscriber.OnChangedAsync(
                new RecordsChanged([new RecordTypeChange(document.GetType(), WriteOrigin.Live, [], [], [document])]), CancellationToken.None),
        };
    }

    /// <summary>The writes of the health series <paramref name="document"/> belongs to, by a request of its own.</summary>
    private SeriesWrites? Series(object document) => document switch
    {
        HeartRate record => Writes<HeartRate, IHeartRateRepository>(record, (repository, processing) =>
        {
            var service = new HeartRateService(repository, processing, _broadcast.Object, Mock.Of<IHealthSourceRule>(), served: _served.OfARequest());
            return new(() => service.CreateHeartRatesAsync([record], WriteOrigin.Live), () => service.UpdateHeartRateAsync(Id, record), () => service.DeleteHeartRateAsync(Id));
        }),
        StepCount record => Writes<StepCount, IObservedHealthSeriesRepository<StepCount>>(record, (repository, processing) =>
        {
            var service = new StepCountService(repository, processing, _broadcast.Object, Mock.Of<IHealthSourceRule>(), served: _served.OfARequest());
            return new(() => service.CreateStepCountsAsync([record], WriteOrigin.Live), () => service.UpdateStepCountAsync(Id, record), () => service.DeleteStepCountAsync(Id));
        }),
        BodyWeight record => Writes<BodyWeight, IHealthSeriesRepository<BodyWeight>>(record, (repository, processing) =>
        {
            var service = new BodyWeightService(repository, processing, _broadcast.Object, _served.OfARequest());
            return new(() => service.CreateBodyWeightsAsync([record], WriteOrigin.Live), () => service.UpdateBodyWeightAsync(Id, record), () => service.DeleteBodyWeightAsync(Id));
        }),
        FluidIntake record => Writes<FluidIntake, IObservedHealthSeriesRepository<FluidIntake>>(record, (repository, processing) =>
        {
            var service = new FluidIntakeService(repository, processing, _broadcast.Object, _served.OfARequest());
            return new(() => service.CreateFluidIntakesAsync([record], WriteOrigin.Live), () => service.UpdateFluidIntakeAsync(Id, record), () => service.DeleteFluidIntakeAsync(Id));
        }),
        _ => null,
    };

    private sealed record SeriesWrites(Func<Task> Create, Func<Task> Edit, Func<Task> Delete);

    private static SeriesWrites Writes<T, TRepository>(T record, Func<TRepository, IDocumentProcessingService, SeriesWrites> of)
        where T : class, IProcessableDocument
        where TRepository : class, IHealthSeriesRepository<T>
    {
        var repository = new Mock<TRepository>();
        repository.Setup(r => r.UpsertAsync(It.IsAny<IReadOnlyCollection<T>>(), It.IsAny<CancellationToken>())).ReturnsAsync([record]);
        repository.Setup(r => r.UpdateAsync(Id, It.IsAny<T>(), It.IsAny<CancellationToken>())).ReturnsAsync(record);
        repository.Setup(r => r.GetByIdAsync(Id, It.IsAny<CancellationToken>())).ReturnsAsync(record);
        repository.Setup(r => r.DeleteAsync(Id, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var processing = new Mock<IDocumentProcessingService>();
        processing.Setup(p => p.ProcessDocuments(It.IsAny<IEnumerable<T>>())).Returns((IEnumerable<T> given) => given);
        return of(repository.Object, processing.Object);
    }

    private LegacyStorageRecordChangeSubscriber Subscriber() => new(_broadcast.Object, _served.OfARequest());

    private SignalREntryEventSink Entries() => new(
        Mock.Of<ITenantCache>(), _broadcast.Object, TimeProvider.System, NullLogger<SignalREntryEventSink>.Instance, _served.OfARequest());

    private ActivityService Activities(object document)
    {
        var activity = document as Activity ?? new Activity();
        var spans = new Mock<IStateSpanService>();
        spans.Setup(s => s.UpdateActivityAsync(Id, It.IsAny<Activity>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(activity);
        spans.Setup(s => s.CreateActivitiesAsync(It.IsAny<IEnumerable<Activity>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkWrite<Activity>([activity], 0));
        var processing = new Mock<IDocumentProcessingService>();
        processing.Setup(p => p.ProcessDocuments(It.IsAny<IEnumerable<Activity>>())).Returns((IEnumerable<Activity> given) => given);
        var decomposer = new Mock<IActivityDecomposer>();
        decomposer.Setup(d => d.PointAtStoredAsync(It.IsAny<IReadOnlyList<Activity>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Activity, PulledCopy>());
        decomposer.Setup(d => d.Classify(It.IsAny<Activity>())).Returns(ActivityDestination.StateSpan);
        return new ActivityService(
            spans.Object, Mock.Of<ISleepService>(), processing.Object, _broadcast.Object, Mock.Of<IDataEventSink<Activity>>(),
            decomposer.Object, Mock.Of<IHeartRateService>(), Mock.Of<IStepCountService>(), NullLogger<ActivityService>.Instance,
            served: _served.OfARequest());
    }

    /// <summary>A v3 client stores a created and an updated document alike, and drops a deleted one.</summary>
    private async Task ReceiveAsync(string action, object? document)
    {
        if (Interlocked.Exchange(ref _beforeTheFirstEvent, null) is { } act)
            await act();

        _sent.Add((action, document));
        if (document is null)
            _held.Remove(Id);
        else
            _held[Id] = document;
    }

    private static object DocumentOf(object payload) => payload is StorageDocumentEvent sent
        ? sent.Doc
        : payload.GetType().GetProperty("data")!.GetValue(payload) switch
        {
            IEnumerable<object> many => many.Single(),
            var one => one!,
        };
}
