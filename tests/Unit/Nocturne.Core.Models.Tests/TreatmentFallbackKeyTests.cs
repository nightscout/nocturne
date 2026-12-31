using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary>Nightscout v15.0.9's <c>treatment-fallback-key.js</c>, one test per case of its rule.</summary>
[Trait("Category", "Unit")]
public class TreatmentFallbackKeyTests
{
    private const long At = 1_780_000_000_000;

    private static Treatment Make(
        string eventType = "Meal Bolus", long mills = At, double? carbs = null, double? insulin = null,
        string? clientIdField = null, string? clientId = null)
    {
        var treatment = new Treatment { Mills = mills, EventType = eventType, Carbs = carbs, Insulin = insulin };
        if (clientIdField == "syncIdentifier")
            treatment.SyncIdentifier = clientId;
        else if (clientIdField is not null)
            treatment.AdditionalProperties = new() { [clientIdField] = clientId! };
        return treatment;
    }

    [Theory]
    [InlineData("syncIdentifier")]
    [InlineData("id")]
    [InlineData("uuid")]
    [InlineData("NSCLIENT_ID")]
    public void A_write_matches_a_record_that_holds_the_client_id_it_names(string field)
    {
        TreatmentFallbackKey.Matches(Make(clientIdField: field, clientId: "a"), Make(clientIdField: field, clientId: "a"), withAmounts: true)
            .Should().BeTrue();
    }

    [Theory]
    [InlineData("syncIdentifier")]
    [InlineData("id")]
    [InlineData("uuid")]
    [InlineData("NSCLIENT_ID")]
    public void A_write_does_not_match_a_record_that_holds_another_client_id(string field)
    {
        TreatmentFallbackKey.Matches(Make(clientIdField: field, clientId: "a"), Make(clientIdField: field, clientId: "b"), withAmounts: false)
            .Should().BeFalse();
    }

    [Theory]
    [InlineData("syncIdentifier")]
    [InlineData("id")]
    [InlineData("uuid")]
    [InlineData("NSCLIENT_ID")]
    public void A_write_that_names_a_client_id_does_not_match_a_record_that_names_none(string field)
    {
        TreatmentFallbackKey.Matches(Make(clientIdField: field, clientId: "a"), Make(), withAmounts: false)
            .Should().BeFalse();
    }

    [Theory]
    [InlineData("syncIdentifier")]
    [InlineData("id")]
    [InlineData("uuid")]
    [InlineData("NSCLIENT_ID")]
    public void A_write_that_names_no_client_id_does_not_match_a_record_that_names_one(string field)
    {
        TreatmentFallbackKey.Matches(Make(), Make(clientIdField: field, clientId: "a"), withAmounts: false)
            .Should().BeFalse();
    }

    [Fact]
    public void A_write_must_hold_each_client_id_it_names()
    {
        var write = Make(clientIdField: "id", clientId: "a");
        write.SyncIdentifier = "s";
        var stored = Make(clientIdField: "id", clientId: "a");

        TreatmentFallbackKey.Matches(write, stored, withAmounts: false).Should().BeFalse();

        stored.SyncIdentifier = "s";
        TreatmentFallbackKey.Matches(write, stored, withAmounts: false).Should().BeTrue();
    }

    [Fact]
    public void A_record_may_hold_client_ids_the_write_does_not_name()
    {
        var stored = Make(clientIdField: "id", clientId: "a");
        stored.SyncIdentifier = "s";

        TreatmentFallbackKey.Matches(Make(clientIdField: "id", clientId: "a"), stored, withAmounts: false)
            .Should().BeTrue();
    }

    [Fact]
    public void An_empty_client_id_counts_as_none()
    {
        TreatmentFallbackKey.Matches(Make(clientIdField: "id", clientId: ""), Make(), withAmounts: false)
            .Should().BeTrue();
    }

    [Theory]
    [InlineData("Carb Correction", At, false)]
    [InlineData("Meal Bolus", At + 1, false)]
    [InlineData("Meal Bolus", At, true)]
    public void The_event_type_and_time_must_be_the_same(string eventType, long mills, bool matches)
    {
        TreatmentFallbackKey.Matches(Make(eventType: eventType, mills: mills), Make(), withAmounts: false)
            .Should().Be(matches);
    }

    [Theory]
    [InlineData(20.0, 1.5, 20.0, 1.5, true)]
    [InlineData(25.0, 1.5, 20.0, 1.5, false)]
    [InlineData(20.0, 2.0, 20.0, 1.5, false)]
    [InlineData(20.0, null, 20.0, 0.0, true)]
    [InlineData(0.0, null, null, null, true)]
    [InlineData(20.0, 1.5, 20.0, null, false)]
    [InlineData(null, null, 20.0, null, false)]
    public void With_amounts_a_write_with_no_client_id_needs_the_same_carbs_and_insulin_and_a_zero_counts_as_none(
        double? carbs, double? insulin, double? storedCarbs, double? storedInsulin, bool matches)
    {
        TreatmentFallbackKey.Matches(
                Make(carbs: carbs, insulin: insulin), Make(carbs: storedCarbs, insulin: storedInsulin), withAmounts: true)
            .Should().Be(matches);
    }

    [Fact]
    public void Without_amounts_a_write_with_no_client_id_matches_whatever_the_amounts()
    {
        TreatmentFallbackKey.Matches(Make(carbs: 35, insulin: 4), Make(carbs: 20, insulin: 2), withAmounts: false)
            .Should().BeTrue();
    }

    [Fact]
    public void A_write_that_names_a_client_id_ignores_amounts_even_with_amounts()
    {
        TreatmentFallbackKey.Matches(
                Make(carbs: 35, clientIdField: "id", clientId: "a"), Make(carbs: 20, clientIdField: "id", clientId: "a"),
                withAmounts: true)
            .Should().BeTrue();
    }

    [Theory]
    [InlineData(null, 2.0, null, 2.0, 0)]
    [InlineData(10.0, 2.0, 10.0, 2.0, 0)]
    [InlineData(0.0, 2.0, null, 2.0, 0)]
    [InlineData(null, 2.0, 10.0, 2.0, 1)]
    [InlineData(10.0, 2.0, null, 2.0, 2)]
    [InlineData(10.0, null, 10.0, 2.0, 2)]
    [InlineData(null, 2.0, null, 1.0, 2)]
    public void The_dose_sent_is_nearest_to_the_stored_one_with_its_amounts(
        double? carbs, double? insulin, double? storedCarbs, double? storedInsulin, int distance)
    {
        TreatmentFallbackKey.DoseDistance(
                Make(carbs: carbs, insulin: insulin), Make(carbs: storedCarbs, insulin: storedInsulin))
            .Should().Be(distance);
    }
}
