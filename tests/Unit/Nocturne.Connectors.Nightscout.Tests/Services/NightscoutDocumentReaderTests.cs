using System.Text.Json;
using FluentAssertions;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services;

/// <summary>How a Nightscout document is read, for the connector and an import alike.</summary>
public class NightscoutDocumentReaderTests
{
    private const string Key = "65f1a2b3c4d5e6f7a8b9c0d1";
    private const string Minted = "65f1a2b3c4d5e6f7a8b9c0d2";

    private static JsonElement[] Page(params string[] documents) =>
        JsonSerializer.Deserialize<JsonElement[]>($"[{string.Join(',', documents)}]")!;

    private static T ReadOne<T>(string document) where T : class =>
        new NightscoutDocumentReader<T>().Read(Page(document)).Documents.Should().ContainSingle().Subject;

    [Fact]
    public void Numbers_and_booleans_in_strings_and_null_numbers_are_read()
    {
        var treatment = ReadOne<Treatment>(
            $$"""{"_id":"{{Key}}","eventType":"Meal Bolus","insulin":"1.5","carbs":null,"isValid":"false"}""");

        treatment.Insulin.Should().Be(1.5);
        treatment.Carbs.Should().BeNull();
        treatment.IsValid.Should().BeFalse();
    }

    [Fact]
    public void An_identifier_is_kept_beside_the_id_it_differs_from()
    {
        var treatment = ReadOne<Treatment>($$"""{"_id":"{{Minted}}","identifier":"{{Key}}","eventType":"Note"}""");

        (treatment.Id, treatment.UpstreamIdentifier).Should().Be((Minted, Key));
    }

    private const string Uuid = "0194f6a0-7c1e-7d3a-9b2f-5e4d3c2b1a09";
    private const string SentUuid = "0194f6a07c1e7d3a9b2f5e4d";

