using Nocturne.Core.Models;
using FluentAssertions;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Nocturne.API.Helpers;
using Xunit;

namespace Nocturne.API.Tests.Helpers;

[Trait("Category", "Unit")]
public class JsonMergePatchTests
{
    private sealed class Record
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("count")]
        public int Count { get; set; }

        [JsonPropertyName("tags")]
        public List<string> Tags { get; set; } = [];

        [JsonPropertyName("shout")]
        public string? Shout => Name?.ToUpperInvariant();
    }

    private static Record Patch(Record target, string patch, Action<Record, JsonElement>? adjust = null)
    {
        using var body = JsonDocument.Parse(patch);
        JsonMergePatch.ApplyInPlace(target, body.RootElement, adjust);
        return target;
    }

    [Fact]
    public void A_patch_overlays_only_the_named_fields()
    {
        var target = new Record { Name = "before", Count = 3, Tags = ["a"] };

        Patch(target, """{"count": 7}""");

        target.Should().BeEquivalentTo(new { Name = "before", Count = 7, Tags = new[] { "a" } });
    }

    [Fact]
    public void A_patched_collection_replaces_the_stored_one_whole()
    {
        var target = new Record { Tags = ["a", "b"] };

        Patch(target, """{"tags": ["c"]}""");

        target.Tags.Should().Equal("c");
    }

    [Fact]
    public void A_computed_property_in_the_patch_is_ignored()
    {
        var target = new Record { Name = "before" };

        var act = () => Patch(target, """{"shout": "LOUD"}""");

        act.Should().NotThrow();
        target.Shout.Should().Be("BEFORE");
    }

    [Fact]
    public void The_adjustment_sees_the_merged_copy_before_it_lands()
    {
        var target = new Record { Name = "before", Count = 1 };

        Patch(target, """{"name": "after"}""", (patched, _) => patched.Count = 9);

        target.Should().BeEquivalentTo(new { Name = "after", Count = 9 });
    }

    private sealed class Stateful
    {
        private double? _span;

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonIgnore]
        public string? Hidden { get; set; }

        [JsonIgnore]
        public bool SpanIsSent { get; set; }

        public double? DerivedSpan => _span ?? Name?.Length;

        [JsonPropertyName("span")]
        public double? SpanOnWire
        {
            get => DerivedSpan;
            set
            {
                _span = value;
                SpanIsSent = value is not null;
            }
        }

        [JsonPropertyName("count")]
        public int Count { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extra { get; set; }
    }

    private static Stateful Apply(Stateful target, string patch, params string[] unset)
    {
        using var body = JsonDocument.Parse(patch);
        JsonMergePatch.ApplyInPlace(target, body.RootElement, unset: unset);
        return target;
    }

    [Fact]
    public void A_patch_keeps_the_state_the_wire_form_does_not_carry()
    {
        var target = new Stateful { Name = "abc", Hidden = "kept" };

        Apply(target, """{"count":2}""");

        (target.Hidden, target.SpanIsSent, target.DerivedSpan).Should().Be(("kept", false, 3.0));
    }

    [Fact]
    public void A_patch_that_names_a_field_runs_its_setter_and_one_that_does_not_leaves_the_derived_value_derived()
    {
        var target = new Stateful { Name = "abc" };

        Apply(target, """{"name":"abcdef"}""");
        (target.SpanIsSent, target.DerivedSpan).Should().Be((false, 6.0));

        Apply(target, """{"span":2}""");
        (target.SpanIsSent, target.DerivedSpan).Should().Be((true, 2.0));
    }

    [Fact]
    public void A_null_clears_the_field_and_the_value_derives_again()
    {
        var target = new Stateful { Name = "abc", SpanOnWire = 9 };

        Apply(target, """{"span":null}""");

        (target.SpanIsSent, target.DerivedSpan).Should().Be((false, 3.0));
    }

    [Fact]
    public void An_unset_clears_a_property_to_its_default_and_removes_an_extension_field()
    {
        var target = new Stateful
        {
            Name = "abc",
            Count = 4,
            SpanOnWire = 9,
            Extra = new() { ["free"] = JsonSerializer.SerializeToElement(1), ["kept"] = JsonSerializer.SerializeToElement(2) },
        };

        Apply(target, "{}", "name", "count", "span", "free", "absent");

        target.Name.Should().BeNull();
        (target.Count, target.SpanIsSent).Should().Be((0, false));
        target.Extra!.Keys.Should().Equal("kept");
    }

    [Fact]
    public void A_name_the_type_does_not_know_joins_its_extension_data()
    {
        var target = new Stateful { Extra = new() { ["kept"] = JsonSerializer.SerializeToElement(2) } };

        Apply(target, """{"free":{"a":1}}""");

        target.Extra!.Keys.Should().BeEquivalentTo("kept", "free");
    }

    [Fact]
    public void A_patch_of_an_entry_keeps_the_mark_that_its_created_at_is_stored()
    {
        Entry Stored() => new() { Id = "e", Type = "sgv", Mills = 1780000000000, Sgv = 120, Mgdl = 120, CreatedAtIsStored = true };
        var entry = Stored();
        var before = Stored();

        using var body = JsonDocument.Parse("""{"direction":"Flat"}""");
        JsonMergePatch.ApplyInPlace(entry, body.RootElement);

        entry.Should().BeEquivalentTo(before, options => options.Excluding(e => e.Direction).Excluding(e => e.DirectionEnum));
        entry.Direction.Should().Be("Flat");
    }

    [Fact]
    public void A_patch_of_a_settings_document_keeps_the_key_the_wire_form_does_not_carry()
    {
        var settings = new Settings { Key = "units", DocumentKey = JsonSerializer.SerializeToElement(7) };

        using var body = JsonDocument.Parse("""{"extra":1}""");
        JsonMergePatch.ApplyInPlace(settings, body.RootElement);

        (settings.Key, settings.DocumentKey!.Value.GetInt32()).Should().Be(("units", 7));
        settings.AdditionalProperties!.Keys.Should().Equal("extra");
    }

    private sealed class Flagged
    {
        [JsonPropertyName("key")]
        public string? Key
        {
            get => _key;
            set
            {
                _key = value;
                HasKey = true;
                Label = "keyed";
            }
        }

        [JsonIgnore]
        public string Label { get; set; } = "plain";

        private string? _key;

        [JsonIgnore]
        public bool HasKey { get; private set; }

        [JsonPropertyName("kind")]
        public string Kind { get; set; } = "sgv";

        [JsonPropertyName("limit")]
        public int Limit { get; set; } = 5;

        [JsonPropertyName("count")]
        public int Count { get; set; }
    }

    [Fact]
    public void An_unset_leaves_a_property_what_a_new_record_holds_and_undoes_what_its_setter_set()
    {
        var target = new Flagged { Key = "k", Kind = "mbg", Limit = 9 };

        using var body = JsonDocument.Parse("{}");
        JsonMergePatch.ApplyInPlace(target, body.RootElement, unset: ["key", "kind", "limit"]);

        target.Key.Should().BeNull();
        (target.HasKey, target.Label, target.Kind, target.Limit).Should().Be((false, "plain", "sgv", 5));
    }

    [Theory]
    [InlineData(false, "NAME", "NAME")]
    [InlineData(true, "NAME", "name")]
    [InlineData(true, "Extra", "Extra")]
    [InlineData(true, "unknown", "unknown")]
    public void A_key_resolves_to_its_wire_name_only_as_the_options_match_names(bool caseInsensitive, string key, string wire)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = caseInsensitive,
            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
        };

        JsonMergePatch.WireName<Stateful>(key, options).Should().Be(wire);
    }

    [Fact]
    public void The_patch_is_read_with_the_options_it_is_given()
    {
        var target = new Flagged();
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, NumberHandling = JsonNumberHandling.AllowReadingFromString };

        using var body = JsonDocument.Parse("""{"LIMIT":"7"}""");
        JsonMergePatch.ApplyInPlace(target, body.RootElement, options: options);

        target.Limit.Should().Be(7);
    }

    [Fact]
    public void The_options_resolver_still_shapes_how_the_patch_is_read()
    {
        var target = new Flagged();
        var options = new JsonSerializerOptions
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver().WithAddedModifier(info =>
            {
                if (info.Type == typeof(Flagged))
                    info.Properties.Remove(info.Properties.First(p => p.Name == "count"));
            }),
        };

        using var body = JsonDocument.Parse("""{"count":4,"limit":8}""");
        JsonMergePatch.ApplyInPlace(target, body.RootElement, options: options);

        (target.Count, target.Limit).Should().Be((0, 8));
    }

    private static string Merge(string target, string patch)
    {
        using var body = JsonDocument.Parse(patch);
        return JsonMergePatch.Merge(JsonNode.Parse(target), body.RootElement)!.ToJsonString();
    }

    [Fact]
    public void Merge_a_nested_object_merges_rather_than_replaces()
    {
        Merge("""{"a":{"x":1,"y":2},"b":3}""", """{"a":{"y":9}}""")
            .Should().Be("""{"a":{"x":1,"y":9},"b":3}""");
    }

    [Fact]
    public void Merge_a_null_deletes_the_property_at_any_depth()
    {
        Merge("""{"a":{"x":1,"y":2},"b":3}""", """{"a":{"x":null},"b":null}""")
            .Should().Be("""{"a":{"y":2}}""");
    }

    [Fact]
    public void Merge_an_absent_property_is_kept()
    {
        Merge("""{"a":1,"b":2}""", "{}").Should().Be("""{"a":1,"b":2}""");
    }

    [Fact]
    public void Merge_a_list_replaces_the_stored_one_whole()
    {
        Merge("""{"tags":["a","b"]}""", """{"tags":["c"]}""").Should().Be("""{"tags":["c"]}""");
    }

    [Fact]
    public void Merge_an_object_over_a_scalar_replaces_it_and_drops_the_nulls_inside()
    {
        Merge("""{"a":1}""", """{"a":{"x":2,"y":null}}""").Should().Be("""{"a":{"x":2}}""");
    }

    [Fact]
    public void Merge_over_nothing_builds_the_object_from_the_patch()
    {
        using var body = JsonDocument.Parse("""{"a":{"x":1}}""");

        JsonMergePatch.Merge(null, body.RootElement)!.ToJsonString().Should().Be("""{"a":{"x":1}}""");
    }

    private sealed class Outer
    {
        public Inner Child { get; set; } = new();
        public Inner? Maybe { get; set; }
        public List<Inner> Items { get; set; } = [];
        public Dictionary<string, Inner> ByName { get; set; } = [];
        public JsonObject? Free { get; set; }
        public int Count { get; set; }
    }

    private sealed class Inner
    {
        [JsonPropertyName("custom")]
        public int Named { get; set; }

        public int Plain { get; set; }
    }

    private static readonly JsonSerializerOptions Camel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static void EnsureNames(string patch)
    {
        using var body = JsonDocument.Parse(patch);
        JsonMergePatch.EnsureNamesOf(typeof(Outer), body.RootElement, Camel);
    }

    [Theory]
    [InlineData("""{"child":{"custom":1,"plain":2},"count":3}""")]
    [InlineData("""{"maybe":{"plain":2},"child":null}""")]
    [InlineData("""{"items":[{"custom":1},{"plain":2}]}""")]
    [InlineData("""{"byName":{"AnyKeyAtAll":{"plain":1}}}""")]
    [InlineData("""{"free":{"Whatever":{"Goes":1}}}""")]
    public void EnsureNamesOf_accepts_the_json_names_of_the_type_at_every_depth(string patch)
    {
        var act = () => EnsureNames(patch);

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData("""{"Child":{}}""", "Child")]
    [InlineData("""{"child":{"Plain":1}}""", "child.Plain")]
    [InlineData("""{"child":{"named":1}}""", "child.named")]
    [InlineData("""{"maybe":{"nope":1}}""", "maybe.nope")]
    [InlineData("""{"items":[{"plain":1},{"Plain":1}]}""", "items[1].Plain")]
    [InlineData("""{"byName":{"a":{"Plain":1}}}""", "byName.a.Plain")]
    [InlineData("""{"unknown":1}""", "unknown")]
    public void EnsureNamesOf_refuses_a_key_that_is_not_a_json_name_and_names_it(string patch, string path)
    {
        var act = () => EnsureNames(patch);

        act.Should().Throw<InputRefusedException>().WithMessage($"{path} is not a property of *");
    }

    [Theory]
    [InlineData("""{"notes":"x","carbs":null}""", "notes,carbs")]
    [InlineData("""[{"notes":"x"}]""", "")]
    [InlineData("null", "")]
    public void NamesOf_names_the_fields_of_an_object_patch_and_none_of_anything_else(string patch, string names)
    {
        using var body = JsonDocument.Parse(patch);

        string.Join(",", JsonMergePatch.NamesOf(body.RootElement)).Should().Be(names);
    }
}
