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

    private static readonly DateTime UploadedAt = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    private static Nocturne.Core.Models.V4.RemoteControlRegistration Registration() => new()
    {
        DataSource = "trio",
        DeviceToken = "fake-token",
        BundleIdentifier = "org.example.Trio",
        IsAPNSProduction = true,
        RemoteCommands = ["bolus"],
        ExtraFields = new() { ["watchDeviceToken"] = JsonSerializer.SerializeToElement("fake-watch-token") },
        ModifiedAt = UploadedAt.AddDays(-1),
    };

    /// <summary>The document a read served with <see cref="Registration"/> laid over it.</summary>
    private static Profile Served(Dictionary<string, JsonElement>? uploaderExtras = null)
    {
        var served = new Profile { ExtensionData = uploaderExtras };
        ProfileUploaderFields.Overlay(served, Registration());
        return JsonSerializer.Deserialize<Profile>(JsonSerializer.Serialize(served))!;
    }

    [Fact]
    public void Remote_control_fields_are_kept_with_when_they_were_written()
    {
        var kept = ProfileUploaderFields.Keep(null, new Profile { DeviceToken = "fake-token" }, UploadedAt);

        ProfileUploaderFields.RemoteControlWrittenAt(kept).Should().Be(UploadedAt.ToMills());
    }

    [Fact]
    public void A_document_without_remote_control_fields_keeps_no_write_time()
    {
        var kept = ProfileUploaderFields.Keep(null, new Profile { Date = 1 }, UploadedAt);

        ProfileUploaderFields.RemoteControlWrittenAt(kept).Should().BeNull();
    }

    [Fact]
    public void A_read_saved_back_keeps_none_of_the_registration_laid_over_it()
    {
        var kept = ProfileUploaderFields.Keep(
            null, Served(new() { ["uploaderField"] = JsonSerializer.SerializeToElement(1) }), UploadedAt, Registration());

        kept.Should().NotContainKeys(
            ProfileUploaderFields.DeviceTokenKey, ProfileUploaderFields.RemoteCommandsKey,
            ProfileUploaderFields.RemoteControlWrittenAtKey);
        ((IEnumerable<KeyValuePair<string, JsonElement>>)kept![ProfileUploaderFields.ExtensionDataKey]!)
            .Select(field => field.Key).Should().Equal("uploaderField");
    }

    [Fact]
    public void An_upload_that_differs_from_the_registration_is_kept_whole()
    {
        var upload = Served();
        upload.DeviceToken = "fake-token-other";

        var kept = ProfileUploaderFields.Keep(null, upload, UploadedAt, Registration());

        kept.Should().ContainKeys(
            ProfileUploaderFields.DeviceTokenKey, ProfileUploaderFields.BundleIdentifierKey,
            ProfileUploaderFields.RemoteCommandsKey, ProfileUploaderFields.RemoteControlWrittenAtKey);
        ((IEnumerable<KeyValuePair<string, JsonElement>>)kept![ProfileUploaderFields.ExtensionDataKey]!)
            .Select(field => field.Key).Should().Equal("watchDeviceToken");
    }

    /// <summary>The registration that replaced <see cref="Registration"/>: a second phone.</summary>
    private static Nocturne.Core.Models.V4.RemoteControlRegistration Replacement()
    {
        var replacement = Registration();
        replacement.DeviceToken = "fake-token-second-phone";
        replacement.ExtraFields = null;
        replacement.ModifiedAt = UploadedAt.AddHours(-1);
        return replacement;
    }

    [Fact]
    public void A_read_saved_back_after_its_registration_was_replaced_keeps_none_of_it()
    {
        var kept = ProfileUploaderFields.Keep(
            null, Served(new() { ["uploaderField"] = JsonSerializer.SerializeToElement(1) }), UploadedAt, Replacement(),
            [ProfileUploaderFields.EchoOf(Replacement()), ProfileUploaderFields.EchoOf(Registration())]);

        kept.Should().NotContainKeys(
            ProfileUploaderFields.DeviceTokenKey, ProfileUploaderFields.RemoteCommandsKey,
            ProfileUploaderFields.RemoteControlWrittenAtKey);
        ((IEnumerable<KeyValuePair<string, JsonElement>>)kept![ProfileUploaderFields.ExtensionDataKey]!)
            .Select(field => field.Key).Should().Equal("uploaderField");
    }

    [Fact]
    public void A_read_saved_back_with_its_numbers_rewritten_is_still_told_from_an_upload()
    {
        var registration = Registration();
        registration.OverridePresets = [new() { Name = "Exercise", Duration = 60, Percentage = 80 }];
        var served = new Profile();
        ProfileUploaderFields.Overlay(served, registration);
        var json = JsonSerializer.Serialize(served)
            .Replace("\"duration\":60", "\"duration\":60.0")
            .Replace("\"percentage\":80", "\"percentage\":80.00");
        json.Should().Contain("60.0").And.Contain("80.00");

        var kept = ProfileUploaderFields.Keep(
            null, JsonSerializer.Deserialize<Profile>(json)!, UploadedAt, Replacement(),
            [ProfileUploaderFields.EchoOf(registration)]);

        kept.Should().BeNull("nothing of the read is an upload, its extra field included");
    }

    [Fact]
    public void An_upload_unlike_every_registration_served_is_kept()
    {
        var upload = Served();
        upload.DeviceToken = "fake-token-third-phone";

        var kept = ProfileUploaderFields.Keep(
            null, upload, UploadedAt, Replacement(), [ProfileUploaderFields.EchoOf(Registration())]);

        ProfileUploaderFields.RemoteControlWrittenAt(kept).Should().Be(UploadedAt.ToMills());
        kept.Should().ContainKey(ProfileUploaderFields.DeviceTokenKey);
    }

    [Fact]
    public void With_no_registration_served_a_document_saved_back_like_a_deleted_one_keeps_none_of_it()
    {
        var kept = ProfileUploaderFields.Keep(
            null, Served(), UploadedAt, registration: null, [ProfileUploaderFields.EchoOf(Registration())]);

        var restored = new Profile();
        ProfileUploaderFields.Restore(restored, kept);
        restored.DeviceToken.Should().BeNull("the save-back would bring the deleted registration's token back");
        restored.ExtensionData.Should().BeNull("the watch token was the registration's too");
        ProfileUploaderFields.RemoteControlWrittenAt(kept).Should().BeNull();
    }

    [Fact]
    public void With_no_registration_served_an_upload_is_kept()
    {
        var kept = ProfileUploaderFields.Keep(null, Served(), UploadedAt, registration: null);

        kept.Should().ContainKey(ProfileUploaderFields.DeviceTokenKey, "the uploader is the only source of the fields again");
    }

    [Fact]
    public void Fields_sent_again_as_stored_keep_the_time_they_were_first_written()
    {
        var stored = ReadBack(ProfileUploaderFields.Keep(null, new Profile { DeviceToken = "fake-token" }, UploadedAt));
        var resent = ProfileUploaderFields.Keep(null, new Profile { DeviceToken = "fake-token" }, UploadedAt.AddHours(1));

        ProfileUploaderFields.KeepWrittenAtOfUnchanged(resent, stored);

        ProfileUploaderFields.RemoteControlWrittenAt(resent).Should().Be(UploadedAt.ToMills());
    }

    [Fact]
    public void Fields_sent_again_without_a_stamp_keep_the_one_stored()
    {
        var stored = ReadBack(ProfileUploaderFields.Keep(null, new Profile { DeviceToken = "fake-token" }, UploadedAt));
        var resent = ProfileUploaderFields.Keep(null, new Profile { DeviceToken = "fake-token" });

        ProfileUploaderFields.KeepWrittenAtOfUnchanged(resent, stored);

        ProfileUploaderFields.RemoteControlWrittenAt(resent).Should().Be(
            UploadedAt.ToMills(), "an identical import or a resend with no stamp does not unwrite the fields");
    }

    [Fact]
    public void Changed_fields_are_stamped_when_they_are_sent()
    {
        var stored = ReadBack(ProfileUploaderFields.Keep(null, new Profile { DeviceToken = "fake-token" }, UploadedAt));
        var changed = ProfileUploaderFields.Keep(null, new Profile { DeviceToken = "fake-token-2" }, UploadedAt.AddHours(1));

        ProfileUploaderFields.KeepWrittenAtOfUnchanged(changed, stored);

        ProfileUploaderFields.RemoteControlWrittenAt(changed).Should().Be(UploadedAt.AddHours(1).ToMills());
    }

    [Fact]
    public void Fields_sent_again_as_a_row_stored_before_the_stamp_holds_them_take_no_stamp()
    {
        var stored = ReadBack(ProfileUploaderFields.Keep(null, new Profile { DeviceToken = "fake-token" }));
        var resent = ProfileUploaderFields.Keep(null, new Profile { DeviceToken = "fake-token" }, UploadedAt);

        ProfileUploaderFields.KeepWrittenAtOfUnchanged(resent, stored);

        ProfileUploaderFields.RemoteControlWrittenAt(resent).Should().BeNull(
            "the fields were written before the stamp existed, so they count as older than any registration");
        resent.Should().ContainKey(ProfileUploaderFields.DeviceTokenKey);
    }

    [Fact]
    public void Changed_fields_over_a_row_stored_before_the_stamp_are_stamped()
    {
        var stored = ReadBack(ProfileUploaderFields.Keep(null, new Profile { DeviceToken = "fake-token" }));
        var changed = ProfileUploaderFields.Keep(null, new Profile { DeviceToken = "fake-token-2" }, UploadedAt);

        ProfileUploaderFields.KeepWrittenAtOfUnchanged(changed, stored);

        ProfileUploaderFields.RemoteControlWrittenAt(changed).Should().Be(UploadedAt.ToMills());
    }

    private static Dictionary<string, object?>? ReadBack(Dictionary<string, object?>? kept) =>
        JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(kept));
}
