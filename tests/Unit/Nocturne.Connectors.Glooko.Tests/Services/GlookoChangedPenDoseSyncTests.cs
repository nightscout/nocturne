using System.Globalization;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>
/// A pen dose that a person corrects in Glooko is one dose in V3 mode, as a pump bolus is, and two real doses stay two. Each
/// answer draws the same doses as boluses and as basals.
/// </summary>
[Trait("Category", "Unit")]
public class GlookoChangedPenDoseSyncTests
{
    private static readonly DateTime Now = new(2026, 7, 20, 10, 0, 0, DateTimeKind.Utc);

    private readonly StoringConnectorPublisher _store = new();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(Now));

    /// <summary>A dose as Glooko draws it, some seconds after the first one, or a record that cannot be read.</summary>
    private sealed record Drawn(double? Units, int Seconds = 0, string Insulin = "Admelog", bool Unreadable = false);

    private async Task<SyncResult> SyncAsync(
        IReadOnlyList<Drawn> doses, bool withEveryBolusSeries = true, bool withBolus = false, SyncDataType[]? types = null)
    {
        var handler = new GlookoEndpointHandler(
            v3PenAmounts: "\"y\":1", withBolusAndGlucose: withBolus, withEveryBolusSeries: withEveryBolusSeries, hoursIntoWindow: 48);
        var service = new RecordingGlookoConnectorService(
            new HttpClient(new Redrawn(handler, doses)), new StaticGlookoTokenProvider(_clock), rejected: null, _store, clock: _clock);
        return await service.SyncDataAsync(
            new SyncRequest { DataTypes = [.. types ?? [SyncDataType.Boluses, SyncDataType.BasalInjections]], From = Now.AddDays(-3) },
            GlookoSyncHarness.Config(useV3Api: true), CancellationToken.None);
    }

    private Task<SyncResult> SyncAsync(params double[] units) => SyncAsync([.. units.Select(dose => new Drawn(dose))]);

    private IEnumerable<Bolus> Boluses => _store.Stored.Values.OfType<Bolus>();

    private IEnumerable<BasalInjection> Basals => _store.Stored.Values.OfType<BasalInjection>();

    private void ShouldHold(params double[] units)
    {
        Boluses.Select(dose => dose.Insulin).Should().BeEquivalentTo(units);
        Basals.Select(dose => dose.Units).Should().BeEquivalentTo(units);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_corrected_dose_keeps_one_row_however_often_it_changes(bool withEveryBolusSeries)
    {
        foreach (var units in new[] { 10, 8, 8, 12.5, 10 })
        {
            (await SyncAsync([new Drawn(units)], withEveryBolusSeries)).Success.Should().BeTrue();

            ShouldHold(units);
        }
    }

    /// <summary>A row from before pen doses had a sync key is found by its legacy id.</summary>
    [Fact]
    public async Task A_dose_stored_without_a_sync_key_stays_one_row_sent_again_and_corrected()
    {
        await SyncAsync(10);
        WithoutSyncKeys();

        await SyncAsync(10);
        ShouldHold(10);

        WithoutSyncKeys();
        await SyncAsync(8);
        ShouldHold(8);

        await SyncAsync(8);
        ShouldHold(8);

        void WithoutSyncKeys()
        {
            foreach (var row in _store.Stored.Values.OfType<ISyncIdentified>())
                row.SyncIdentifier = null;
        }
    }

    [Fact]
    public async Task A_second_dose_at_the_time_of_a_stored_one_is_stored_beside_it()
    {
        await SyncAsync(10);

        await SyncAsync(10, 8);

        ShouldHold(10, 8);
    }

    /// <summary>The corrected row keeps the legacy id of 10, which the second dose of 10 has too.</summary>
    [Fact]
    public async Task A_dose_with_the_first_amount_of_a_corrected_one_is_stored_beside_it()
    {
        await SyncAsync(10);
        await SyncAsync(8);

        await SyncAsync(8, 10);
        ShouldHold(8, 10);

        await SyncAsync(8, 10);
        ShouldHold(8, 10);
    }

    [Fact]
    public async Task One_corrected_dose_of_two_at_one_time_changes_its_own_row()
    {
        await SyncAsync(10, 8);

        await SyncAsync(10, 6);

        ShouldHold(10, 6);
    }

    [Fact]
    public async Task Two_doses_of_one_time_that_both_changed_leave_every_row()
    {
        await SyncAsync(10, 8);

        await SyncAsync(7, 6);

        ShouldHold(10, 8, 7, 6);
    }

    /// <summary>A basal and a mealtime pen used together are two doses of one time.</summary>
    [Theory]
    [InlineData(20)]
    [InlineData(18)]
    public async Task A_corrected_dose_beside_one_of_another_insulin_changes_its_own_row(double other)
    {
        await SyncAsync([new Drawn(20, Insulin: "Tresiba"), new Drawn(10)]);
        var ids = Boluses.ToDictionary(dose => dose.InsulinType!, dose => dose.LegacyId);

        await SyncAsync([new Drawn(other, Insulin: "Tresiba"), new Drawn(8)]);

        ShouldHold(other, 8);
        Boluses.Select(dose => (dose.InsulinType, dose.Insulin, dose.LegacyId))
            .Should().BeEquivalentTo([("Tresiba", other, ids["Tresiba"]), ("Admelog", 8d, ids["Admelog"])]);
    }

    /// <summary>Glooko no longer draws the dose of 10 in any of these, and nothing proves that the one of 8 is it.</summary>
    public static TheoryData<string> NotTheSameDose => ["a second later", "a minute later", "another insulin", "beside one that cannot be read", "beside one with no amount"];

    [Theory]
    [MemberData(nameof(NotTheSameDose))]
    public async Task A_dose_that_can_be_another_one_is_stored_beside_the_first(string how)
    {
        await SyncAsync(10);

        await SyncAsync(how switch
        {
            "a second later" => [new Drawn(8, Seconds: 1)],
            "a minute later" => [new Drawn(8, Seconds: 60)],
            "another insulin" => [new Drawn(8, Insulin: "Tresiba")],
            "beside one that cannot be read" => [new Drawn(8), new Drawn(null, Unreadable: true)],
            _ => [new Drawn(8), new Drawn(null)],
        });

        ShouldHold(10, 8);
    }

    [Theory]
    [InlineData(0d)]
    [InlineData(null)]
    public async Task A_dose_sent_with_no_amount_keeps_the_stored_one(double? units)
    {
        await SyncAsync(10);

        (await SyncAsync([new Drawn(units)])).Success.Should().BeTrue();

        ShouldHold(10);
    }

    /// <summary>The id of the row no longer follows from what it holds, so it can be a row of any dose.</summary>
    [Fact]
    public async Task A_dose_whose_amount_a_person_changed_keeps_it()
    {
        await SyncAsync(10);
        foreach (var dose in Boluses)
            dose.Insulin = 11;
        foreach (var dose in Basals)
            dose.Units = 11;

        await SyncAsync(8);

        ShouldHold(11, 8);
    }

    [Fact]
    public async Task A_pump_bolus_at_the_time_of_a_corrected_dose_keeps_its_row()
    {
        await SyncAsync([new Drawn(10)], withBolus: true);
        var pump = Boluses.Single(dose => dose.Insulin != 10).Insulin;

        await SyncAsync([new Drawn(8)], withBolus: true);

        Boluses.Select(dose => dose.Insulin).Should().BeEquivalentTo([pump, 8]);
    }

    [Fact]
    public async Task A_type_that_is_not_synced_keeps_its_rows()
    {
        await SyncAsync(10);

        await SyncAsync([new Drawn(8)], types: [SyncDataType.Boluses]);

        Boluses.Select(dose => dose.Insulin).Should().Equal(8);
        Basals.Select(dose => dose.Units).Should().Equal(10);
    }

    [Fact]
    public async Task A_store_that_does_not_take_the_change_gets_no_second_row_and_the_next_sync_makes_it()
    {
        await SyncAsync(10);
        _store.FailReplacements = true;

        foreach (var type in new[] { SyncDataType.Boluses, SyncDataType.BasalInjections })
            (await SyncAsync([new Drawn(8)], types: [type])).Success.Should().BeFalse();
        ShouldHold(10);

        _store.FailReplacements = false;
        (await SyncAsync(8)).Success.Should().BeTrue();
        ShouldHold(8);
    }

    /// <summary>V2 reads no pen dose, so a change to it must leave those of V3, and only a pump bolus has a sync key there.</summary>
    [Fact]
    public async Task A_change_to_V2_leaves_the_pen_doses_and_deletes_the_pump_boluses()
    {
        await SyncAsync([new Drawn(10)], withBolus: true);
        var settings = new GlookoConnectorConfiguration();
        settings.GoOnReading(new GlookoReadState(GlookoReadMode.V2));

        var (part, _) = GlookoModeKinds.Change(settings, Now, [], before: null, new HashSet<Type>());

        part.Kinds.Should().NotContainKey(typeof(BasalInjection));
        Boluses.Where(dose => part.Kinds[typeof(Bolus)].Keeps(dose.LegacyId, dose.SyncIdentifier))
            .Select(dose => dose.Insulin).Should().Equal(10);
        Boluses.Should().HaveCount(2);
    }

    /// <summary>Draws <paramref name="doses"/> in both pen series, the first at the time the inner answer has.</summary>
    private sealed class Redrawn(HttpMessageHandler inner, IReadOnlyList<Drawn> doses) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return FakeHttpHandler.Json(
                Regex.Replace(body, @"""(?<name>gkInsulin\w+)"":\[\{""x"":(?<x>\d+)[^\]]*\]", drawn =>
                    $"\"{drawn.Groups["name"].Value}\":[{string.Join(',', doses.Select(dose => Point(dose, long.Parse(drawn.Groups["x"].Value, CultureInfo.InvariantCulture))))}]"),
                response.StatusCode);
        }

        private static string Point(Drawn dose, long x)
        {
            var amount = dose.Units?.ToString(CultureInfo.InvariantCulture) ?? "null";
            return dose.Unreadable ? "null" : $$"""{"x":{{x + dose.Seconds}},"name":"{{dose.Insulin}}","y":{{amount}},"value":{{amount}}}""";
        }
    }
}
