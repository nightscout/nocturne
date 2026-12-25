using System.Text.Json.Nodes;
using Nocturne.API.Services.Legacy.Socket;

namespace Nocturne.API.Tests.Services.Legacy.Socket;

[Trait("Category", "Unit")]
public class LegacySocketUpdateTests
{
    [Fact]
    public void A_set_of_a_server_field_is_named_as_any_other_field()
    {
        var updated = JsonNode.Parse("""{"_id":"a","srvModified":5,"a":{"b":1}}""")!.AsObject();

        var (set, unset) = LegacySocketUpdate.NamedBy(updated, ["srvModified", "a.b", "gone"]);

        set.ToJsonString().Should().Be("""{"srvModified":5,"a":{"b":1}}""");
        unset.Should().Equal("gone");
    }

    private static JsonObject Doc(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void Set_writes_top_level_and_dotted_fields_and_creates_the_objects_on_the_path()
    {
        var document = Doc("""{"_id":"a","insulin":1,"boluscalc":{"bg":120}}""");

        LegacySocketUpdate.Set(document, Doc("""{"insulin":2,"boluscalc.carbs":30,"meta.source.app":"AAPS"}"""))
            .Should().BeTrue();

        document.ToJsonString().Should().Be(
            """{"_id":"a","insulin":2,"boluscalc":{"bg":120,"carbs":30},"meta":{"source":{"app":"AAPS"}}}""");
    }

    [Theory]
    [InlineData("\"x\"")]
    [InlineData("null")]
    public void Set_through_a_value_that_is_not_an_object_fails_and_leaves_the_document_as_it_was(string notes)
    {
        var document = Doc($$"""{"_id":"a","insulin":1,"notes":{{notes}}}""");

        LegacySocketUpdate.Set(document, Doc("""{"insulin":2,"notes.text":"y"}""")).Should().BeFalse();

        document.ToJsonString().Should().Be($$"""{"_id":"a","insulin":1,"notes":{{notes}}}""");
    }

    [Fact]
    public void A_path_inside_the_id_is_refused_and_a_field_that_only_starts_like_it_is_not()
    {
        var document = Doc("""{"_id":"a","_idle":1}""");

        LegacySocketUpdate.Set(document, Doc("""{"_id.x":1}""")).Should().BeFalse();
        LegacySocketUpdate.Unset(document, ["_id.x"]).Should().BeFalse();
        LegacySocketUpdate.Set(document, Doc("""{"_idle":2}""")).Should().BeTrue();

        document.ToJsonString().Should().Be("""{"_id":"a","_idle":2}""");
    }

    [Fact]
    public void Fields_that_differ_only_in_case_are_named_apart()
    {
        var (set, unset) = LegacySocketUpdate.NamedBy(Doc("""{"rig":1,"Rig":2}"""), ["rig", "Rig", "RIG"]);

        set.ToJsonString().Should().Be("""{"rig":1,"Rig":2}""");
        unset.Should().Equal("RIG");
    }

    [Fact]
    public void Unset_that_names_the_id_among_other_fields_fails_and_leaves_the_document_as_it_was()
    {
        var document = Doc("""{"_id":"a","notes":"x"}""");

        LegacySocketUpdate.Unset(document, ["notes", "_id"]).Should().BeFalse();

        document.ToJsonString().Should().Be("""{"_id":"a","notes":"x"}""");
    }

    [Fact]
    public void Unset_removes_fields_and_passes_over_missing_ones_and_the_server_times()
    {
        var document = Doc("""{"_id":"a","notes":"x","boluscalc":{"bg":120,"carbs":30},"srvModified":5,"srvCreated":4}""");

        LegacySocketUpdate.Unset(document, ["notes", "boluscalc.bg", "missing.field", "srvModified", "srvCreated"]);

        document.ToJsonString().Should().Be("""{"_id":"a","boluscalc":{"carbs":30},"srvModified":5,"srvCreated":4}""");
    }
}
