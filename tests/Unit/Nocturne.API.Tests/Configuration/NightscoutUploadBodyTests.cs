using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Configuration;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Configuration;

/// <summary>
/// A v1 upload leaves out the one value its field cannot hold and keeps the rest of the document. v3 reads the same
/// models with <see cref="NightscoutJsonBody"/>, which refuses such a document.
/// </summary>
[Trait("Category", "Unit")]
public class NightscoutUploadBodyTests
{
    private const long At = 1_798_027_440_000;
    private const string AtText = "2026-12-23T12:04:00.000Z";

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static T Read<T>(string json) where T : class => NightscoutUploadBody.ReadObject<T>(Json(json))!;

    [Theory]
    [InlineData("\"abc\"", null)]
    [InlineData("\"\"", null)]
    [InlineData("{\"a\":[1,{}]}", null)]
    [InlineData("[1]", null)]
    [InlineData("true", null)]
    [InlineData("1e999", null)]
    [InlineData("null", null)]
    [InlineData("\"2.5\"", 2.5)]
    [InlineData("2.5", 2.5)]
    public void A_dose_that_is_no_number_is_left_out_and_the_fields_beside_it_are_read(string insulin, double? read)
    {
        var treatment = Read<Treatment>($$"""{"eventType":"Meal Bolus","insulin":{{insulin}},"carbs":30,"notes":"n","custom":1}""");

        treatment.Insulin.Should().Be(read);
        treatment.Carbs.Should().Be(30);
        treatment.Notes.Should().Be("n");
        treatment.AdditionalProperties.Should().ContainKey("custom");
    }

    [Fact]
    public void A_value_of_another_shape_is_left_out_at_any_depth()
    {
        var status = Read<DeviceStatus>("""
            {"device":"d","mmtune":"x","uploader":{"battery":50,"temperature":"warm"},
             "pump":{"reservoir":"low","clock":5,"battery":{"percent":60.4,"voltage":"x"},"status":"normal"},
             "loop":{"iob":{"iob":1.5,"timestamp":[]},"predicted":{"startDate":"s","values":[100,"x",120]}},
             "openaps":{"iob":[7],"suggested":{"bg":120,"carbsReqWithin":"soon"}}}
            """);

        status.Device.Should().Be("d");
        status.MmTune.Should().BeNull();
        status.Uploader!.Battery.Should().Be(50);
        status.Uploader.Temperature.Should().BeNull();
        status.Pump!.Reservoir.Should().BeNull();
        status.Pump.Battery!.Percent.Should().Be(60);
        status.Pump.Status.Should().BeNull();
        status.Loop!.Iob!.Iob.Should().Be(1.5);
        status.Loop.Predicted!.StartDate.Should().Be("s");
        status.Loop.Predicted.Values.Should().BeNull("a forecast with a made-up number in it is worse than none");
        status.OpenAps!.Iob.Should().BeNull();
        status.OpenAps.Suggested!.Bg.Should().Be(120);
    }

    [Fact]
    public void A_field_that_is_never_null_keeps_the_value_of_a_document_without_it()
    {
        var food = Read<Food>("""{"name":{},"category":null,"position":"","carbs":"","gi":null,"hidden":"true"}""");

        food.Name.Should().BeEmpty();
        food.Category.Should().BeEmpty();
        food.Position.Should().Be(99999);
        food.Carbs.Should().Be(0);
        food.Gi.Should().Be(2);
        food.Hidden.Should().BeTrue();
    }

    [Theory]
    [InlineData("carbs", "\"45g\"")]
    [InlineData("carbs", "1e999")]
    [InlineData("position", "\"last\"")]
    [InlineData("foods", "[{\"carbs\":\"abc\"}]")]
    public void A_food_is_refused_for_a_number_that_cannot_be_read(string field, string sent) =>
        FluentActions.Invoking(() => Read<Food>($$"""{"name":"Bread","{{field}}":{{sent}}}""")).Should().Throw<JsonException>();

    [Fact]
    public void A_food_takes_whole_numbers_in_any_form()
    {
        var food = Read<Food>("""{"gi":3.0,"position":"1.0","isValid":"true"}""");

        food.Gi.Should().Be(3);
        food.Position.Should().Be(1);
        food.IsValid.Should().BeNull();
    }

    [Theory]
    [InlineData("insulin", "\"5,5\"", UnreadDoses.Insulin)]
    [InlineData("Insulin", "\"abc\"", UnreadDoses.Insulin)]
    [InlineData("carbs", "\"abc\"", UnreadDoses.Carbs)]
    [InlineData("carbs", "\"\"", UnreadDoses.None)]
    public void A_dose_that_cannot_be_read_is_marked(string field, string sent, UnreadDoses unread) =>
        Read<Treatment>($$"""{"eventType":"Note","{{field}}":{{sent}}}""").UnreadDoses.Should().Be(unread);

    [Theory]
    [InlineData("date")]
    [InlineData("mills")]
    public void A_time_as_text_in_a_number_field_dates_the_record(string field)
    {
        var body = $$"""{"{{field}}":"{{AtText}}"}""";

        Read<Treatment>(body).Mills.Should().Be(At);
        Read<Entry>(body).Mills.Should().Be(At);
    }

