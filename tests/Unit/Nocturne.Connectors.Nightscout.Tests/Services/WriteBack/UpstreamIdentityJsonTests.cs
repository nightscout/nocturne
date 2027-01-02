using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using FluentAssertions;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Projections;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services.WriteBack;

/// <summary>
/// The write-back serializer swaps only the id converter: a record with no id still says so, and an
/// id read back through the same options is the upstream key as sent, never re-coerced.
/// </summary>
[Trait("Category", "Unit")]
public class UpstreamIdentityJsonTests
{
    [Fact]
    public void A_record_without_an_id_is_written_with_a_null_id()
    {
        var json = JsonSerializer.SerializeToElement(new Treatment { Id = null, EventType = "Note" }, UpstreamIdentityJson.Options);

        json.GetProperty("_id").ValueKind.Should().Be(JsonValueKind.Null);
        json.GetProperty("identifier").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public void An_entry_without_an_ObjectId_is_written_with_no_id()
    {
        var json = JsonSerializer.SerializeToElement(new Entry { Id = null, Sgv = 110 }, UpstreamIdentityJson.Options);

        json.TryGetProperty("_id", out _).Should().BeFalse();
        json.GetProperty("identifier").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public void An_entry_is_written_without_the_id_of_its_record_and_its_unsmoothed_value()
    {
        var entry = EntryProjection.FromSensorGlucose(
            new SensorGlucose { Id = Guid.Parse("0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f"), Mgdl = 110, SmoothedMgdl = 110, UnsmoothedMgdl = 131 });

        var json = JsonSerializer.SerializeToElement(entry, Built());

        json.GetProperty("sgv").GetDouble().Should().Be(110);
        json.TryGetProperty("recordId", out _).Should().BeFalse();
        entry.UnsmoothedBehindMgdl.Should().Be(131);
        json.TryGetProperty("unsmoothedBehindMgdl", out _).Should().BeFalse();
    }

    /// <summary>
    /// The options under a resolver of their own, so how an activity is written is worked out again rather than read
    /// from the type information an earlier test cached: options with the same resolver share one cache.
    /// </summary>
    private static JsonSerializerOptions Built() => new(UpstreamIdentityJson.Options)
    {
        TypeInfoResolver = new OwnResolver(UpstreamIdentityJson.Options.TypeInfoResolver!),
    };

    private sealed class OwnResolver(IJsonTypeInfoResolver resolver) : IJsonTypeInfoResolver
    {
        public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options) => resolver.GetTypeInfo(type, options);
    }

    [Theory]
    [InlineData("0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f", null, false)]
    [InlineData("0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f", "5f1a2b3c4d5e6f7a8b9c0d1e", true)]
    [InlineData("5f1a2b3c4d5e6f7a8b9c0d1e", null, true)]
    public void An_activity_goes_under_the_id_it_was_uploaded_as_and_has_an_id_only_when_that_is_an_ObjectId(
        string id, string? uploadedAs, bool hasId)
    {
        var json = JsonSerializer.SerializeToElement(
            new Activity { Id = id, UpstreamIdentifier = uploadedAs, Type = "running" }, Built());

        json.GetProperty("identifier").GetString().Should().Be(uploadedAs ?? id);
        json.TryGetProperty("_id", out var written).Should().Be(hasId);
        if (hasId)
            written.GetString().Should().Be(uploadedAs ?? id);
    }

    [Fact]
    public void A_device_status_goes_under_its_own_id_as_its_identifier()
    {
        const string id = "5f1a2b3c4d5e6f7a8b9c0d1e";

        var json = JsonSerializer.SerializeToElement(
            new DeviceStatus { Id = id, CreatedAt = "2026-12-01T08:00:00.000Z", Device = "phone" }, Built());

        json.GetProperty("identifier").GetString().Should().Be(id);
        json.GetProperty("created_at").GetString().Should().Be("2026-12-01T08:00:00.000Z");
    }

    [Fact]
    public void An_activity_keeps_what_else_its_uploader_sent_less_the_ids_it_is_written_with()
    {
        var activity = new Activity
        {
            Id = "health-1",
            Type = "running",
            AdditionalProperties = new()
            {
                ["identifier"] = "stale",
                ["_id"] = "stale",
                ["heartRate"] = 140,
            },
        };

        var json = JsonSerializer.SerializeToElement(activity, Built());

        json.EnumerateObject().Count(p => p.Name == "identifier").Should().Be(1);
        json.GetProperty("identifier").GetString().Should().Be("health-1");
        json.TryGetProperty("_id", out _).Should().BeFalse();
        json.GetProperty("heartRate").GetInt32().Should().Be(140);
    }

    [Fact]
    public void An_activity_with_no_created_at_goes_with_its_time()
    {
        var at = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

        var json = JsonSerializer.SerializeToElement(
            new Activity { Id = "health-1", Mills = at.ToUnixTimeMilliseconds() }, Built());

        json.GetProperty("created_at").GetString().Should().Be("2026-12-01T08:00:00.000Z");
    }

    [Fact]
    public void An_activity_with_a_created_at_keeps_it()
    {
        var json = JsonSerializer.SerializeToElement(
            new Activity { Id = "health-1", CreatedAt = "2026-12-01T09:30:00+02:00", Mills = 1 }, Built());

        json.GetProperty("created_at").GetString().Should().Be("2026-12-01T09:30:00+02:00");
    }

    [Theory]
    [InlineData(Nocturne.Core.Constants.DataSources.NightscoutConnector, null)]
    [InlineData("phone", "phone")]
    public void An_activity_names_who_entered_it_unless_that_is_the_connector_it_was_pulled_by(string enteredBy, string? written)
    {
        var json = JsonSerializer.SerializeToElement(
            new Activity { Id = "health-1", EnteredBy = enteredBy }, Built());

        (json.TryGetProperty("enteredBy", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null)
            .Should().Be(written);
    }

    [Theory]
    [InlineData("dexcom_7f3c2a91")]
    [InlineData("0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f")]
    [InlineData("5f1a2b3c4d5e6f7a8b9c0d1e")]
    public void An_id_is_read_back_verbatim(string id)
    {
        var entry = JsonSerializer.Deserialize<Entry>($$"""{"_id":"{{id}}","sgv":110}""", UpstreamIdentityJson.Options);

        entry!.Id.Should().Be(id);
    }

    [Fact]
    public void A_null_id_is_read_back_as_null()
    {
        var status = JsonSerializer.Deserialize<DeviceStatus>("""{"_id":null,"device":"loop"}""", UpstreamIdentityJson.Options);

        status!.Id.Should().BeNull();
        status.Device.Should().Be("loop");
    }

    /// <summary>
    /// A pulled document's <c>identifier</c>, where write-back put the record's own key, reaches the
    /// decomposers beside its <c>_id</c>, for every document kind the connector pulls.
    /// </summary>
    [Fact]
    public void A_pulled_identifier_is_read_beside_the_id()
    {
        var entry = JsonSerializer.Deserialize<Entry>(
            """{"_id":"66f0a1b2c3d4e5f6a7b8c9d0","identifier":"dexcom_7f3c2a91","sgv":110}""", UpstreamIdentityJson.ReadOptions);
        var treatment = JsonSerializer.Deserialize<Treatment>(
            """{"_id":"66f0a1b2c3d4e5f6a7b8c9d1","identifier":"syn-3a7c","eventType":"Note"}""", UpstreamIdentityJson.ReadOptions);
        var status = JsonSerializer.Deserialize<DeviceStatus>(
            """{"_id":"66f0a1b2c3d4e5f6a7b8c9d2","identifier":"loop_status_42","device":"loop"}""", UpstreamIdentityJson.ReadOptions);

        (entry!.Id, entry.UpstreamIdentifier).Should().Be(("66f0a1b2c3d4e5f6a7b8c9d0", "dexcom_7f3c2a91"));
        (treatment!.Id, treatment.UpstreamIdentifier).Should().Be(("66f0a1b2c3d4e5f6a7b8c9d1", "syn-3a7c"));
        (status!.Id, status.UpstreamIdentifier).Should().Be(("66f0a1b2c3d4e5f6a7b8c9d2", "loop_status_42"));
        (status.ExtensionData ?? []).Should().NotContainKey("identifier");
    }

    /// <summary>
    /// An upstream keeps the case its uploader sent a uuid in, and a stored record holds it in lower case, so a
    /// pulled <c>identifier</c> holding a uuid names the record in lower case; any other identifier is kept as sent.
    /// </summary>
    [Fact]
    public void A_pulled_identifier_holding_a_uuid_is_read_in_lower_case()
    {
        const string uuid = "4F1C1D2E-3A4B-4C5D-8E6F-7A8B9C0D1E2F";
        var entry = JsonSerializer.Deserialize<Entry>(
            $$"""{"_id":"66f0a1b2c3d4e5f6a7b8c9d0","identifier":"{{uuid}}","sgv":110}""", UpstreamIdentityJson.ReadOptions);
        var status = JsonSerializer.Deserialize<DeviceStatus>(
            $$"""{"_id":"66f0a1b2c3d4e5f6a7b8c9d2","identifier":"{{uuid.Replace("-", "")}}","device":"loop"}""", UpstreamIdentityJson.ReadOptions);
        var treatment = JsonSerializer.Deserialize<Treatment>(
            """{"_id":"66f0a1b2c3d4e5f6a7b8c9d1","identifier":"Syn-3A7C","eventType":"Note"}""", UpstreamIdentityJson.ReadOptions);

        entry!.UpstreamIdentifier.Should().Be(uuid.ToLowerInvariant());
        status!.UpstreamIdentifier.Should().Be(uuid.Replace("-", "").ToLowerInvariant());
        treatment!.UpstreamIdentifier.Should().Be("Syn-3A7C");
    }

    [Fact]
    public void A_pulled_document_without_an_identifier_reads_as_before()
    {
        var entry = JsonSerializer.Deserialize<Entry>("""{"_id":"66f0a1b2c3d4e5f6a7b8c9d0","SGV":"110"}""", UpstreamIdentityJson.ReadOptions);

        entry!.Id.Should().Be("66f0a1b2c3d4e5f6a7b8c9d0");
        entry.UpstreamIdentifier.Should().BeNull();
        entry.Sgv.Should().Be(110);
    }

    /// <summary>
    /// Before this serializer, a treatment went out through the web defaults, whose converter wrote
    /// the coerced id as both <c>_id</c> and <c>identifier</c>. The copies upstream are stored under
    /// that identifier, so a created treatment must keep going out exactly so.
    /// </summary>
    [Theory]
    [InlineData("65a1b2c3d4e5f60718293a4b")]
    [InlineData("syn-3a7c0e9f1b2d4c6e")]
    [InlineData("4f1c1d2e-3a4b-4c5d-8e6f-7a8b9c0d1e2f")]
    [InlineData("0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f")]
    public void A_treatment_is_written_under_the_ids_earlier_write_backs_sent(string id)
    {
        var treatment = new Treatment { Id = id, EventType = "Correction Bolus", Insulin = 1 };

        var sent = JsonSerializer.SerializeToElement(treatment, UpstreamIdentityJson.Options);
        var before = JsonSerializer.SerializeToElement(treatment, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        sent.GetProperty("_id").GetString().Should().Be(before.GetProperty("_id").GetString()).And.Be(MongoObjectId.Coerce(id));
        sent.GetProperty("identifier").GetString().Should().Be(before.GetProperty("identifier").GetString());
    }

    [Fact]
    public void A_treatment_is_written_under_its_legacy_id_rather_than_the_uuid_it_is_served_by()
    {
        var json = JsonSerializer.SerializeToElement(
            new Treatment { Id = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f", LegacyId = "syn-3a7c0e9f1b2d4c6e", EventType = "Note" },
            UpstreamIdentityJson.Options);

        json.GetProperty("_id").GetString().Should().Be(MongoObjectId.Coerce("syn-3a7c0e9f1b2d4c6e"));
        json.GetProperty("identifier").GetString().Should().Be(MongoObjectId.Coerce("syn-3a7c0e9f1b2d4c6e"));
        json.TryGetProperty("legacyId", out _).Should().BeFalse();
    }

    [Fact]
    public void A_treatment_payload_carries_the_ids_it_is_given_and_leaves_out_a_null_one()
    {
        var treatment = new Treatment { Id = "65a1b2c3d4e5f60718293a4b", EventType = "Note", Notes = "kept" };

        var idOnly = UpstreamIdentityJson.Payload(treatment, "66b000000000000000000001", null);
        var identifierOnly = UpstreamIdentityJson.Payload(treatment, null, "syn-3a7c");

        ((string?)idOnly["_id"], idOnly.ContainsKey("identifier"), (string?)idOnly["notes"])
            .Should().Be(("66b000000000000000000001", false, "kept"));
        (identifierOnly.ContainsKey("_id"), (string?)identifierOnly["identifier"]).Should().Be((false, "syn-3a7c"));
    }

    private const string RecordUuid = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
    private static readonly string RecordPrefix = MongoObjectId.FromGuid(Guid.Parse(RecordUuid));

    /// <summary>
    /// Every identifier a released or merged write-back left a treatment's copy under: this release's
    /// coerced key, the record's own uuid prefix (v0.2.4 to v0.2.7 edits and temp basals, main after
    /// #1960), the raw key (v0.0.1 to v0.2.3 creates) and the record's full uuid (v0.0.1 to v0.2.3
    /// edits), most current first and without repeats.
    /// </summary>
    [Theory]
    [InlineData("65a1b2c3d4e5f60718293a4b", new[] { "65a1b2c3d4e5f60718293a4b", "@prefix", RecordUuid })]
    [InlineData("syn-3a7c0e9f1b2d4c6e", new[] { "@coerced", "@prefix", "syn-3a7c0e9f1b2d4c6e", RecordUuid })]
    [InlineData("4F1C1D2E-3A4B-4C5D-8E6F-7A8B9C0D1E2F", new[] { "4f1c1d2e3a4b4c5d8e6f7a8b", "@prefix", "4f1c1d2e-3a4b-4c5d-8e6f-7a8b9c0d1e2f", "4F1C1D2E-3A4B-4C5D-8E6F-7A8B9C0D1E2F", RecordUuid })]
    [InlineData(null, new[] { "@prefix", RecordUuid })]
    public void A_treatment_is_looked_for_under_every_form_a_write_back_sent_it_under(string? legacyId, string[] expected)
    {
        var treatment = new Treatment { Id = legacyId ?? RecordPrefix, LegacyId = legacyId, RecordId = Guid.Parse(RecordUuid), EventType = "Temp Basal" };

        UpstreamIdentityJson.TreatmentWireForms(treatment).Should().Equal(expected.Select(f => f switch
        {
            "@prefix" => RecordPrefix,
            "@coerced" => MongoObjectId.Coerce(legacyId),
            _ => f,
        }));
    }

    [Fact]
    public void A_treatment_with_a_record_and_no_legacy_id_is_not_looked_for_under_its_id_as_it_is()
    {
        var treatment = new Treatment { Id = "key-as-served", RecordId = Guid.Parse(RecordUuid), EventType = "Temp Basal" };

        UpstreamIdentityJson.TreatmentWireForms(treatment).Should().Equal(
            MongoObjectId.Coerce(treatment.Id), RecordPrefix, RecordUuid);
    }

    [Fact]
    public void A_treatment_with_no_record_and_no_legacy_id_is_looked_for_under_its_id_as_it_is()
    {
        var treatment = new Treatment { Id = "key-as-served", EventType = "Temp Basal" };

        UpstreamIdentityJson.TreatmentWireForms(treatment).Should().Equal(
            MongoObjectId.Coerce(treatment.Id), treatment.Id);
    }

    [Fact]
    public void A_status_is_written_with_its_own_key_as_its_identifier()
    {
        var json = JsonSerializer.SerializeToElement(new DeviceStatus { Id = "loop_status_42", Device = "loop" }, UpstreamIdentityJson.Options);

        json.GetProperty("_id").GetString().Should().Be(MongoObjectId.Coerce("loop_status_42"));
        json.GetProperty("identifier").GetString().Should().Be("loop_status_42");
    }

    /// <summary>
    /// A treatment goes upstream with its insulin as <c>insulin</c> alone: an <c>amount</c> beside it would keep
    /// the dose there when an edit upstream removes <c>insulin</c>.
    /// </summary>
    [Theory]
    [InlineData("Correction Bolus")]
    [InlineData("Meal Bolus")]
    [InlineData("Temp Basal")]
    public void A_written_back_treatment_carries_no_amount_and_no_preBolus(string eventType)
    {
        var json = JsonSerializer.SerializeToElement(
            new Treatment { Id = "65a1b2c3d4e5f60718293a4b", EventType = eventType, Insulin = 2, Amount = 2, PreBolus = 15, Carbs = 30 },
            UpstreamIdentityJson.Options);

        json.TryGetProperty("amount", out _).Should().BeFalse();
        json.TryGetProperty("preBolus", out _).Should().BeFalse();
        json.GetProperty("insulin").GetDouble().Should().Be(2);
        json.GetProperty("carbs").GetDouble().Should().Be(30);
    }

    /// <summary>
    /// A pulled treatment's insulin is its <c>insulin</c>. Its <c>amount</c> is read only for a temp basal, where an
    /// uploader such as Loop sends it.
    /// </summary>
    [Theory]
    [InlineData("""{"eventType":"Correction Bolus","amount":2}""", null, null)]
    [InlineData("""{"eventType":"Correction Bolus","insulin":1.5,"amount":2}""", 1.5, 1.5)]
    [InlineData("""{"amount":2}""", null, null)]
    [InlineData("""{"eventType":"Temp Basal","rate":1.2,"duration":30,"amount":0.4}""", 0.4, 0.4)]
    [InlineData("""{"eventType":"TempBasal","rate":1.2,"duration":30,"insulin":0.5,"amount":0.4}""", 0.5, 0.4)]
    public void A_pulled_treatment_reads_amount_as_its_insulin_only_for_a_temp_basal(string document, double? insulin, double? amount)
    {
        var treatment = JsonSerializer.Deserialize<Treatment>(document, UpstreamIdentityJson.ReadOptions)!;

        treatment.Insulin.Should().Be(insulin);
        treatment.Amount.Should().Be(amount);
    }

    /// <summary>
    /// The read applies to treatments alone. The options are resolved here, not shared, so the modifier runs for
    /// this test's reads.
    /// </summary>
    [Fact]
    public void The_strict_read_clears_a_boluss_amount_and_leaves_other_records_alone()
    {
        var options = new JsonSerializerOptions
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { TreatmentWriteBackJson.ReadInsulinAsSent } },
        };

        JsonSerializer.Deserialize<Treatment>("""{"eventType":"Correction Bolus","amount":2}""", options)!
            .Insulin.Should().BeNull();
        JsonSerializer.Deserialize<Entry>("""{"type":"sgv","sgv":120}""", options)!.Sgv.Should().Be(120);
    }
}
