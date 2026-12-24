using System.Globalization;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>
/// A bolus Glooko sends again with another amount is stored once, when the sync read enough to know that it is the
/// same bolus. Otherwise both rows stay.
/// </summary>
[Trait("Category", "Unit")]
public class GlookoChangedDoseSyncTests
{
    private static readonly DateTime Now = new(2026, 7, 20, 10, 0, 0, DateTimeKind.Utc);

    private readonly StoringConnectorPublisher _store = new();
    private readonly ListLogger<GlookoConnectorService> _log = new();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(Now));

    private IEnumerable<double> StoredDoses => _store.Stored.Values.OfType<Bolus>().Select(bolus => bolus.Insulin);

    private int StoredCarbs => _store.Stored.Values.OfType<CarbIntake>().Count();

    private IEnumerable<string> ChangeLines =>
        _log.Messages.Where(message => message.Contains("Glooko changed the amount of stored boluses"));

    private Task<SyncResult> SyncAsync(
        bool useV3Api, double? units, bool withEveryBolusSeries = true, SyncDataType[]? types = null,
        Func<string, string>? edit = null, int hoursIntoWindow = 48, DateTime? from = null,
        DateTime? to = null)
    {
        var amount = units?.ToString(CultureInfo.InvariantCulture) ?? "null";
        var handler = new GlookoEndpointHandler(
            withBolusAndGlucose: true, v2BolusInsulin: amount,
            v3BolusAmounts: $"\"deliveredUnits\":{amount},\"programmedUnits\":6.5",
            withEveryBolusSeries: withEveryBolusSeries, hoursIntoWindow: hoursIntoWindow);
        var service = new RecordingGlookoConnectorService(
            new HttpClient(new EditedAnswers(handler, edit ?? (body => body))), new StaticGlookoTokenProvider(_clock),
            rejected: null, _store, clock: _clock, logger: _log);
        return service.SyncDataAsync(
            new SyncRequest
            {
                DataTypes = [.. types ?? [SyncDataType.Boluses, SyncDataType.CarbIntake]],
                From = from ?? Now.AddDays(-3),
                To = to,
            },
            GlookoSyncHarness.Config(useV3Api), CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_bolus_that_changes_again_and_back_keeps_one_row_of_insulin_and_one_of_carbs(bool useV3Api)
    {
        await SyncAsync(useV3Api, 6);
        var carbs = StoredCarbs;

        foreach (var units in new[] { 1.5, 2.25, 6 })
        {
            (await SyncAsync(useV3Api, units)).Success.Should().BeTrue();

            StoredDoses.Should().Equal(units);
            StoredCarbs.Should().Be(carbs);
        }
    }

    /// <summary>
    /// The row keeps the legacy id of 6, so without <see cref="GlookoChangedDoses.DropTakenLegacyIds"/> the store would
    /// take the 6 of the last answer for that row and store it nowhere.
    /// </summary>
    [Theory]
    [InlineData(false, "\"normalBoluses\":[")]
    [InlineData(true, "\"deliveredBolus\":[")]
    public async Task A_change_back_in_an_answer_that_proves_nothing_is_stored_beside_the_changed_row(bool useV3Api, string series)
    {
        await SyncAsync(useV3Api, 6);
        await SyncAsync(useV3Api, 1.5);
        StoredDoses.Should().Equal(1.5);

        await SyncAsync(useV3Api, 6, edit: body => body.Replace(series, series + "null,"));

        StoredDoses.Should().BeEquivalentTo(new[] { 1.5, 6 });
    }

    /// <summary>A copy of the bolus that came back through Nightscout holds its legacy id under another sync key.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_dose_that_another_source_holds_under_its_legacy_id_is_not_stored_beside_it(bool useV3Api)
    {
        await SyncAsync(useV3Api, 6);
        foreach (var record in _store.Stored.Values.Where(record => record is Bolus or CarbIntake).Cast<ISyncIdentified>())
        {
            ((IV4Record)record).DataSource = DataSources.NightscoutConnector;
            record.SyncIdentifier = $"echo-{record.SyncIdentifier}";
        }
        var carbs = StoredCarbs;

        await SyncAsync(useV3Api, 6);

        StoredDoses.Should().Equal(6);
        StoredCarbs.Should().Be(carbs);
    }

    /// <summary>Null is a delivered amount that Glooko does not send, and 0 is a dose of nothing. Neither is stored as a dose.</summary>
    [Theory]
    [InlineData(false, null, 2d, 2d)]
    [InlineData(true, null, 2d, 2d)]
    [InlineData(false, 0d, 2d, 2d)]
    [InlineData(true, 0d, 2d, 2d)]
    [InlineData(false, 0d, 3d, 3d)]
    [InlineData(true, 0d, 3d, 3d)]
    [InlineData(false, null, 3d, 3d)]
    [InlineData(true, null, 3d, 3d)]
    public async Task An_amount_that_was_gone_for_a_time_leaves_one_row_of_insulin_and_one_of_carbs(
        bool useV3Api, double? between, double last, double stored)
    {
        await SyncAsync(useV3Api, 2);
        var carbs = StoredCarbs;

        await SyncAsync(useV3Api, between);
        StoredDoses.Should().Equal(between is 0d ? [] : [2d]);
        StoredCarbs.Should().Be(carbs);

        await SyncAsync(useV3Api, last);
        StoredDoses.Should().Equal(stored);
        StoredCarbs.Should().Be(carbs);
    }

    /// <summary>
    /// A clear 0 takes the dose out of the totals. A missing amount, a second bolus at that time, also one with no amount,
    /// an amount that a person set, an answer that proves nothing and a run that does not sync boluses take nothing out.
    /// </summary>
    [Theory]
    [InlineData(false, "clear", false)]
    [InlineData(true, "clear", false)]
    [InlineData(false, "missing", true)]
    [InlineData(true, "missing", true)]
    [InlineData(false, "beside another", true)]
    [InlineData(true, "beside another", true)]
    [InlineData(false, "before a missing one", true)]
    [InlineData(true, "before a missing one", true)]
    [InlineData(false, "after a missing one", true)]
    [InlineData(true, "after a missing one", true)]
    [InlineData(false, "set by a person", true)]
    [InlineData(true, "set by a person", true)]
    [InlineData(false, "unproven", true)]
    [InlineData(true, "unproven", true)]
    [InlineData(false, "carbs only", true)]
    [InlineData(true, "carbs only", true)]
    public async Task A_dose_that_is_0_now_is_removed_only_when_no_other_bolus_can_be_meant(bool useV3Api, string answer, bool stays)
    {
        await SyncAsync(useV3Api, 4);
        var carbs = StoredCarbs;
        var series = useV3Api ? "\"deliveredBolus\":[" : "\"normalBoluses\":[";
        if (answer == "set by a person")
            _store.Stored.Values.OfType<Bolus>().Single().EditedFields = [nameof(Bolus.Insulin)];

        var result = await SyncAsync(
            useV3Api, answer == "missing" ? null : 0,
            types: answer == "carbs only" ? [SyncDataType.CarbIntake] : null,
            edit: body => answer switch
            {
                "unproven" => body.Replace(series, series + "null,"),
                "beside another" => WithASecondBolus(body, series, 1, moreCarbs: 1),
                "before a missing one" => WithASecondBolus(body, series, null),
                "after a missing one" => WithASecondBolus(body, series, null, first: true),
                _ => body,
            });

        result.Success.Should().BeTrue();
        StoredDoses.Contains(4).Should().Be(stays);
        StoredCarbs.Should().Be(answer is "beside another" or "unproven" ? carbs + 1 : carbs);
        _log.Messages.Count(message => message.Contains("delivered nothing")).Should().Be(stays ? 0 : 1);

        await SyncAsync(useV3Api, 4);
        StoredDoses.Count(units => units == 4).Should().Be(1);
    }

    /// <summary>The answer with a second bolus at the time of its one bolus. It has no amount in any field when <paramref name="units"/> is null.</summary>
    private static string WithASecondBolus(string body, string series, double? units, double moreCarbs = 0, bool first = false)
    {
        var start = body.IndexOf(series, StringComparison.Ordinal);
        if (start < 0)
            return body;
        start += series.Length;
        var end = start;
        for (var depth = 0; end == start || depth > 0; end++)
            depth += body[end] switch { '{' => 1, '}' => -1, _ => 0 };
        var bolus = System.Text.Json.Nodes.JsonNode.Parse(body[start..end])!.AsObject();
        var amounts = bolus["data"]?.AsObject() ?? bolus;
        foreach (var name in new[] { "deliveredUnits", "insulinDelivered" }.Where(amounts.ContainsKey))
            amounts[name] = units;
        if (units is null)
        {
            amounts.Remove("programmedUnits");
            bolus.Remove("y");
        }

        amounts["carbsInput"] = amounts["carbsInput"]!.GetValue<double>() + moreCarbs;
        return first ? body.Insert(start, bolus.ToJsonString() + ",") : body.Insert(end, "," + bolus.ToJsonString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_store_that_does_not_remove_a_dose_of_0_fails_the_sync_and_the_next_one_removes_it(bool useV3Api)
    {
        await SyncAsync(useV3Api, 4);
        _store.FailBolusReplacements = true;

        (await SyncAsync(useV3Api, 0)).Success.Should().BeFalse();
        StoredDoses.Should().Equal(4);

        _store.FailBolusReplacements = false;
        (await SyncAsync(useV3Api, 0)).Success.Should().BeTrue();
        StoredDoses.Should().BeEmpty();
    }

    /// <summary>
    /// The first answer after the change proves which carbs changed. The next one is published too and proves nothing:
    /// on V2 the window starts two days later, so the same bolus lies in its first hours, and on V3 a bolus is null.
    /// </summary>
    [Theory]
    [InlineData(false, null, false)]
    [InlineData(false, 0d, false)]
    [InlineData(false, 3d, true)]
    [InlineData(true, null, false)]
    [InlineData(true, 0d, false)]
    [InlineData(true, 3d, true)]
    public async Task Carbs_whose_bolus_row_did_not_change_are_not_stored_again_by_an_answer_that_proves_nothing(
        bool useV3Api, double? units, bool carbsOnly)
    {
        SyncDataType[]? types = carbsOnly ? [SyncDataType.CarbIntake] : null;
        await SyncAsync(useV3Api, 2);
        var carbs = StoredCarbs;
        await SyncAsync(useV3Api, units, types: types);

        if (useV3Api)
            await SyncAsync(useV3Api, units, types: types,
                edit: body => body.Replace("\"deliveredBolus\":[", "\"deliveredBolus\":[null,"));
        else
            await SyncAsync(useV3Api, units, types: types, hoursIntoWindow: 0, from: Now.AddDays(-1));

        StoredDoses.Should().Equal(units is 0d ? [] : [2d]);
        StoredCarbs.Should().Be(carbs);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(3d)]
    public async Task A_bolus_that_one_answer_holds_twice_leaves_one_row_of_carbs(double? units)
    {
        const string Series = "{\"normalBoluses\":[";
        await SyncAsync(useV3Api: false, 2);
        var carbs = StoredCarbs;

        await SyncAsync(useV3Api: false, units, edit: body =>
            body.StartsWith(Series, StringComparison.Ordinal)
                ? $"{Series}{body[Series.Length..^2]},{body[Series.Length..]}"
                : body);

        StoredDoses.Should().Equal(units ?? 2);
        StoredCarbs.Should().Be(carbs);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task Two_changes_while_boluses_are_not_synced_leave_one_row_of_carbs(bool useV3Api, bool withStoredBolus)
    {
        await SyncAsync(useV3Api, 6, types: withStoredBolus ? null : [SyncDataType.CarbIntake]);
        var carbs = StoredCarbs;

        foreach (var units in new[] { 1.5, 2.25 })
        {
            await SyncAsync(useV3Api, units, types: [SyncDataType.CarbIntake]);
            StoredCarbs.Should().Be(carbs);
        }

        await SyncAsync(useV3Api, 3);

        StoredDoses.Should().Equal(3);
        StoredCarbs.Should().Be(carbs);
    }

    /// <summary>
    /// The group of a record follows from the amount. A row keeps its group while its type is not synced, so the other half
    /// stays in it, also when a later answer proves nothing. A run that syncs both puts both in the new one.
    /// </summary>
    [Theory]
    [InlineData(false, SyncDataType.CarbIntake)]
    [InlineData(true, SyncDataType.CarbIntake)]
    [InlineData(false, SyncDataType.Boluses)]
    [InlineData(true, SyncDataType.Boluses)]
    public async Task A_half_of_a_meal_stays_in_the_group_of_the_half_that_the_run_does_not_write(bool useV3Api, SyncDataType synced)
    {
        await SyncAsync(useV3Api, 6);
        GroupsOf<Bolus>().Should().NotContainNulls().And.Equal(GroupsOf<CarbIntake>());

        await SyncAsync(useV3Api, 1.5, types: [synced]);
        Offered().Should().Equal((Guid?)null);
        await SyncAsync(useV3Api, 1.5, types: [synced], edit: body =>
            body.Replace("\"deliveredBolus\":[", "\"deliveredBolus\":[null,").Replace("\"normalBoluses\":[", "\"normalBoluses\":[null,"));
        Offered().Should().Equal((Guid?)null);

        await SyncAsync(useV3Api, 1.5);
        GroupsOf<Bolus>().Should().NotContainNulls().And.Equal(GroupsOf<CarbIntake>());

        // The stand-in stores a record as it was offered.
        List<Guid?> Offered() => synced == SyncDataType.Boluses ? GroupsOf<Bolus>() : GroupsOf<CarbIntake>();
        List<Guid?> GroupsOf<T>() where T : IV4Record =>
        [
            .. _store.Stored.Values.OfType<T>()
                .Where(row => row is not CarbIntake intake || GlookoV4TreatmentMapper.IsOfBolus(intake))
                .Select(row => row.CorrelationId),
        ];
    }

    /// <summary>
    /// East of UTC Glooko can leave out a bolus of the first hours, so an absent bolus there is not proof that it
    /// changed. The newest boluses are the ones most often read again, so the end of the window counts.
    /// </summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(13, false)]
    [InlineData(15, true)]
    [InlineData(90, true)]
    public async Task A_v2_bolus_near_the_start_of_the_window_keeps_both_rows_and_one_near_the_end_does_not(
        int hoursIntoWindow, bool replaced)
    {
        foreach (var units in new[] { 2d, 3d })
            await SyncAsync(useV3Api: false, units, hoursIntoWindow: hoursIntoWindow, to: Now.AddDays(-1));

        StoredDoses.Should().BeEquivalentTo(replaced ? new[] { 3d } : new[] { 2d, 3d });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task One_log_line_counts_the_changed_rows_and_holds_no_dose(bool useV3Api)
    {
        await SyncAsync(useV3Api, 6.125);
        await SyncAsync(useV3Api, 6.125);
        ChangeLines.Should().BeEmpty();

        await SyncAsync(useV3Api, 1.375);

        ChangeLines.Should().ContainSingle().Which.Should()
            .EndWith("Rows changed in place: 1 boluses and 1 carb intakes")
            .And.NotContain("6.125").And.NotContain("1.375");
        _log.Entries.Should().Contain(entry => entry.Level == LogLevel.Information && entry.Message == ChangeLines.Single());
    }

    [Fact]
    public async Task An_answer_without_one_of_the_bolus_series_keeps_both_rows()
    {
        await SyncAsync(useV3Api: true, 6, withEveryBolusSeries: false);

        (await SyncAsync(useV3Api: true, 1.5, withEveryBolusSeries: false)).Success.Should().BeTrue();

        StoredDoses.Should().BeEquivalentTo(new[] { 6, 1.5 });
        ChangeLines.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, "\"normalBoluses\":[", "\"normalBoluses\":[null,")]
    [InlineData(true, "\"deliveredBolus\":[", "\"deliveredBolus\":[null,")]
    [InlineData(false, "{\"normalBoluses\":", "{\"lastPage\":false,\"normalBoluses\":")]
    public async Task An_answer_with_an_unreadable_bolus_or_with_more_pages_keeps_both_rows(
        bool useV3Api, string sent, string instead)
    {
        await SyncAsync(useV3Api, 6);
        var edited = 0;

        await SyncAsync(useV3Api, 1.5, edit: body =>
        {
            if (body.Contains(sent))
                Interlocked.Increment(ref edited);
            return body.Replace(sent, instead);
        });

        edited.Should().BePositive();
        StoredDoses.Should().BeEquivalentTo(new[] { 6, 1.5 });
        ChangeLines.Should().BeEmpty();
    }

    /// <summary>Storing the changed bolus beside the one it replaces would count its insulin twice.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_store_that_does_not_take_the_change_gets_no_second_row_and_the_next_sync_makes_it(bool useV3Api)
    {
        await SyncAsync(useV3Api, 6);
        _store.FailReplacements = true;

        (await SyncAsync(useV3Api, 1.5)).Success.Should().BeFalse();

        StoredDoses.Should().Equal(6);

        _store.FailReplacements = false;
        (await SyncAsync(useV3Api, 1.5)).Success.Should().BeTrue();

        StoredDoses.Should().Equal(1.5);
    }

    /// <summary>The carbs have the new id by then, and the bolus row still has the old one.</summary>
    [Theory]
    [InlineData(false, 1.5)]
    [InlineData(true, 1.5)]
    [InlineData(false, 2.25)]
    [InlineData(true, 2.25)]
    [InlineData(false, 6d)]
    [InlineData(true, 6d)]
    public async Task A_store_that_fails_between_the_carbs_and_the_bolus_ends_with_one_row_of_each(bool useV3Api, double next)
    {
        await SyncAsync(useV3Api, 6);
        var carbs = StoredCarbs;
        _store.FailBolusReplacements = true;

        (await SyncAsync(useV3Api, 1.5)).Success.Should().BeFalse();

        StoredDoses.Should().Equal(6);
        StoredCarbs.Should().Be(carbs);

        _store.FailBolusReplacements = false;
        (await SyncAsync(useV3Api, next)).Success.Should().BeTrue();

        StoredDoses.Should().Equal(next);
        StoredCarbs.Should().Be(carbs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_sync_of_carbs_alone_changes_no_bolus_and_stores_the_carbs_once(bool useV3Api)
    {
        await SyncAsync(useV3Api, 6);
        var carbs = StoredCarbs;

        await SyncAsync(useV3Api, 1.5, types: [SyncDataType.CarbIntake]);

        StoredDoses.Should().Equal(6);
        StoredCarbs.Should().Be(carbs);

        await SyncAsync(useV3Api, 1.5);

        StoredDoses.Should().Equal(1.5);
        StoredCarbs.Should().Be(carbs);
    }

    /// <summary>A cursor read holds only what changed since the last one, so it cannot say which bolus is gone.</summary>
    [Fact]
    public async Task A_cursor_sync_keeps_both_rows()
    {
        foreach (var (units, updated) in new[] { ("6", "2026-07-19T00:00:00.000Z"), ("1.5", "2026-07-20T00:00:00.000Z") })
        {
            var handler = new FakeHttpHandler(request => FakeHttpHandler.Json(
                request.RequestUri!.AbsolutePath == GlookoConstants.NormalBolusesPath
                    ? $$"""
                      {"normalBoluses":[{"pumpTimestamp":"2026-07-18T12:00:00.000Z","timestamp":"2026-07-18T12:00:00.000Z",
                      "insulinDelivered":{{units}}}],"lastPage":true,"lastUpdatedAt":"{{updated}}","lastGuid":"n-1"}
                      """
                    : """{"lastPage":true}"""));
            var service = new RecordingGlookoConnectorService(
                new HttpClient(handler), new StaticGlookoTokenProvider(_clock), rejected: null, _store, clock: _clock,
                logger: _log);
            var config = GlookoSyncHarness.Config(useV3Api: false);
            config.UseSsv2Sync = true;

            await service.SyncDataAsync(
                new SyncRequest { DataTypes = [SyncDataType.Boluses] }, config, CancellationToken.None);
        }

        StoredDoses.Should().BeEquivalentTo(new[] { 6, 1.5 });
        ChangeLines.Should().BeEmpty();
    }

    /// <summary>Glooko's answers with <paramref name="edit"/> applied to the body of each.</summary>
    private sealed class EditedAnswers(HttpMessageHandler inner, Func<string, string> edit) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return FakeHttpHandler.Json(edit(body), response.StatusCode);
        }
    }
}
