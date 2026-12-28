using Microsoft.EntityFrameworkCore;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Mappers.V4;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// A mylife percentage program and the rate reported at its start, published as one record over the rows that an
/// earlier sync stored. The records are shaped as the mylife mapper makes them, which this project cannot call.
/// </summary>
[Trait("Category", "Unit")]
public sealed class MyLifeJoinedProgramResyncTests : IDisposable
{
    private static readonly DateTime Start = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTreatmentStore _store = new();

    public void Dispose() => _store.Dispose();

    private static TempBasal Program() => new()
    {
        StartTimestamp = Start,
        EndTimestamp = Start.AddMinutes(30),
        Origin = TempBasalOrigin.Manual,
        LegacyId = "program",
    };

    private static TempBasal Rate() => new()
    {
        StartTimestamp = Start,
        Rate = 0.4,
        Origin = TempBasalOrigin.Scheduled,
        LegacyId = "rate",
    };

    private static TempBasal Joined() => new()
    {
        StartTimestamp = Start,
        EndTimestamp = Start.AddMinutes(30),
        Rate = 0.4,
        Origin = TempBasalOrigin.Manual,
        LegacyId = "rate",
    };

    private async Task SyncAsync(params TempBasal[] records)
    {
        foreach (var record in records)
            record.DataSource = DataSources.MyLifeConnector;
        (await _store.Publisher.PublishTempBasalsAsync(records, DataSources.MyLifeConnector, WriteOrigin.Live)).Should().BeTrue();
    }

    private sealed record Row(string? LegacyId, double? Rate, DateTime? End);

    private Task<List<Row>> LiveAsync() =>
        _store.Context.TempBasals.AsNoTracking().OrderBy(t => t.Timestamp)
            .Select(t => new Row(t.LegacyId, t.Rate, t.EndTimestamp)).ToListAsync();

    [Fact]
    public async Task Two_stored_rows_become_the_one_with_the_reported_rate()
    {
        await SyncAsync(Program(), Rate());

        await SyncAsync(Joined());

        (await LiveAsync()).Should().Equal(new Row("rate", 0.4, null));
    }

    [Fact]
    public async Task The_joined_record_replaces_a_program_stored_alone()
    {
        await SyncAsync(Program());

        await SyncAsync(Joined());

        (await LiveAsync()).Should().Equal(new Row("rate", 0.4, Start.AddMinutes(30)));
    }

    [Fact]
    public async Task A_rate_row_that_a_person_edited_stays_as_they_left_it()
    {
        await SyncAsync(Program(), Rate());
        await _store.Context.TempBasals.Where(row => row.LegacyId == "rate")
            .ExecuteUpdateAsync(row => row
                .SetProperty(r => r.Rate, 0.7)
                .SetProperty(r => r.EndTimestamp, Start.AddMinutes(20)));

        await SyncAsync(Joined());

        (await LiveAsync()).Should().Equal(new Row("rate", 0.7, Start.AddMinutes(20)));
    }

    [Fact]
    public async Task A_rate_row_that_a_person_deleted_stays_deleted()
    {
        await SyncAsync(Program(), Rate());
        await _store.Context.TempBasals.Where(row => row.LegacyId == "rate")
            .ExecuteUpdateAsync(row => row
                .SetProperty(r => r.DeletedAt, Start.AddDays(1))
                .SetProperty(r => EF.Property<bool>(r, NocturneDbContext.DeletedByUserProperty), true));

        await SyncAsync(Joined());

        (await LiveAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task The_stored_record_is_served_to_a_Nightscout_client_with_the_reported_rate_as_absolute()
    {
        await SyncAsync(Joined());

        var stored = await _store.Context.TempBasals.AsNoTracking().SingleAsync();
        var served = TempBasalToTreatmentMapper.ToTreatment(TempBasalMapper.ToDomainModel(stored));

        served.Absolute.Should().Be(0.4);
        served.Percent.Should().BeNull();
        served.Duration.Should().Be(30);
    }
}
