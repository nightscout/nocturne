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