    [Theory]
    [InlineData(SentUuid, Uuid, Uuid)]
    [InlineData(SentUuid, "0194F6A0-7C1E-7D3A-9B2F-5E4D3C2B1A09", Uuid)]
    [InlineData(Minted, Uuid, Minted)]
    [InlineData(Key, Key, Key)]
    [InlineData(Key, null, Key)]
    public void A_profile_or_food_write_back_sent_is_read_under_its_records_id(string id, string? identifier, string expected)
    {
        var document = JsonSerializer.Serialize(new { _id = id, identifier });

        ReadOne<Food>(document).Id.Should().Be(expected);
        var profile = ReadOne<Profile>(document);
        profile.Id.Should().Be(expected);
        (profile.ExtensionData?.ContainsKey("identifier") ?? false).Should().Be(expected == id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_older_copy_under_the_records_own_id_gives_way_to_the_one_sent(bool sentFirst)
    {
        var sent = $$"""{"_id":"{{SentUuid}}","identifier":"{{Uuid}}","name":"new","defaultProfile":"new"}""";
        var older = $$"""{"_id":"{{Uuid.ToUpperInvariant()}}","name":"old","defaultProfile":"old"}""";
        var other = $$"""{"_id":"{{Key}}","name":"other","defaultProfile":"other"}""";
        var page = sentFirst ? Page(sent, older, other) : Page(other, older, sent);

        new NightscoutDocumentReader<Food>().Read(page).Documents.Select(f => f.Name).Should().BeEquivalentTo("new", "other");
        new NightscoutDocumentReader<Profile>().Read(page).Documents.Select(p => p.DefaultProfile).Should().BeEquivalentTo("new", "other");
    }

    [Theory]
    [InlineData("5")]
    [InlineData("true")]
    [InlineData("null")]
    [InlineData("""{"a":["b"]}""")]
    [InlineData("""["b"]""")]
    public void An_identifier_that_is_not_text_reads_as_none(string identifier)
    {
        var treatment = ReadOne<Treatment>(
            $$"""{"_id":"{{Key}}","identifier":{{identifier}},"eventType":"Carb Correction","carbs":20}""");

        treatment.UpstreamIdentifier.Should().BeNull();
        treatment.Carbs.Should().Be(20, "the fields after it are read");
    }

    [Theory]
    [InlineData("Correction Bolus", null)]
    [InlineData("Temp Basal", 0.8)]
    public void An_amount_with_no_insulin_is_read_on_a_temp_basal_alone(string eventType, double? amount)
    {
        var treatment = ReadOne<Treatment>($$"""{"_id":"{{Key}}","eventType":"{{eventType}}","amount":0.8}""");

        treatment.Amount.Should().Be(amount);
        if (amount is null)
            treatment.Insulin.Should().BeNull();
    }

    [Fact]
    public void An_explicit_insulin_of_zero_is_read_as_zero() =>
        ReadOne<Treatment>($$"""{"_id":"{{Key}}","eventType":"Correction Bolus","insulin":0}""").Insulin.Should().Be(0);

    [Theory]
    [InlineData("Correction Bolus", "\"amount\":2", true)]
    [InlineData("Correction Bolus", "\"amount\":\"2\"", true)]
    [InlineData("Correction Bolus", "\"insulin\":null,\"amount\":2", true)]
    [InlineData("Correction Bolus", "\"insulin\":\"2,5\"", true)]
    [InlineData("Correction Bolus", "\"insulin\":{\"units\":2}", true)]
    [InlineData("Correction Bolus", "\"insulin\":[2]", true)]
    [InlineData("Correction Bolus", "\"insulin\":2,\"amount\":2", false)]
    [InlineData("Correction Bolus", "\"insulin\":0,\"amount\":2", false)]
    [InlineData("Correction Bolus", "\"amount\":0", false)]
    [InlineData("Correction Bolus", "\"insulin\":null", false)]
    [InlineData("Correction Bolus", "\"insulin\":\"\"", false)]
    [InlineData("Correction Bolus", "\"carbs\":20", false)]
    [InlineData("Temp Basal", "\"amount\":0.8", false)]
    [InlineData("Temp Basal", "\"insulin\":\"0,4\",\"rate\":0.8,\"duration\":30", false)]
    [InlineData("Temp Basal", "\"insulin\":\"0,4\",\"absolute\":0,\"duration\":30", false)]
    [InlineData("Temp Basal", "\"insulin\":\"0,4\",\"percent\":-50,\"duration\":30", false)]
    [InlineData("Temp Basal", "\"insulin\":\"0,4\",\"duration\":30", true)]
    public void Insulin_the_document_holds_and_the_treatment_does_not_is_marked(string eventType, string fields, bool notTaken) =>
        ReadOne<Treatment>($$"""{"_id":"{{Key}}","eventType":"{{eventType}}",{{fields}}}""")
            .UnreadDoses.HasFlag(UnreadDoses.Insulin).Should().Be(notTaken);

    [Fact]
    public void A_dose_that_cannot_be_read_is_kept_as_it_was_sent() =>
        ReadOne<Treatment>($$"""{"_id":"{{Key}}","eventType":"Correction Bolus","insulin":"2,5U"}""")
            .UnreadDosesAsSent.Should().ContainKey("insulin").WhoseValue.GetString().Should().Be("2,5U");

    [Theory]
    [InlineData("Carb Correction", "\"carbs\":\"20 g\"", UnreadDoses.Carbs)]
    [InlineData("Meal Bolus", "\"insulin\":\"2,5\",\"carbs\":[20]", UnreadDoses.Insulin | UnreadDoses.Carbs)]
    [InlineData("Carb Correction", "\"carbs\":\"20\"", UnreadDoses.None)]
    [InlineData("Carb Correction", "\"carbs\":null", UnreadDoses.None)]
    [InlineData("Carb Correction", "\"carbs\":\" \"", UnreadDoses.None)]
    [InlineData("Carb Correction", "\"notes\":\"a\"", UnreadDoses.None)]
    [InlineData("Temp Basal", "\"rate\":\"0,8\"", UnreadDoses.Rate)]
    [InlineData("Temp Basal", "\"absolute\":{\"rate\":0.8}", UnreadDoses.Rate)]
    [InlineData("Temp Basal", "\"absolute\":\"0,8\",\"rate\":0.8", UnreadDoses.Rate)]
    [InlineData("Temp Basal", "\"absolute\":0.8,\"rate\":\"0,8\"", UnreadDoses.None)]
    [InlineData("Temp Basal", "\"percent\":-50,\"rate\":\"0,8\"", UnreadDoses.None)]
    [InlineData("Temp Basal", "\"percent\":\"-50 %\",\"duration\":30", UnreadDoses.Rate)]
    [InlineData("Temp Basal", "\"percent\":\"-50 %\",\"rate\":0.8", UnreadDoses.None)]
    [InlineData("Temp Basal", "\"percent\":\"-50 %\",\"rate\":\"0,8\"", UnreadDoses.Rate)]
    [InlineData("Temp Basal", "\"percent\":\"-50 %\",\"absolute\":0.8", UnreadDoses.None)]
    [InlineData("Temp Basal", "\"percent\":\"\"", UnreadDoses.None)]
    [InlineData("Temp Basal", "\"rate\":\"0,8\",\"duration\":0", UnreadDoses.None)]
    [InlineData("Temp Basal", "\"rate\":\"0,8\",\"duration\":0,\"durationInMilliseconds\":20000", UnreadDoses.Rate)]
    [InlineData("Temp Basal", "\"rate\":\"0,8\",\"duration\":\"30 min\"", UnreadDoses.Rate)]
    [InlineData("Temp Basal", "\"absolute\":0.8,\"duration\":\"30 min\"", UnreadDoses.Rate)]
    [InlineData("Temp Basal", "\"percent\":-50,\"duration\":\"30 min\"", UnreadDoses.Rate)]
    [InlineData("Temp Basal", "\"absolute\":0.8,\"duration\":\"30 min\",\"durationInMilliseconds\":1800000", UnreadDoses.None)]
    [InlineData("Temp Basal", "\"absolute\":0.8,\"duration\":\"30\"", UnreadDoses.None)]
    [InlineData("Temp Basal", "\"absolute\":0.8,\"duration\":\"\"", UnreadDoses.None)]
    [InlineData("Temp Basal", "\"rate\":\"\"", UnreadDoses.None)]
    [InlineData("Temp Basal", "\"duration\":30", UnreadDoses.None)]
    [InlineData("Note", "\"rate\":\"0,8\"", UnreadDoses.None)]
    [InlineData("Combo Bolus", "\"relative\":1,\"enteredinsulin\":1.5,\"duration\":90", UnreadDoses.None)]
    [InlineData("Combo Bolus", "\"relative\":1,\"enteredinsulin\":1.5,\"duration\":\"90 min\"", UnreadDoses.Rate)]
    [InlineData("Combo Bolus", "\"insulin\":1,\"duration\":\"90 min\"", UnreadDoses.None)]
    [InlineData("Combo Bolus", "\"insulin\":1,\"relative\":0,\"enteredinsulin\":1,\"splitExt\":0,\"duration\":0", UnreadDoses.None)]
    public void A_dose_that_is_there_and_cannot_be_read_is_told_from_one_that_is_not_there(string eventType, string fields, UnreadDoses unread) =>
        ReadOne<Treatment>($$"""{"_id":"{{Key}}","eventType":"{{eventType}}",{{fields}}}""").UnreadDoses.Should().Be(unread);

    [Fact]
    public void An_entry_takes_the_value_nightscout_shows() =>
        ReadOne<Entry>($$"""{"_id":"{{Key}}","type":"sgv","date":1770000000000,"sgv":150,"mgdl":120}""").Mgdl.Should().Be(150);

    [Fact]
    public void One_unreadable_document_costs_no_other_and_names_where_it_sat()
    {
        var page = new NightscoutDocumentReader<Treatment>().Read(Page(
            $$"""{"_id":"{{Key}}","eventType":"Note"}""",
            "null",
            """{"_id":"broken","boluscalc":"private words"}""",
            """{"_id":{"a":1},"eventType":"Note"}""",
            """{"boluscalc":"private words"}"""));

        page.Documents.Select(t => t.Id).Should().Equal(Key);
        page.Unreadable.Should().Equal(
            new UnreadableDocument(1, null, null),
            new UnreadableDocument(2, "\"broken\"", "$.boluscalc"),
            new UnreadableDocument(3, """{"a":1}""", "$._id"),
            new UnreadableDocument(4, null, "$.boluscalc"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void In_one_page_the_id_copy_applies_and_the_identifier_copy_does_not_in_either_order(bool idCopyFirst)
    {
        string[] pair = [$$"""{"_id":"{{Key}}","eventType":"Note"}""", $$"""{"_id":"{{Minted}}","identifier":"{{Key}}","eventType":"Note"}"""];
        var reader = new NightscoutDocumentReader<Treatment>();

        var page = reader.Read(Page(idCopyFirst ? pair : [pair[1], pair[0]]));

        page.Documents.Where(reader.Applies).Select(t => t.Id).Should().Equal(Key);
    }

    [Fact]
    public void An_id_copy_served_on_an_earlier_page_leaves_the_identifier_copy_out()
    {
        var reader = new NightscoutDocumentReader<Treatment>();
        reader.Read(Page($$"""{"_id":"{{Key}}","eventType":"Note"}"""));

        var later = reader.Read(Page($$"""{"_id":"{{Minted}}","identifier":"{{Key}}","eventType":"Note"}"""));

        reader.Applies(later.Documents.Single()).Should().BeFalse();
    }

    [Fact]
    public void An_identifier_copy_served_before_the_id_copy_applies_until_that_copy_is_served()
    {
        var reader = new NightscoutDocumentReader<Treatment>();
        var copy = reader.Read(Page($$"""{"_id":"{{Minted}}","identifier":"{{Key}}","eventType":"Note"}""")).Documents.Single();

        reader.Applies(copy).Should().BeTrue();

        reader.Read(Page($$"""{"_id":"{{Key}}","eventType":"Note"}"""));
        reader.Applies(copy).Should().BeFalse();
    }

    [Fact]
    public void A_copy_awaits_the_record_it_names_until_that_record_is_served_or_known_to_be_held()
    {
        var reader = new NightscoutDocumentReader<Treatment>();
        var documents = reader.Read(Page(
            $$"""{"_id":"{{Minted}}","identifier":"{{Key}}","eventType":"Note"}""",
            """{"_id":"65f1a2b3c4d5e6f7a8b9c0d3","identifier":"65f1a2b3c4d5e6f7a8b9c0d3","eventType":"Note"}""",
            """{"_id":"65f1a2b3c4d5e6f7a8b9c0d4","eventType":"Note"}""")).Documents;

        documents.Select(reader.AwaitedRecord).Should().Equal(Key, null, null);

        reader.Serve(Key);

        reader.AwaitedRecord(documents[0]).Should().BeNull();
        reader.Applies(documents[0]).Should().BeFalse();
    }

    [Fact]
    public void A_record_the_caller_turns_away_is_read_and_does_not_count_as_served()
    {
        var reader = new NightscoutDocumentReader<Treatment>();

        var page = reader.Read(
            Page($$"""{"_id":"{{Key}}","eventType":"Note"}""", $$"""{"_id":"{{Minted}}","identifier":"{{Key}}","eventType":"Note"}"""),
            takes: d => d.Id != Key);

        page.Documents.Select(d => d.Id).Should().Equal(Key, Minted);
        reader.Applies(page.Documents[1]).Should().BeTrue();
        reader.AwaitedRecord(page.Documents[1]).Should().Be(Key);
    }

    [Fact]
    public void The_id_of_an_unreadable_document_counts_as_served()
    {
        var reader = new NightscoutDocumentReader<Treatment>();

        var page = reader.Read(Page(
            $$"""{"_id":"{{Key}}","boluscalc":[]}""", $$"""{"_id":"{{Minted}}","identifier":"{{Key}}","eventType":"Note"}"""),
            takes: d => d.Id != Key);

        reader.Applies(page.Documents.Single()).Should().BeFalse();
    }
}
