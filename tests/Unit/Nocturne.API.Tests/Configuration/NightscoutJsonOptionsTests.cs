using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FluentAssertions;
using Nocturne.API.Configuration;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Attributes;
using Nocturne.Core.Models.Projections;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Configuration;

/// <summary><see cref="NightscoutJsonOptions"/>.</summary>
public class NightscoutJsonOptionsTests
{
    private static JsonObject Serialize(Treatment treatment) =>
        JsonNode.Parse(JsonSerializer.Serialize(treatment, NightscoutJsonOptions.Create()))!.AsObject();

    [Fact]
    public void An_indefinite_override_without_a_duration_is_served_without_one()
    {
        var served = Serialize(new Treatment { EventType = "Temporary Override", DurationType = "indefinite" });

        served.ContainsKey("duration").Should().BeFalse();
        served["durationType"]!.GetValue<string>().Should().Be("indefinite");
    }

    /// <summary>AAPS reads a zero-duration Temporary Target as a cancel and a zero-duration Profile Switch as permanent.</summary>
    [Theory]
    [InlineData("Temporary Target")]
    [InlineData("Profile Switch")]
    [InlineData("Note")]
    public void A_zero_duration_on_a_treatment_that_is_not_indefinite_is_served(string eventType)
    {
        var served = Serialize(new Treatment { EventType = eventType, Duration = 0 });

        served["duration"]!.GetValue<double>().Should().Be(0);
    }

    [Theory]
    [InlineData(false, false, "false", "false")]
    [InlineData(true, true, "true", "true")]
    [InlineData(false, true, "false", "true")]
    public void Food_flags_are_served_as_strings_and_always_present(
        bool hidden, bool hideAfterUse, string expectedHidden, string expectedHideAfterUse)
    {
        var served = JsonNode.Parse(
            JsonSerializer.Serialize(
                new Food { Name = "Snack", Hidden = hidden, HideAfterUse = hideAfterUse },
                NightscoutJsonOptions.Create()))!.AsObject();

        served["hidden"]!.GetValue<string>().Should().Be(expectedHidden);
        served["hideafteruse"]!.GetValue<string>().Should().Be(expectedHideAfterUse);
    }

    [Fact]
    public void Food_flags_read_back_from_the_strings_they_are_served_as()
    {
        var food = JsonSerializer.Deserialize<Food>("""{"hidden":"true","hideafteruse":"false"}""", NightscoutJsonOptions.Create())!;

        food.Hidden.Should().BeTrue();
        food.HideAfterUse.Should().BeFalse();
    }

    [Fact]
    public void A_finite_duration_on_an_indefinite_override_is_served()
    {
        var served = Serialize(new Treatment
        {
            EventType = "Temporary Override", DurationType = "indefinite", Duration = 25,
        });

        served["duration"]!.GetValue<double>().Should().Be(25);
    }

    private static JsonNode ServedProfile(string loopSettings) =>
        JsonNode.Parse(
            JsonSerializer.Serialize(
                JsonSerializer.Deserialize<Profile>($$"""{"loopSettings":{{loopSettings}}}""")!,
                NightscoutJsonOptions.Create()))!["loopSettings"]!;

    [Theory]
    [InlineData("[100,110]")]
    [InlineData("""{"minValue":100,"maxValue":110}""")]
    public void A_loop_target_range_is_served_as_the_array_Loop_uploads_whichever_form_was_stored(string stored)
    {
        var served = ServedProfile($$"""{"overridePresets":[{"name":"Run","targetRange":{{stored}}}]}""");

        served["overridePresets"]![0]!["targetRange"]!.ToJsonString().Should().Be("[100,110]");
    }

    [Fact]
    public void The_ranges_Loop_uploads_as_arrays_are_served_as_arrays_and_the_rest_keep_the_object_form()
    {
        var served = ServedProfile(
            """
            {"preMealTargetRange":[80,90],"workoutTargetRange":{"minValue":140,"maxValue":160},
             "scheduleOverride":{"name":"Now","targetRange":[120,130]}}
            """);

        served["preMealTargetRange"]!.ToJsonString().Should().Be("[80,90]");
        served["scheduleOverride"]!["targetRange"]!.ToJsonString().Should().Be("[120,130]");
        served["workoutTargetRange"]!.ToJsonString().Should().Be("""{"minValue":140,"maxValue":160}""");
    }

    [Fact]
    public void A_preset_without_a_target_range_is_served_without_one()
    {
        var served = ServedProfile("""{"overridePresets":[{"name":"Plain"}]}""");

        served["overridePresets"]![0]!.AsObject().ContainsKey("targetRange").Should().BeFalse();
    }

    [Theory]
    [InlineData("""{"minValue":100}""")]
    [InlineData("""{"maxValue":110}""")]
    [InlineData("{}")]
    public void A_target_range_without_both_bounds_is_served_as_null(string stored)
    {
        var served = ServedProfile($$"""{"overridePresets":[{"targetRange":{{stored}}}]}""");

        served["overridePresets"]![0]!.AsObject().TryGetPropertyValue("targetRange", out var range).Should().BeTrue();
        range.Should().BeNull();
    }

