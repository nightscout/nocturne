using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Contracts.Events;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Treatments;

[Trait("Category", "Unit")]
public sealed class ServedTreatmentEventsTests : IDataEventSink<Treatment>
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Row = Guid.Parse("00000000-0000-0000-0000-0000000000a1");

    private readonly RecentWrites _recent = new(TimeProvider.System);
    private readonly List<string> _sent = [];
    private readonly Dictionary<int, Action> _before = [];
    private int _sends;

    /// <summary>A second write deletes the dose, and a third restores it between the read of the correction and its send.</summary>
    [Fact]
    public async Task A_dose_restored_while_a_correction_deletes_it_is_created_again()
    {
        var live = true;
        var other = Writes();
        _before[1] = () =>
        {
            live = false;
            other.Note([Row]);
        };
        _before[2] = () =>
        {
            live = true;
            other.Note([Row]);
        };
        var dose = new Treatment { Id = Row.ToString(), RecordId = Row, Insulin = 2.35 };

        await new ServedTreatmentEvents(this, Writes(), _ => Task.FromResult(new ServedByRows(
                live ? [dose] : [], [], live ? new HashSet<string>() : new HashSet<string> { dose.Id! },
                new Dictionary<Guid, IReadOnlySet<string>>(), new HashSet<Guid>(), Array.Empty<Guid>().ToLookup(id => id))))
            .TellAsync(new ToldChanges([new ServedChange(dose, Created: false)]), [Row]);

        _sent.Should().Equal("update", "delete", "create");
    }

    /// <summary>
    /// Another write took the carbs over with a copy, into a meal, and a third one holds them elsewhere. The meal is sent
    /// without them, so the document this write sent of their first copy stays.
    /// </summary>
    [Fact]
    public async Task Carbs_whose_copy_is_left_out_of_a_meal_keep_the_document_of_the_first()
    {
        var copy = Guid.Parse("00000000-0000-0000-0000-0000000000a2");
        var bolus = Guid.Parse("00000000-0000-0000-0000-0000000000b1");
        var other = Writes();
        _before[1] = () =>
        {
            other.Note([Row, copy, bolus]);
            other.Tell([bolus], bolus.ToString(), new HashSet<string>(), creates: true);
            other.Tell([Row, copy], "elsewhere", new HashSet<string> { Row.ToString() }, creates: true);
        };
        var carbs = new Treatment { Id = Row.ToString(), RecordId = Row, Carbs = 24 };
        var meal = new Treatment { Id = bolus.ToString(), RecordId = bolus, CarbsRecordId = copy, Insulin = 2.35, Carbs = 24 };

        await new ServedTreatmentEvents(this, Writes(), _ => Task.FromResult(new ServedByRows(
                [meal], [[Row, copy]], new HashSet<string>(),
                new Dictionary<Guid, IReadOnlySet<string>>(), new HashSet<Guid> { copy }, Array.Empty<Guid>().ToLookup(id => id))))
            .TellAsync(new ToldChanges([new ServedChange(carbs, Created: true)]), [Row]);

        _sent.Should().Equal("create", "update");
    }

    /// <summary>
    /// A temp basal is deleted and stored in a new row under its id, and the create of that row is decided and not sent
    /// when the correction of the first create reads it.
    /// </summary>
    [Fact]
    public async Task A_correction_leaves_a_create_that_is_about_to_be_sent_to_its_own_write()
    {
        const string id = "65f0a1b2c3d4e5f600000001";
        var stored = new Treatment { Id = id, RecordId = Row, EventType = "Temp Basal" };
        var again = new Treatment { Id = id, RecordId = Guid.CreateVersion7(), EventType = "Temp Basal" };
        var deleter = Writes();
        var uploader = Writes();
        _before[1] = () => deleter.Note([Row]);

        await new ServedTreatmentEvents(this, Writes(), _ =>
            {
                deleter.Forget(new HashSet<string> { id }, _recent.Next());
                uploader.Note([again.RecordId!.Value]);
                uploader.Tell([again.RecordId!.Value], id, new HashSet<string> { id }, creates: true).Should().Be(Telling.Unknown);
                return Task.FromResult(new ServedByRows(
                    [again], [], new HashSet<string> { id },
                    new Dictionary<Guid, IReadOnlySet<string>>(), new HashSet<Guid>(), Array.Empty<Guid>().ToLookup(row => row)));
            })
            .TellAsync(new ToldChanges([new ServedChange(stored, Created: true)]), [Row]);

        _sent.Should().Equal("create", "delete", "update");
        uploader.Sent().Select(c => c.Document).Distinct().Should().Equal(id);
    }

    /// <summary>A delete goes out while a correction sends its create, and clients may have it first or last.</summary>
    [Fact]
    public async Task A_create_of_a_correction_that_a_delete_crosses_is_sent_again()
    {
        var dose = new Treatment { Id = Row.ToString(), RecordId = Row, Insulin = 2.35 };
        var other = Writes();
        _before[1] = () => other.Note([Row]);
        _before[2] = () => other.Forget(new HashSet<string> { dose.Id! }, _recent.Next());

        await new ServedTreatmentEvents(this, Writes(), _ => Task.FromResult(new ServedByRows(
                [dose], [], new HashSet<string>(), new Dictionary<Guid, IReadOnlySet<string>>(), new HashSet<Guid>(),
                Array.Empty<Guid>().ToLookup(id => id))))
            .TellAsync(new ToldChanges([]) { Removed = [dose] }, [Row]);

        _sent.Should().Equal("delete", "create", "delete", "create");
    }

    /// <summary>
    /// A second round of corrections deletes a temp basal while the upload that stored it again sends its create. That
    /// upload was noted before the round began, so no newer note names it.
    /// </summary>
    [Fact]
    public async Task A_create_that_the_delete_of_a_later_correction_crosses_is_sent_again()
    {
        const string id = "65f0a1b2c3d4e5f600000001";
        var first = new Treatment { Id = id, RecordId = Row, EventType = "Temp Basal" };
        var again = new Treatment { Id = id, RecordId = Guid.CreateVersion7(), EventType = "Temp Basal" };
        var deleter = Writes();
        var uploader = Writes();
        var reads = new List<IReadOnlyCollection<Guid>>();
        _before[1] = () => deleter.Note([Row]);
        _before[2] = () =>
        {
            deleter.Note([Row]);
            deleter.Forget(new HashSet<string> { id }, _recent.Next());
            uploader.Note([again.RecordId!.Value]);
            uploader.Tell([again.RecordId!.Value], id, new HashSet<string> { id }, creates: true).Should().Be(Telling.Unknown);
        };
        _before[3] = () => uploader.Sent().Should().BeEmpty();

        await new ServedTreatmentEvents(this, Writes(), rows =>
            {
                reads.Add(rows);
                return Task.FromResult(new ServedByRows(
                    [reads.Count == 1 ? first : again], [], reads.Count == 2 ? new HashSet<string> { id } : new HashSet<string>(),
                    new Dictionary<Guid, IReadOnlySet<string>>(), new HashSet<Guid>(), Array.Empty<Guid>().ToLookup(row => row)));
            })
            .TellAsync(new ToldChanges([new ServedChange(first, Created: true)]), [Row]);

        _sent.Should().Equal("create", "update", "delete", "update", "delete", "create");
        reads.Should().HaveCount(3);
        reads[2].Should().Contain(again.RecordId!.Value);
    }

    /// <summary>The carbs join a dose clients hold, so the meal is an update, and nothing of it is on its way once it is sent.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Nothing_of_a_write_is_on_its_way_once_its_send_ends(bool fails)
    {
        var carbs = Guid.CreateVersion7();
        var meal = new Treatment { Id = Row.ToString(), RecordId = Row, CarbsRecordId = carbs, Insulin = 2.35, Carbs = 24 };
        var creator = Writes();
        creator.Note([Row]);
        var writer = Writes();
        creator.Tell([Row], meal.Id, new HashSet<string> { meal.Id }, creates: true);
        creator.Sent();
        if (fails)
            _before[1] = () => throw new InvalidOperationException();

        var tell = () => new ServedTreatmentEvents(this, writer, _ => throw new InvalidOperationException())
            .TellAsync(new ToldChanges([new ServedChange(meal, Created: true)]), [Row, carbs]);

        if (fails)
            await tell.Should().ThrowAsync<InvalidOperationException>();
        else
            await tell();
        Writes().Tell([carbs], meal.Id, new HashSet<string> { meal.Id }, creates: false).Should().Be(Telling.Unknown, "it is not coming");
    }

    public Task OnServedChangedAsync(
        IReadOnlyList<Treatment> created, IReadOnlyList<Treatment> updated, IReadOnlyList<Treatment> removed, CancellationToken ct = default)
    {
        if (_before.TryGetValue(++_sends, out var act))
            act();
        _sent.AddRange([.. removed.Select(_ => "delete"), .. created.Select(_ => "create"), .. updated.Select(_ => "update")]);
        return Task.CompletedTask;
    }

    private OverlappingWrites Writes() =>
        new(_recent, SettableTenantAccessor.Resolved(TenantId), NullLogger<OverlappingWrites>.Instance);
}