    [Fact]
    public void A_number_as_date_string_dates_the_entry() =>
        Read<Entry>($$"""{"dateString":{{At}}}""").Mills.Should().Be(At);

    [Fact]
    public void A_duration_that_is_not_there_is_not_read_as_a_sent_zero()
    {
        var treatment = Read<Treatment>("""{"eventType":"Temp Basal","duration":null,"rate":"abc"}""");

        treatment.HasSetDuration.Should().BeFalse();
        treatment.DurationIsSent.Should().BeFalse();
        treatment.RateIsUnread.Should().BeTrue();
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("\"false\"", null)]
    [InlineData("0", null)]
    public void Only_the_boolean_false_deletes(string sent, bool? read) =>
        Read<Treatment>($$"""{"eventType":"Note","isValid":{{sent}}}""").IsValid.Should().Be(read);

    [Theory]
    [InlineData("1798027440000", AtText)]
    [InlineData("1798027440000.7", AtText)]
    [InlineData("1798027440", "1970-01-21T19:27:07.440Z")]
    [InlineData("0", null)]
    [InlineData("\"2026-12-23T14:04:00+02:00\"", "2026-12-23T14:04:00+02:00")]
    [InlineData("1e300", "1E+300")]
    public void A_number_as_created_at_is_milliseconds_whatever_its_size(string sent, string? read)
    {
        var body = $$"""{"created_at":{{sent}}}""";

        Read<Treatment>(body).Created_at.Should().Be(read);
        Read<DeviceStatus>(body).CreatedAt.Should().Be(read);
        Read<Activity>(body).CreatedAt.Should().Be(read);
        Read<Entry>(body).CreatedAt.Should().Be(read);
        Read<Profile>(body).CreatedAt.Should().Be(read);
    }

    [Theory]
    [InlineData("253402300799999", 253402300799999)]
    [InlineData("253402300800000", 253402300800000)]
    [InlineData("\"253402300800000\"", 253402300800000)]
    [InlineData("-62135596800001", -62135596800001)]
    [InlineData("9223372036854775807", 9223372036854775807)]
    public void A_number_no_date_holds_is_kept_so_that_its_record_is_refused_and_not_dated_now(string sent, long read)
    {
        foreach (var field in new[] { "date", "mills" })
        {
            var body = $$"""{"{{field}}":{{sent}},"sgv":120,"insulin":1.5}""";

            Read<Treatment>(body).Mills.Should().Be(read);
            Read<Entry>(body).Mills.Should().Be(read);
        }

        Read<Activity>($$"""{"mills":{{sent}},"heartrate":70}""").Mills.Should().Be(read);
        Read<DeviceStatus>($$"""{"mills":{{sent}}}""").Mills.Should().Be(read);
    }

    [Fact]
    public void A_number_as_event_time_dates_the_treatment() =>
        Read<Treatment>($$"""{"eventTime":{{At}}}""").Mills.Should().Be(At);

    [Fact]
    public void V3_refuses_a_number_as_created_at_which_it_would_have_to_read_as_seconds() =>
        FluentActions.Invoking(() => NightscoutJsonBody.ReadObject<Treatment>(Json("""{"created_at":1798027440}""")))
            .Should().Throw<JsonException>();

    [Theory]
    [InlineData("1798027440000", At)]
    [InlineData("\"1798027440000\"", At)]
    [InlineData("\"2026-12-23T12:04:00.000Z\"", At)]
    [InlineData("\"later\"", null)]
    public void An_activity_timestamp_is_read_as_a_number_or_as_a_time(string sent, long? read) =>
        Read<Activity>($$"""{"timestamp":{{sent}},"heartrate":70}""").Timestamp.Should().Be(read);

    [Fact]
    public void A_profile_reads_a_number_as_its_start_and_is_refused_for_a_setting_that_cannot_be_read()
    {
        Read<Profile>($$"""{"startDate":{{At}}}""").StartDate.Should().Be(AtText);
        FluentActions.Invoking(() => Read<Profile>("""{"store":{"Default":{"basal":"abc"}}}""")).Should().Throw<JsonException>();
    }

    [Fact]
    public void A_nul_in_a_text_is_replaced() =>
        Read<Entry>("""{"device":"xDrip\u0000","sgv":120}""").Device.Should().Be("xDrip\uFFFD");

    [Fact]
    public void A_text_with_half_a_surrogate_pair_is_repaired_and_not_lost()
    {
        var read = NightscoutUploadBody.ReadObjects<Treatment>(Json("""[{"notes":"a\ud83cb","boluscalc":{"notes":"\ud83c"}},{"notes":"\ud83c\udf4e"}]"""))!;

        read[0].Notes.Should().Be("a\uFFFDb");
        ((JsonElement)read[0].BolusCalc!["notes"]).GetString().Should().Be("\uFFFD");
        read[1].Notes.Should().Be("\U0001F34E");
    }
}
