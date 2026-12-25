using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FluentAssertions;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.Widget;
using Nocturne.Widget.Contracts.Helpers;
using Nocturne.Widget.Contracts.Tests.Live;
using Xunit;

namespace Nocturne.Widget.Contracts.Tests;

[Trait("Category", "Unit")]
public class ServerJsonTests
{
    private const string NewName = "AddedAfterThisClient";

    /// <summary>Every type a client reads from the server with its enums.</summary>
    private static readonly Type[] Answers =
    [
        typeof(V4SummaryResponse), typeof(PaginatedResponse<ApsSnapshot>), typeof(MultiPeriodStatistics),
        typeof(DeviceAgesResponse),
    ];

    public static TheoryData<Type> EnumsOfTheAnswers()
    {
        var data = new TheoryData<Type>();
        foreach (var found in Answers.SelectMany(EnumsOf).Distinct())
            data.Add(found);
        return data;
    }

    [Theory]
    [MemberData(nameof(EnumsOfTheAnswers))]
    public void A_name_the_client_does_not_know_is_no_known_member(Type type)
    {
        foreach (var read in new[] { type, typeof(Nullable<>).MakeGenericType(type) })
        {
            var value = JsonSerializer.Deserialize($"\"{NewName}\"", read, ServerJson.Options);

            value.Should().NotBeNull("null says that there is none");
            (value!.ToString() == "Unknown" || !Enum.IsDefined(type, value)).Should().BeTrue($"{value} says something else");
        }
    }

    [Theory]
    [MemberData(nameof(EnumsOfTheAnswers))]
    public void Every_name_the_client_knows_is_read_as_before(Type type)
    {
        foreach (var member in Enum.GetValues(type))
        {
            var json = JsonSerializer.Serialize(member, type);
            JsonSerializer.Deserialize(json, type, ServerJson.Options).Should().Be(member);
        }
    }

    [Fact]
    public void The_walk_finds_the_enums_behind_nullables_and_lists()
    {
        EnumsOf(typeof(V4SummaryResponse)).Should().Contain(
        [
            typeof(BasalDeliveryOrigin), typeof(Direction), typeof(GlucoseStatus), typeof(SensorRangeSide),
            typeof(OnBoardSource), typeof(AidAlgorithm), typeof(LoopFailureKind), typeof(TrackerCategory),
            typeof(TrackerMode), typeof(NotificationUrgency), typeof(MissingTherapySetting),
        ]);
    }

    [Fact]
    public void A_summary_with_a_new_name_in_every_enum_keeps_the_rest()
    {
        var body = (JsonObject)WithNewNames(typeof(V4SummaryResponse))!;
        body["serverMills"] = 5;
        body["current"]!["sgv"] = 112;

        var summary = body.Deserialize<V4SummaryResponse>(ServerJson.Options)!;

        summary.ServerMills.Should().Be(5);
        summary.Basal!.Origin.Should().Be(BasalDeliveryOrigin.Unknown);
        GlucoseFormatHelper.FormatReading(summary.Current!, GlucoseUnit.MgDl).Should().Be("112");
        GlucoseFormatHelper.FormatReadingUnit(summary.Current!, GlucoseUnit.MgDl).Should().Be("mg/dL");
        DirectionHelper.GetArrowText(DirectionHelper.ShownDirection(summary.Current!)).Should().Be(DirectionHelper.UnknownArrow);
    }

    [Fact]
    public void What_is_not_a_name_still_fails()
    {
        var read = () => JsonSerializer.Deserialize<BasalDeliveryOrigin>("{}", ServerJson.Options);

        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void A_new_name_as_a_key_is_read_as_unknown()
    {
        JsonSerializer.Deserialize<Dictionary<AidAlgorithm, int>>($"{{\"Loop\":1,\"{NewName}\":2}}", ServerJson.Options)
            .Should().Equal(new Dictionary<AidAlgorithm, int> { [AidAlgorithm.Loop] = 1, [AidAlgorithm.Unknown] = 2 });
    }

    [Fact]
    public async Task A_live_summary_shows_the_glucose_beside_an_origin_it_does_not_know()
    {
        await using var h = new LiveSummaryHarness();
        h.Source.Basal = new V4BasalStatus
        {
            Rate = 1.8,
            Origin = BasalDeliveryOrigin.Scheduled,
            HoldsUntilMills = h.Clock.GetUtcNow().AddMinutes(1).ToUnixTimeMilliseconds(),
        };
        h.Source.Answer = () => Task.FromResult(h.Source.Body().Replace("Scheduled", NewName));

        await h.ConnectAsync();

        h.Live.LastRead!.Succeeded.Should().BeTrue();
        h.ShownSgv.Should().Be(120);
        h.Live.LastRead.Latest!.HeldBasal!.Origin.Should().Be(BasalDeliveryOrigin.Unknown);
    }

    private static HashSet<Type> EnumsOf(Type root)
    {
        var enums = new HashSet<Type>();
        var seen = new HashSet<Type>();
        Walk(root);
        return enums;

        void Walk(Type type)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            if (type.IsEnum)
                enums.Add(type);
            else if (type.IsGenericType && typeof(IEnumerable).IsAssignableFrom(type))
                Array.ForEach(type.GetGenericArguments(), Walk);
            else if (type.IsArray)
                Walk(type.GetElementType()!);
            else if (IsModel(type) && seen.Add(type))
                Array.ForEach(type.GetProperties(), p => Walk(p.PropertyType));
        }
    }

    /// <summary>The JSON of a <paramref name="type"/> that holds only its enums, each with a new name.</summary>
    private static JsonNode? WithNewNames(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type.IsEnum)
            return NewName;
        if (type.IsGenericType && typeof(IEnumerable).IsAssignableFrom(type))
            return WithNewNames(type.GetGenericArguments()[0]) is { } item ? new JsonArray(item) : null;
        if (!IsModel(type))
            return null;

        var json = new JsonObject();
        foreach (var property in type.GetProperties())
        {
            if (WithNewNames(property.PropertyType) is { } value)
                json[property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? property.Name] = value;
        }

        return json;
    }

    private static bool IsModel(Type type) =>
        type.IsClass && type.Namespace?.StartsWith("Nocturne", StringComparison.Ordinal) == true;
}
