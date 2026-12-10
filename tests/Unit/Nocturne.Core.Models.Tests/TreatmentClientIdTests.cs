using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary><see cref="TreatmentClientId"/> over the metadata of a state span or profile activation.</summary>
[Trait("Category", "Unit")]
public class TreatmentClientIdTests
{
    private const string ClientId = "0b6f7e4a-1c2d-4e3f-8a9b-0c1d2e3f4a5b";

    private static Treatment Uploaded(object? id)
    {
        var treatment = new Treatment();
        if (id is not null)
            treatment.AdditionalProperties = new() { ["id"] = id };
        return treatment;
    }

    private static Dictionary<string, object> Kept(Treatment treatment)
    {
        var metadata = new Dictionary<string, object>();
        TreatmentClientId.KeepInMetadata(metadata, treatment);
        return metadata;
    }

    private static Dictionary<string, object> AsStored(Dictionary<string, object> metadata) =>
        JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(metadata))!;

    private static Treatment Served(IDictionary<string, object>? metadata)
    {
        var treatment = new Treatment();
        TreatmentClientId.RestoreFromMetadata(treatment, metadata);
        return treatment;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_client_id_is_served_from_a_span_in_memory_or_read_back(bool readBack)
    {
        var metadata = Kept(Uploaded(ClientId));

        var served = Served(readBack ? AsStored(metadata) : metadata);

        TreatmentClientId.Of(served).Should().Be(ClientId);
    }

    [Fact]
    public void A_client_id_sent_as_a_json_string_is_kept()
    {
        var served = Served(Kept(Uploaded(JsonSerializer.SerializeToElement(ClientId))));

        TreatmentClientId.Of(served).Should().Be(ClientId);
    }

    [Fact]
    public void A_span_keeps_no_client_id_when_none_or_json_null_was_sent()
    {
        Kept(Uploaded(null)).Should().BeEmpty();
        Kept(Uploaded(JsonSerializer.SerializeToElement<string?>(null))).Should().BeEmpty();
    }

    [Fact]
    public void A_span_with_no_client_id_or_no_metadata_serves_none()
    {
        TreatmentClientId.Of(Served(new Dictionary<string, object>())).Should().BeNull();
        TreatmentClientId.Of(Served(null)).Should().BeNull();
        Served(AsStored(new Dictionary<string, object> { ["id"] = JsonSerializer.SerializeToElement<string?>(null)! }))
            .AdditionalProperties.Should().BeNull();
    }

    [Fact]
    public void Serving_a_client_id_leaves_the_other_additional_properties()
    {
        var served = new Treatment { AdditionalProperties = new() { ["device"] = "Pixel" } };

        TreatmentClientId.RestoreFromMetadata(served, new Dictionary<string, object> { ["id"] = ClientId });

        served.AdditionalProperties.Should().Contain("device", "Pixel").And.Contain("id", ClientId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_NSCLIENT_ID_is_kept_beside_the_client_id(bool readBack)
    {
        var uploaded = Uploaded(ClientId);
        uploaded.AdditionalProperties![TreatmentClientId.NsClientIdField] = JsonSerializer.SerializeToElement(1764759600123);
        var metadata = Kept(uploaded);

        var served = Served(readBack ? AsStored(metadata) : metadata);

        TreatmentClientId.Of(served).Should().Be(ClientId);
        TreatmentClientId.NsClientIdOf(served).Should().Be("1764759600123");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_uuid_is_kept_and_served_back(bool readBack)
    {
        var uploaded = new Treatment { AdditionalProperties = new() { [TreatmentClientId.UuidField] = "u1" } };
        var metadata = Kept(uploaded);

        var served = Served(readBack ? AsStored(metadata) : metadata);

        TreatmentClientId.AllOf(served).Should().Equal(null, null, "u1");
        TreatmentClientId.AllOf(new Treatment { AdditionalProperties = TreatmentClientId.ToTreatment(TreatmentClientId.ToRecord(uploaded)) })
            .Should().Equal(null, null, "u1");
    }

    [Fact]
    public void A_replace_that_names_no_uuid_keeps_the_stored_one()
    {
        var stored = new Treatment { AdditionalProperties = new() { [TreatmentClientId.UuidField] = "u1" } };
        var update = Uploaded(ClientId);

        TreatmentClientId.KeepStored(update, stored);

        TreatmentClientId.AllOf(update).Should().EndWith("u1");
    }

    [Fact]
    public void A_uuid_sent_as_a_string_is_sanitized_as_the_treatments_strings_are()
    {
        var treatment = JsonSerializer.Deserialize<Treatment>("""{"eventType":"Note","uuid":"<b>u1</b>"}""")!;

        treatment.GetSanitizableFields().Should().Contain(new KeyValuePair<string, string?>("uuid", "<b>u1</b>"));

        treatment.SetSanitizedField("uuid", "u1");

        TreatmentClientId.AllOf(treatment).Should().Equal(null, null, "u1");
    }

    [Fact]
    public void A_replace_that_names_no_NSCLIENT_ID_keeps_the_stored_one()
    {
        var stored = new Treatment { AdditionalProperties = new() { [TreatmentClientId.NsClientIdField] = "n1" } };
        var update = Uploaded(ClientId);

        TreatmentClientId.KeepStored(update, stored);

        TreatmentClientId.NsClientIdOf(update).Should().Be("n1");
        TreatmentClientId.Of(update).Should().Be(ClientId);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    public void A_replace_that_sends_a_client_id_as_null_or_empty_keeps_the_stored_one(string sent)
    {
        var stored = new Treatment { AdditionalProperties = new() { [TreatmentClientId.NsClientIdField] = "n1" } };
        var update = JsonSerializer.Deserialize<Treatment>($$"""{"eventType":"Note","NSCLIENT_ID":{{sent}}}""")!;

        TreatmentClientId.KeepStored(update, stored);

        TreatmentClientId.NsClientIdOf(update).Should().Be("n1");
    }

    [Fact]
    public void A_replace_of_a_treatment_that_holds_no_client_id_is_left_as_sent()
    {
        var update = Uploaded(ClientId);

        TreatmentClientId.KeepStored(update, new Treatment());

        TreatmentClientId.Of(update).Should().Be(ClientId);
        TreatmentClientId.NsClientIdOf(update).Should().BeNull();
    }

    [Fact]
    public void A_client_id_sent_as_a_string_is_sanitized_as_the_treatments_strings_are()
    {
        var treatment = JsonSerializer.Deserialize<Treatment>(
            """{"eventType":"Note","NSCLIENT_ID":"<b>n1</b>","id":"t1"}""")!;

        treatment.GetSanitizableFields().Should().Contain(new KeyValuePair<string, string?>("NSCLIENT_ID", "<b>n1</b>"))
            .And.Contain(new KeyValuePair<string, string?>(TreatmentClientId.Field, "t1"));

        treatment.SetSanitizedField("NSCLIENT_ID", "n1");

        TreatmentClientId.NsClientIdOf(treatment).Should().Be("n1");
        TreatmentClientId.Of(treatment).Should().Be("t1");
    }

    [Fact]
    public void Sanitizing_a_field_that_is_not_a_client_id_sets_the_property()
    {
        var treatment = JsonSerializer.Deserialize<Treatment>("""{"eventType":"Note","notes":"<b>x</b>","NSCLIENT_ID":"n1"}""")!;

        treatment.SetSanitizedField(nameof(Treatment.Notes), "x");

        treatment.Notes.Should().Be("x");
        TreatmentClientId.NsClientIdOf(treatment).Should().Be("n1");
    }

    [Fact]
    public void A_client_id_sanitized_to_nothing_is_kept_empty()
    {
        var treatment = JsonSerializer.Deserialize<Treatment>("""{"eventType":"Note","NSCLIENT_ID":"<script></script>"}""")!;

        TreatmentClientId.SetTextId(treatment, TreatmentClientId.NsClientIdField, null).Should().BeTrue();

        treatment.AdditionalProperties![TreatmentClientId.NsClientIdField].Should().Be(string.Empty);
    }

    [Fact]
    public void A_client_id_sent_as_a_number_is_not_text_to_sanitize()
    {
        var treatment = JsonSerializer.Deserialize<Treatment>("""{"eventType":"Note","NSCLIENT_ID":1764759600123}""")!;

        treatment.GetSanitizableFields().Should().NotContainKey("NSCLIENT_ID");
    }

    [Fact]
    public void An_NSCLIENT_ID_round_trips_through_the_treatment_json()
    {
        var treatment = JsonSerializer.Deserialize<Treatment>("""{"eventType":"Note","NSCLIENT_ID":"n1"}""")!;

        TreatmentClientId.NsClientIdOf(treatment).Should().Be("n1");
        JsonSerializer.SerializeToElement(treatment).GetProperty(TreatmentClientId.NsClientIdField).GetString()
            .Should().Be("n1");
    }

    private const string Synthetic = "syn-0001";

    [Fact]
    public void All_client_ids_are_read_as_text_by_field_from_a_treatment_and_its_stored_json()
    {
        var treatment = JsonSerializer.Deserialize<Treatment>(
            """{"eventType":"Note","id":"t1","NSCLIENT_ID":1764759600123,"uuid":""}""")!;

        TreatmentClientId.AllOf(treatment).Should().Equal("t1", "1764759600123", null);
        TreatmentClientId.AllOf("""{"enteredBy":"x","uuid":"u1"}""").Should().Equal(null, null, "u1");
        TreatmentClientId.AllOf((string?)null).Should().Equal(TreatmentClientId.None);
        TreatmentClientId.AllOf("[]").Should().Equal(null, null, null);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Records_with_another_client_id_at_any_field_are_different(int field)
    {
        string?[] incoming = [null, null, null];
        string?[] stored = [null, null, null];
        incoming[field] = "a";
        stored[field] = "b";

        TreatmentClientId.IsDifferentRecord(Synthetic, incoming, stored).Should().BeTrue();
        stored[field] = "a";
        TreatmentClientId.IsDifferentRecord(Synthetic, incoming, stored).Should().BeFalse();
    }

    [Fact]
    public void A_side_without_a_client_id_at_a_field_is_the_same_record()
    {
        TreatmentClientId.IsDifferentRecord(Synthetic, ["a", null, "u1"], [null, "n1", "u1"]).Should().BeFalse();
        TreatmentClientId.IsDifferentRecord(Synthetic, TreatmentClientId.None, ["a", "n1", "u1"]).Should().BeFalse();
    }

    [Fact]
    public void An_id_the_uploader_named_is_never_a_different_record() =>
        TreatmentClientId.IsDifferentRecord("65a1b2c3d4e5f60718293a4b", ["a", null, null], ["b", null, null])
            .Should().BeFalse();
}
