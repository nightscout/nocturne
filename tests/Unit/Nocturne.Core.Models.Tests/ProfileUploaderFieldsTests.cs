using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class ProfileUploaderFieldsTests
{
    [Theory]
    [InlineData("\"n1\"")]
    [InlineData("1764759600123")]
    public void An_NSCLIENT_ID_is_served_as_it_was_sent_after_the_record_is_read_back(string sent)
    {
        var profile = JsonSerializer.Deserialize<Profile>($$"""{"defaultProfile":"Default","NSCLIENT_ID":{{sent}}}""")!;
        var kept = ProfileUploaderFields.Keep(null, profile);
        var readBack = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(kept));

        var served = new Profile();
        ProfileUploaderFields.Restore(served, readBack);

        JsonSerializer.SerializeToElement(served).GetProperty("NSCLIENT_ID").GetRawText().Should().Be(sent);
    }

    [Fact]
    public void A_date_is_served_as_it_was_sent_after_the_record_is_read_back()
    {
        var profile = JsonSerializer.Deserialize<Profile>("""{"defaultProfile":"Default","date":1764759600123}""")!;
        var kept = ProfileUploaderFields.Keep(null, profile);
        var readBack = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(kept));

        var served = new Profile();
        ProfileUploaderFields.Restore(served, readBack);

        JsonSerializer.SerializeToElement(served).GetProperty("date").GetRawText().Should().Be("1764759600123");
    }

    [Fact]
    public void A_profile_sent_without_an_NSCLIENT_ID_serves_none()
    {
        var served = new Profile();
        ProfileUploaderFields.Restore(served, ProfileUploaderFields.Keep(null, new Profile()));

        JsonSerializer.SerializeToElement(served).TryGetProperty("NSCLIENT_ID", out _).Should().BeFalse();
    }

    [Fact]
    public void A_field_the_model_names_no_property_for_is_served_as_it_was_sent_after_the_record_is_read_back()
    {
        const string sent = """
            {"defaultProfile":"Default","watchDeviceToken":"abc","count":3,"ratio":1.50,"on":true,"nested":{"a":[1,"b"]},"nothing":null}
            """;
        var profile = JsonSerializer.Deserialize<Profile>(sent)!;
        var kept = ProfileUploaderFields.Keep(null, profile);
        var readBack = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(kept));

        var served = new Profile();
        ProfileUploaderFields.Restore(served, readBack);

        var json = JsonSerializer.SerializeToElement(served);
        json.GetProperty("watchDeviceToken").GetRawText().Should().Be("\"abc\"");
        json.GetProperty("count").GetRawText().Should().Be("3");
        json.GetProperty("ratio").GetRawText().Should().Be("1.50");
        json.GetProperty("on").GetRawText().Should().Be("true");
        json.GetProperty("nested").GetRawText().Should().Be("""{"a":[1,"b"]}""");
        json.GetProperty("nothing").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public void A_kept_field_a_property_names_is_served_from_the_property_only()
    {
        var kept = new Dictionary<string, object?>
        {
            [ProfileUploaderFields.ExtensionDataKey] = JsonDocument.Parse(
                """{"units":"mmol/L","deviceToken":"other","mills":1,"IsExternallyManaged":true,"watchBundleIdentifier":"w"}""").RootElement,
        };

        var served = new Profile { Units = "mg/dL" };
        ProfileUploaderFields.Restore(served, kept);

        served.ExtensionData.Should().ContainSingle().Which.Key.Should().Be("watchBundleIdentifier");
        var json = JsonSerializer.Serialize(served);
        JsonDocument.Parse(json).RootElement.GetProperty("units").GetString().Should().Be("mg/dL");
        served.DeviceToken.Should().BeNull();
    }

    [Fact]
    public void A_key_another_writer_keeps_beside_the_uploaded_fields_is_not_served()
    {
        var kept = new Dictionary<string, object?> { ["isfIsMgdl"] = true };

        var served = new Profile();
        ProfileUploaderFields.Restore(served, kept);

        served.ExtensionData.Should().BeNull();
    }

    [Fact]
    public void A_profile_sent_with_only_named_fields_keeps_no_extension_data()
    {
        var profile = JsonSerializer.Deserialize<Profile>("""{"defaultProfile":"Default","units":"mg/dL"}""")!;

        ProfileUploaderFields.Keep(null, profile).Should().BeNull();
    }

    [Fact]
    public void A_profile_with_empty_extension_data_keeps_nothing()
    {
        ProfileUploaderFields.Keep(null, new Profile { ExtensionData = [] }).Should().BeNull();
    }

    [Fact]
    public void Kept_fields_that_are_all_named_by_properties_leave_no_extension_data()
    {
        var kept = new Dictionary<string, object?>
        {
            [ProfileUploaderFields.ExtensionDataKey] = JsonDocument.Parse("""{"units":"mmol/L"}""").RootElement,
        };

        var served = new Profile();
        ProfileUploaderFields.Restore(served, kept);

        served.ExtensionData.Should().BeNull();
    }

    [Fact]
    public void An_identifier_the_uploader_sent_is_never_kept()
    {
        var profile = JsonSerializer.Deserialize<Profile>(
            """{"defaultProfile":"Default","identifier":"client-uuid-1","watchDeviceToken":"abc"}""")!;

        var kept = ProfileUploaderFields.Keep(null, profile);

        ((Dictionary<string, JsonElement>)kept![ProfileUploaderFields.ExtensionDataKey]!).Keys
            .Should().Equal("watchDeviceToken");
    }

    [Fact]
    public void An_identifier_that_is_already_stored_is_not_served()
    {
        var kept = new Dictionary<string, object?>
        {
            [ProfileUploaderFields.ExtensionDataKey] = JsonDocument.Parse(
                """{"identifier":"client-uuid-1","Identifier":"x"}""").RootElement,
        };

        var served = new Profile();
        ProfileUploaderFields.Restore(served, kept);

        served.ExtensionData.Should().BeNull();
        JsonSerializer.Serialize(served).ToLowerInvariant().Should().NotContain("identifier");
    }
}
