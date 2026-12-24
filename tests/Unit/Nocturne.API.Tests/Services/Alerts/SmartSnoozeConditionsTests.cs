using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Services.Alerts;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

[Trait("Category", "Unit")]
public class SmartSnoozeConditionsTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{not json")]
    [InlineData("""{"snooze":{"conditions":"low"}}""")]
    [InlineData("""{"snooze":"off"}""")]
    [InlineData("""[{"snooze":{"conditions":[]}}]""")]
    [InlineData("\"off\"")]
    public void A_configuration_without_a_readable_list_stores_none(string? clientConfiguration)
    {
        SmartSnoozeConditions.StoredConditions(clientConfiguration).Should().BeNull();
    }

    [Fact]
    public void The_stored_list_is_kept_as_written_whether_or_not_smart_snooze_is_on()
    {
        var stored = SmartSnoozeConditions.StoredConditions(
            """{"snooze":{"smartSnooze":false,"conditions":[{"type":"threshold","threshold":{"operator":"<","value":80}}]}}""");

        stored!.Value.GetRawText().Should().Be("""[{"type":"threshold","threshold":{"operator":"<","value":80}}]""");
    }

    private const string Low =
        """{"schema_version":2,"type":"threshold","threshold":{"operator":"<","value":70}}""";

    private const string Rising = """{"schema_version":2,"type":"trend","trend":{"bucket":"rising"}}""";

    private static JsonElement List(params string[] conditions) =>
        JsonDocument.Parse("[" + string.Join(",", conditions) + "]").RootElement.Clone();

    [Fact]
    public void Conditions_that_all_name_the_schema_compose_a_body_that_names_it_at_its_root_only()
    {
        var body = SmartSnoozeConditions.AndBody(List(Low, Rising));

        JsonNode.DeepEquals(JsonNode.Parse(body), JsonNode.Parse("""
            {"schema_version":2,"operator":"and","conditions":[
              {"type":"threshold","threshold":{"operator":"<","value":70}},
              {"type":"trend","trend":{"bucket":"rising"}}]}
            """)).Should().BeTrue(body);
    }

    [Theory]
    [InlineData("""{"type":"trend","trend":{"bucket":"rising"}}""")]
    [InlineData("""{"schema_version":"2","type":"trend","trend":{"bucket":"rising"}}""")]
    [InlineData("""{"schema_version":1,"type":"trend","trend":{"bucket":"rising"}}""")]
    public void A_condition_that_does_not_name_the_schema_leaves_the_composite_naming_none(string unnamed)
    {
        var conditions = List(Low, unnamed);

        var body = JsonNode.Parse(SmartSnoozeConditions.AndBody(conditions))!.AsObject();
        var tree = JsonNode.Parse(SmartSnoozeConditions.ConditionTree(conditions).GetRawText())!.AsObject();

        body.ContainsKey("schema_version").Should().BeFalse();
        body["conditions"]!.AsArray().Should().OnlyContain(c => !c!.AsObject().ContainsKey("schema_version"));
        tree.ContainsKey("schema_version").Should().BeFalse();
        JsonNode.DeepEquals(tree["composite"], body).Should().BeTrue(tree.ToJsonString());
    }

    [Theory]
    [InlineData("3")]
    [InlineData("null")]
    public void A_condition_that_is_not_an_object_leaves_the_composite_naming_none(string condition)
    {
        JsonNode.Parse(SmartSnoozeConditions.AndBody(List(Low, condition)))!.AsObject()
            .ContainsKey("schema_version").Should().BeFalse();
    }

    [Fact]
    public void The_condition_tree_names_the_schema_on_the_composite_node()
    {
        var tree = JsonNode.Parse(SmartSnoozeConditions.ConditionTree(List(Low, Rising)).GetRawText())!;

        tree["schema_version"]!.GetValue<int>().Should().Be(2);
        tree["type"]!.GetValue<string>().Should().Be("composite");
        tree["composite"]!.AsObject().ContainsKey("schema_version").Should().BeFalse();
        tree["composite"]!["conditions"]!.AsArray()
            .Should().OnlyContain(c => !c!.AsObject().ContainsKey("schema_version"));
    }
}
