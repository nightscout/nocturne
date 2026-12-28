using Microsoft.EntityFrameworkCore;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// Temp basals a source sends again with another rate or length under the same id, through
/// <see cref="Nocturne.API.Services.ConnectorPublishing.TreatmentPublisher"/> into SQLite.
/// </summary>
[Trait("Category", "Unit")]
public sealed class CorrectTempBasalsTests : IDisposable
{
    private const string Source = DataSources.GlookoConnector;

    private static readonly DateTime Noon = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTreatmentStore _store = new();

    public void Dispose() => _store.Dispose();

    private static TempBasal Basal(double? rate, int? minutes, string id = "basal", string source = Source, double startsAt = 0) => new()
    {
        LegacyId = id,
        DataSource = source,
        StartTimestamp = Noon.AddHours(startsAt),
        EndTimestamp = minutes is { } length ? Noon.AddHours(startsAt).AddMinutes(length) : null,
        Rate = rate,
        Origin = TempBasalOrigin.Scheduled,
    };

    private async Task StoreAsync(params TempBasal[] basals) =>
        (await _store.Publisher.PublishTempBasalsAsync(basals, basals[0].DataSource!, WriteOrigin.Backfill, reconcile: false))
            .Should().BeTrue();

    private Task<int> CorrectAsync(params TempBasal[] basals) =>
        _store.Publisher.CorrectTempBasalsAsync(basals, Source, WriteOrigin.Live);

    private async Task<(double? Rate, double? Minutes)> StoredAsync(string id = "basal")
    {
        var row = await _store.Context.TempBasals.AsNoTracking().SingleAsync(t => t.LegacyId == id);
        return (row.Rate, (row.EndTimestamp - row.Timestamp)?.TotalMinutes);
    }

    public static TheoryData<double?, int?, double?, int?, double?, int?> Changes => new()
    {
        // stored, sent, expected
        { 0.85, 60, 0.5, 60, 0.5, 60 },
        { 0.85, 60, 0.85, 30, 0.85, 30 },
        { 0.85, 60, 0.0, 90, 0.0, 90 },
        { 0.85, null, 0.85, 60, 0.85, 60 },
        { null, 60, 0.85, 60, 0.85, 60 },
        { 0.85, 60, null, 90, 0.85, 90 },
        // An unknown value replaces no known one.
        { 0.85, 60, null, 60, 0.85, 60 },
        { 0.85, 60, 0.5, null, 0.85, 60 },
        { 0.85, null, 0.5, null, 0.5, null },
        { 0.85, 60, 0.85, 60, 0.85, 60 },
    };

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task A_stored_basal_takes_the_rate_and_length_that_are_known_now(
        double? rate, int? minutes, double? sentRate, int? sentMinutes, double? expectedRate, int? expectedMinutes)
    {
        await StoreAsync(Basal(rate, minutes));

        var corrected = await CorrectAsync(Basal(sentRate, sentMinutes));

        (await StoredAsync()).Should().Be((expectedRate, (double?)expectedMinutes));
        corrected.Should().Be((expectedRate, expectedMinutes) == (rate, minutes) ? 0 : 1);
        (await CorrectAsync(Basal(sentRate, sentMinutes))).Should().Be(0);
    }

    [Fact]
    public async Task A_correction_is_one_live_update_of_the_same_row_and_keeps_its_start()
    {
        await StoreAsync(Basal(0.85, 60, startsAt: 1), Basal(1, 60, "other", startsAt: 3));
        var id = (await _store.Context.TempBasals.AsNoTracking().SingleAsync(t => t.LegacyId == "basal")).Id;
        _store.Changes.Clear();

        await CorrectAsync(Basal(0.5, 30), Basal(1, 60, "other", startsAt: 3), Basal(2, 30, "never stored"));

        var row = await _store.Context.TempBasals.AsNoTracking().SingleAsync(t => t.LegacyId == "basal");
        (row.Id, row.Timestamp, row.EndTimestamp).Should().Be((id, Noon.AddHours(1), Noon.AddHours(1.5)));
        (await _store.Context.TempBasals.CountAsync()).Should().Be(2);
        var change = _store.Changes.Changes.Where(change => change.HasRecords).Should().ContainSingle().Subject;
        change.Origin.Should().Be(WriteOrigin.Live);
        change.Updated.Should().ContainSingle().Which.Should().BeOfType<TempBasal>().Which.Id.Should().Be(id);
        _store.SentToWriteBack.Should().ContainSingle().Which.Id.Should().Be(id);
    }

    [Theory]
    [InlineData(nameof(TempBasal.Rate), 0.3, 30)]
    [InlineData(nameof(TempBasal.EndTimestamp), 0.5, 45)]
    public async Task What_a_person_set_stays_and_the_other_value_follows_the_source(string field, double rate, int minutes)
    {
        await StoreAsync(Basal(0.3, 45));
        var row = await _store.Context.TempBasals.SingleAsync();
        row.EditedFields = [field];
        await _store.Context.SaveChangesAsync();
        _store.Context.ChangeTracker.Clear();

        (await CorrectAsync(Basal(0.5, 30))).Should().Be(1);
        (await StoredAsync()).Should().Be((rate, (double)minutes));
        (await CorrectAsync(Basal(0.5, 30))).Should().Be(0);
    }

    [Theory]
    [InlineData(nameof(TempBasal.EndTimestamp), 5, 45)]
    [InlineData("Timestamp", 0, 60)]
    public async Task In_a_new_zone_a_basal_keeps_only_what_a_person_set(string field, int hour, int minutes)
    {
        await StoreAsync(Basal(0.3, 45));
        (await _store.Context.TempBasals.SingleAsync()).EditedFields = [field];
        await _store.Context.SaveChangesAsync();
        _store.Context.ChangeTracker.Clear();

        await _store.Publisher.RedateTempBasalsAsync([Basal(0.3, 60, startsAt: 5)], Source);

        (await StoredAsync()).Should().Be((0.3, (double)minutes));
        (await _store.Context.TempBasals.AsNoTracking().SingleAsync()).Timestamp.Should().Be(Noon.AddHours(hour));
    }

    [Fact]
    public async Task Of_two_basals_with_one_id_neither_replaces_the_other_and_one_without_a_length_says_nothing()
    {
        await StoreAsync(Basal(0.85, 60));

        (await CorrectAsync(Basal(0.5, 30), Basal(0.85, 60))).Should().Be(0);
        (await CorrectAsync(Basal(0.85, 60), Basal(0.5, 30))).Should().Be(0);

        await CorrectAsync(Basal(0.85, null), Basal(0.5, 30));
        (await StoredAsync()).Should().Be((0.5, 30.0));
    }

    [Fact]
    public async Task Another_source_s_row_and_a_deleted_one_stay_as_they_are()
    {
        await StoreAsync(Basal(0.85, 60, source: DataSources.TwiistConnector));
        (await CorrectAsync(Basal(0.5, 30))).Should().Be(0);

        await StoreAsync(Basal(0.85, 60, "mine"));
        _store.WhileSettling = () => _store.TempBasals.DeleteByLegacyIdAsync("mine", WriteOrigin.Live);
        (await CorrectAsync(Basal(0.5, 30, "mine"))).Should().Be(0);

        (await StoredAsync()).Should().Be((0.85, 60.0));
        (await _store.Context.TempBasals.CountAsync()).Should().Be(1);
    }
}
