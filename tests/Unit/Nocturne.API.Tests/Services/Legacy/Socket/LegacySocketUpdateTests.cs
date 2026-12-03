using System.Text.Json.Nodes;
using Nocturne.API.Services.Legacy.Socket;

namespace Nocturne.API.Tests.Services.Legacy.Socket;

[Trait("Category", "Unit")]
public class LegacySocketUpdateTests
{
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