    [Theory]
    [InlineData("[100]")]
    [InlineData("[]")]
    [InlineData("[100,110,120]")]
    public void An_array_that_is_not_two_numbers_is_served_without_a_target_range(string stored)
    {
        var served = ServedProfile($$"""{"overridePresets":[{"targetRange":{{stored}}}]}""");

        served["overridePresets"]![0]!.AsObject().ContainsKey("targetRange").Should().BeFalse();
    }

    [Fact]
    public void An_entry_is_served_without_the_id_of_its_record_and_its_unsmoothed_value()
    {
        var entry = EntryProjection.FromSensorGlucose(new SensorGlucose
        {
            Id = Guid.Parse("0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f"),
            Timestamp = new DateTime(2026, 4, 24, 12, 0, 0, DateTimeKind.Utc),
            Mgdl = 120,
            SmoothedMgdl = 120,
            UnsmoothedMgdl = 131,
        });

        var served = JsonNode.Parse(JsonSerializer.Serialize(entry, NightscoutJsonOptions.Create()))!.AsObject();

        entry.RecordId.Should().NotBeNull();
        entry.UnsmoothedBehindMgdl.Should().Be(131);
        served["sgv"]!.GetValue<double>().Should().Be(120);
        served.ContainsKey("recordId").Should().BeFalse();
        served.ContainsKey("unsmoothedBehindMgdl").Should().BeFalse();
    }

    [Theory]
    [InlineData("\"0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f\"")]
    [InlineData("\"not-a-uuid\"")]
    [InlineData("7")]
    public void An_uploaded_record_id_is_ignored(string recordId)
    {
        var entry = JsonSerializer.Deserialize<Entry>($$"""{"type":"sgv","sgv":120,"recordId":{{recordId}}}""")!;

        entry.Sgv.Should().Be(120);
        entry.RecordId.Should().BeNull();
    }

    [Theory]
    [InlineData("131")]
    [InlineData("\"not-a-number\"")]
    public void An_uploaded_unsmoothed_value_behind_the_shown_one_is_ignored(string value)
    {
        var entry = JsonSerializer.Deserialize<Entry>($$"""{"type":"sgv","sgv":120,"unsmoothedBehindMgdl":{{value}}}""")!;

        entry.Sgv.Should().Be(120);
        entry.UnsmoothedBehindMgdl.Should().BeNull();
    }

    /// <summary>
    /// The options leave out a number that holds 0 and a boolean that holds false, so a property that cannot be null
    /// loses the 0 a client sent unless it is served always or says itself whether it was sent.
    /// </summary>
    [Fact]
    public void No_legacy_collection_loses_a_zero_or_a_false_a_client_sent()
    {
        var options = NightscoutJsonOptions.Create();
        var seen = new HashSet<Type>();
        var lost = new List<string>();
        foreach (var root in new[] { typeof(Treatment), typeof(Entry), typeof(DeviceStatus), typeof(Profile), typeof(Food), typeof(Settings), typeof(Activity) })
            Walk(root);

        // The times are never 0, and mgdl is the reading of an entry sent without sgv or mbg.
        lost.Should().BeEquivalentTo(
            "Treatment.mills", "Entry.mills", "Entry.date", "Entry.mgdl", "DeviceStatus.mills", "Profile.mills",
            "Settings.mills", "Activity.mills");

        void Walk(Type type)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            foreach (var argument in type.IsArray ? [type.GetElementType()!] : type.GetGenericArguments())
                Walk(argument);
            if (type.Namespace?.StartsWith("Nocturne", StringComparison.Ordinal) != true || type.IsEnum || !seen.Add(type))
                return;

            foreach (var property in options.GetTypeInfo(type).Properties)
            {
                var condition = property.AttributeProvider?.GetCustomAttributes(typeof(JsonIgnoreAttribute), true)
                    .Cast<JsonIgnoreAttribute>().SingleOrDefault()?.Condition;
                if (condition == JsonIgnoreCondition.Always
                    || property.AttributeProvider?.GetCustomAttributes(typeof(NocturneOnlyAttribute), true).Length > 0)
                    continue;
                if ((property.PropertyType.IsPrimitive || property.PropertyType == typeof(decimal))
                    && property.Set is not null && property.ShouldSerialize is null && condition != JsonIgnoreCondition.Never)
                    lost.Add($"{type.Name}.{property.Name}");
                Walk(property.PropertyType);
            }
        }
    }

    [Fact]
    public void Numbers_and_flags_whose_default_is_no_zero_are_served_as_zero_and_false()
    {
        JsonObject Served<T>(string sent) => JsonNode.Parse(
            JsonSerializer.Serialize(JsonSerializer.Deserialize<T>(sent), NightscoutJsonOptions.Create()))!.AsObject();

        var food = Served<Food>("""{"type":"quickpick","position":0,"foods":[{"name":"A","portions":0}]}""");
        food["position"]!.GetValue<int>().Should().Be(0);
        food["foods"]![0]!["portions"]!.GetValue<double>().Should().Be(0);
        Served<Settings>("""{"key":"a","isActive":false}""")["isActive"]!.GetValue<bool>().Should().BeFalse();
    }
}
