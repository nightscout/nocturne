using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Legacy.Socket;

namespace Nocturne.API.Tests.Services.Legacy.Socket;

[Trait("Category", "Unit")]
public class LegacySocketWriteServiceTests
{
    private static readonly LegacySocketPermissions Reads = new(Read: true, Write: true, WriteTreatment: true);
    private static readonly LegacySocketPermissions WritesOnly = new(Read: false, Write: true, WriteTreatment: true);

    private readonly FakeCollection _treatments = new(LegacySocketConditions.Treatments);
    private readonly FakeCollection _food = new("food");
    private readonly LegacySocketWriteService _service;

    public LegacySocketWriteServiceTests()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 3, 4, 5, 6, 789, TimeSpan.Zero));
        _service = new LegacySocketWriteService(
            [_treatments, _food], new DocumentProcessingService(clock, NullLogger<DocumentProcessingService>.Instance),
            clock, NullLogger<LegacySocketWriteService>.Instance);
    }

    private Task<JsonNode> Handle(
        LegacySocketEvent socketEvent, string message, LegacySocketPermissions? permissions = null, bool authorized = true) =>
        _service.HandleAsync(
            socketEvent, JsonDocument.Parse(message).RootElement, authorized, permissions ?? Reads, CancellationToken.None);

    [Fact]
    public async Task A_refusal_is_answered_as_the_result_and_writes_nothing()
    {
        var answer = await Handle(LegacySocketEvent.DbAdd, """{"collection":"treatments","data":{}}""", authorized: false);

        answer.ToJsonString().Should().Be("""{"result":"Not authorized"}""");
        _treatments.Added.Should().BeEmpty();
    }

    [Fact]
    public async Task DbAdd_gives_a_treatment_upstreams_event_type_and_time_when_it_has_none()
    {
        await Handle(LegacySocketEvent.DbAdd, """{"collection":"treatments","data":{"insulin":1}}""");

        var added = _treatments.Added.Single();
        added["eventType"]!.GetValue<string>().Should().Be("<none>");
        added["created_at"]!.GetValue<string>().Should().Be("2026-12-03T04:05:06.789Z");
    }

    [Fact]
    public async Task DbAdd_gives_other_documents_only_the_time_and_keeps_a_sent_one()
    {
        await Handle(LegacySocketEvent.DbAdd, """{"collection":"food","data":[{"name":"Toast"},{"created_at":"2026-01-01"}]}""");

        _food.Added.Select(document => document.ToJsonString()).Should().Equal(
            """{"name":"Toast","created_at":"2026-12-03T04:05:06.789Z"}""",
            """{"created_at":"2026-01-01"}""");
    }

    [Fact]
    public async Task DbAdd_leaves_a_time_sent_as_null_to_the_documents_other_times()
    {
        await Handle(LegacySocketEvent.DbAdd, """{"collection":"food","data":{"created_at":null,"mills":5}}""");

        _food.Added.Should().ContainSingle().Which.ToJsonString().Should().Be("""{"created_at":null,"mills":5}""");
    }

    [Fact]
    public async Task DbAdd_answers_a_stored_document_with_what_was_sent_and_the_ids_and_times_the_server_gave_it()
    {
        _treatments.Answer = document =>
        [
            new LegacySocketStored(
                JsonNode.Parse("""{"_id":"abc","eventType":"Note","notes":"served","srvCreated":1,"srvModified":2,"mills":3}""")!.AsObject(),
                Written: true),
        ];

        var answer = await Handle(LegacySocketEvent.DbAdd, """{"collection":"treatments","data":{"eventType":"Note","notes":"sent"}}""");

        answer.ToJsonString().Should().Be(
            """[{"eventType":"Note","notes":"sent","created_at":"2026-12-03T04:05:06.789Z","_id":"abc","srvCreated":1,"srvModified":2}]""");
    }

    [Fact]
    public async Task DbAdd_answers_a_match_with_the_stored_document_to_a_socket_that_reads()
    {
        _treatments.Answer = _ => [new LegacySocketStored(JsonNode.Parse("""{"_id":"abc","notes":"stored"}""")!.AsObject(), Written: false)];

        var answer = await Handle(LegacySocketEvent.DbAdd, """{"collection":"treatments","data":{"eventType":"Note"}}""");

        answer.ToJsonString().Should().Be("""[{"_id":"abc","notes":"stored"}]""");
    }

    [Fact]
    public async Task DbAdd_neither_stores_nor_answers_the_credentials_of_a_document()
    {
        const string sent = """{"collection":"food","data":[{"created_at":"2026-01-01","secret":"s","token":"t","kept":1},{"created_at":"2026-01-02","token":"t"}]}""";

        (await Handle(LegacySocketEvent.DbAdd, sent)).ToJsonString().Should().NotContainAny("secret", "token");
        _food.Added.Select(document => document.ToJsonString()).Should().Equal(
            """{"created_at":"2026-01-01","kept":1}""", """{"created_at":"2026-01-02"}""");

        _food.Answer = _ => [new LegacySocketStored(JsonNode.Parse("""{"_id":"abc","secret":"s","token":"t"}""")!.AsObject(), Written: false)];
        (await Handle(LegacySocketEvent.DbAdd, """{"collection":"food","data":{"name":"Toast"}}"""))
            .ToJsonString().Should().Be("""[{"_id":"abc"}]""");
    }

    [Fact]
    public async Task DbAdd_answers_a_match_with_only_the_stored_id_to_a_socket_that_may_not_read()
    {
        _treatments.Answer = _ => [new LegacySocketStored(JsonNode.Parse("""{"_id":"abc","notes":"stored","srvCreated":1,"srvModified":2}""")!.AsObject(), Written: false)];

        var answer = await Handle(
            LegacySocketEvent.DbAdd, """{"collection":"treatments","data":{"eventType":"Note"}}""", WritesOnly);

        answer.ToJsonString().Should().Be(
            """[{"eventType":"Note","created_at":"2026-12-03T04:05:06.789Z","_id":"abc"}]""");
    }

    [Fact]
    public async Task DbAdd_leaves_out_a_document_that_stored_nothing_or_could_not_be_read()
    {
        var calls = 0;
        _treatments.Answer = document => ++calls switch
        {
            1 => [],
            2 => throw new JsonException("unreadable"),
            _ => [new LegacySocketStored(document, Written: true)],
        };

        var answer = await Handle(
            LegacySocketEvent.DbAdd,
            """{"collection":"treatments","data":[{"eventType":"A"},{"eventType":"B"},{"eventType":"C","_id":"c"}]}""");

        answer.AsArray().Select(item => item!["eventType"]!.GetValue<string>()).Should().Equal("C");
    }

    [Fact]
    public async Task DbUpdate_of_an_id_that_names_nothing_succeeds_and_writes_nothing()
    {
        var answer = await Handle(LegacySocketEvent.DbUpdate, """{"collection":"food","_id":"none","data":{"name":"x"}}""");

        answer.ToJsonString().Should().Be("""{"result":"success"}""");
        _food.Changed.Should().BeEmpty();
    }

    [Fact]
    public async Task DbUpdate_sets_the_fields_on_the_stored_document_without_its_computed_mills()
    {
        _food.Stored["a"] = """{"_id":"a","name":"Toast","mills":5,"portion":{"size":1}}""";

        var answer = await Handle(
            LegacySocketEvent.DbUpdate, """{"collection":"food","_id":"a","data":{"name":"Rye","portion.unit":"g"}}""");

        answer.ToJsonString().Should().Be("""{"result":"success"}""");
        _food.Changed.Should().ContainSingle().Which.Should().Be(
            ("a", """{"name":"Rye","portion":{"size":1,"unit":"g"}}""", ""));
    }

    [Fact]
    public async Task DbUpdate_of_a_document_marked_valid_changes_it()
    {
        _food.Stored["a"] = """{"_id":"a","name":"Toast","isValid":true}""";

        await Handle(LegacySocketEvent.DbUpdate, """{"collection":"food","_id":"a","data":{"name":"Rye"}}""");

        _food.Changed.Should().ContainSingle();
        _food.Removed.Should().BeEmpty();
    }

    [Fact]
    public async Task DbUpdate_that_marks_the_document_invalid_removes_it()
    {
        _treatments.Stored["a"] = """{"_id":"a","eventType":"Note"}""";

        var answer = await Handle(LegacySocketEvent.DbUpdate, """{"collection":"treatments","_id":"a","data":{"isValid":false}}""");

        answer.ToJsonString().Should().Be("""{"result":"success"}""");
        _treatments.Removed.Should().Equal("a");
        _treatments.Changed.Should().BeEmpty();
    }

    [Fact]
    public async Task DbUpdate_that_marks_the_document_invalid_in_another_case_removes_it()
    {
        _treatments.Stored["a"] = """{"_id":"a","eventType":"Note"}""";

        var answer = await Handle(LegacySocketEvent.DbUpdate, """{"collection":"treatments","_id":"a","data":{"IsValid":false}}""");

        answer.ToJsonString().Should().Be("""{"result":"success"}""");
        _treatments.Removed.Should().Equal("a");
        _treatments.Changed.Should().BeEmpty();
    }

    [Fact]
    public async Task DbUpdate_through_a_field_that_is_not_an_object_is_unable_to_process()
    {
        _food.Stored["a"] = """{"_id":"a","name":"Toast"}""";

        var answer = await Handle(LegacySocketEvent.DbUpdate, """{"collection":"food","_id":"a","data":{"name.en":"Rye"}}""");

        answer.ToJsonString().Should().Be("""{"result":"Unable to process update"}""");
        _food.Changed.Should().BeEmpty();
    }

    [Fact]
    public async Task DbUpdate_the_collection_cannot_read_is_unable_to_process()
    {
        _food.Stored["a"] = """{"_id":"a","name":"Toast"}""";
        _food.ReplaceThrows = true;

        var answer = await Handle(LegacySocketEvent.DbUpdate, """{"collection":"food","_id":"a","data":{"name":"Rye"}}""");

        answer.ToJsonString().Should().Be("""{"result":"Unable to process update"}""");
    }

    [Fact]
    public async Task DbUpdate_the_domain_refuses_with_an_argument_error_is_unable_to_process()
    {
        _food.Stored["a"] = """{"_id":"a","name":"Toast"}""";
        _food.ReplaceRefusesWithArgument = true;

        var answer = await Handle(LegacySocketEvent.DbUpdate, """{"collection":"food","_id":"a","data":{"name":"Rye"}}""");

        answer.ToJsonString().Should().Be("""{"result":"Unable to process update"}""");
    }

    [Fact]
    public async Task DbUpdate_the_domain_refuses_is_unable_to_process()
    {
        _treatments.Stored["a"] = """{"_id":"a","eventType":"Note"}""";
        _treatments.ReplaceRefused = true;

        var answer = await Handle(LegacySocketEvent.DbUpdate, """{"collection":"treatments","_id":"a","data":{"notes":"x"}}""");

        answer.ToJsonString().Should().Be("""{"result":"Unable to process update"}""");
    }

    [Fact]
    public async Task DbUpdateUnset_removes_the_named_fields()
    {
        _food.Stored["a"] = """{"_id":"a","name":"Toast","notes":"x","srvModified":1}""";

        var answer = await Handle(
            LegacySocketEvent.DbUpdateUnset, """{"collection":"food","_id":"a","data":{"notes":1,"srvModified":1}}""");

        answer.ToJsonString().Should().Be("""{"result":"success"}""");
        _food.Changed.Should().ContainSingle().Which.Should().Be(("a", "{}", "notes"));
    }

    [Fact]
    public async Task DbRemove_removes_the_document_and_succeeds()
    {
        var answer = await Handle(LegacySocketEvent.DbRemove, """{"collection":"treatments","_id":12}""");

        answer.ToJsonString().Should().Be("""{"result":"success"}""");
        _treatments.Removed.Should().Equal("12");
    }

    [Fact]
    public async Task DbAdd_of_a_document_the_collection_refuses_stores_the_rest_of_the_message()
    {
        var scopes = new HashSet<string> { "glucose.readwrite" };
        _food.Permits = (_, document) => document!["name"]!.GetValue<string>() != "refused";

        _food.Answer = document => [new LegacySocketStored((JsonObject)document.DeepClone(), Written: true)];

        var answer = await Handle(
            LegacySocketEvent.DbAdd, """{"collection":"food","data":[{"name":"kept"},{"name":"refused"},{"name":"also kept"}]}""",
            Reads with { WriteScopes = scopes });

        answer.AsArray().Select(stored => stored!["name"]!.GetValue<string>()).Should().Equal("kept", "also kept");
        _food.Added.Select(document => document["name"]!.GetValue<string>()).Should().Equal("kept", "also kept");
        _food.Asked.Should().AllSatisfy(asked => asked.Should().Match<(string? Id, string? Document, IReadOnlySet<string> Scopes)>(
            a => a.Id == null && ReferenceEquals(a.Scopes, scopes)));
    }

    [Theory]
    [InlineData("""{"name":"refused"}""")]
    [InlineData("""[{"name":"refused"},{"name":"refused"}]""")]
    public async Task DbAdd_of_nothing_the_collection_permits_is_not_permitted(string data)
    {
        _food.Permits = (_, _) => false;

        var answer = await Handle(LegacySocketEvent.DbAdd, $$"""{"collection":"food","data":{{data}}}""");

        answer.ToJsonString().Should().Be("""{"result":"Not permitted"}""");
        _food.Added.Should().BeEmpty();
    }

    [Fact]
    public async Task DbUpdate_the_collection_refuses_is_not_permitted_and_saves_nothing()
    {
        _food.Stored["a"] = """{"_id":"a","name":"Toast"}""";
        _food.Permits = (_, _) => false;

        var answer = await Handle(LegacySocketEvent.DbUpdate, """{"collection":"food","_id":"a","data":{"name":"Jam"}}""");

        answer.ToJsonString().Should().Be("""{"result":"Not permitted"}""");
        _food.Changed.Should().BeEmpty();
        _food.Asked.Should().ContainSingle().Which.Should().Match<(string? Id, string? Document, IReadOnlySet<string> Scopes)>(
            a => a.Id == "a" && a.Document == """{"_id":"a","name":"Jam"}""");
    }

    [Theory]
    [InlineData(LegacySocketEvent.DbRemove, """{"collection":"food","_id":"a"}""")]
    [InlineData(LegacySocketEvent.DbUpdate, """{"collection":"food","_id":"a","data":{"isValid":false}}""")]
    public async Task A_removal_is_asked_as_one_and_not_made_when_refused(LegacySocketEvent socketEvent, string message)
    {
        _food.Stored["a"] = """{"_id":"a","name":"Toast"}""";
        _food.Permits = (_, document) => document is not null;

        var answer = await Handle(socketEvent, message);

        answer.ToJsonString().Should().Be("""{"result":"Not permitted"}""");
        _food.Removed.Should().BeEmpty();
        _food.Asked.Should().ContainSingle().Which.Document.Should().BeNull();
    }

    [Fact]
    public async Task A_document_the_permission_check_cannot_read_is_left_to_the_write()
    {
        _food.Permits = (_, _) => throw new JsonException("unreadable");

        await Handle(LegacySocketEvent.DbAdd, """{"collection":"food","data":{"name":"Toast"}}""");

        _food.Added.Should().ContainSingle();
    }

    [Theory]
    [InlineData(LegacySocketEvent.DbUpdate, """{"_id":"b"}""")]
    [InlineData(LegacySocketEvent.DbUpdate, """{"_id.x":1}""")]
    [InlineData(LegacySocketEvent.DbUpdateUnset, """{"_id":1}""")]
    public async Task An_update_that_changes_the_id_is_unable_to_process(LegacySocketEvent socketEvent, string data)
    {
        _food.Stored["a"] = """{"_id":"a","name":"Toast"}""";

        var answer = await Handle(socketEvent, $$"""{"collection":"food","_id":"a","data":{{data}}}""");

        answer.ToJsonString().Should().Be("""{"result":"Unable to process update"}""");
        _food.Changed.Should().BeEmpty();
    }

    [Theory]
    [InlineData(LegacySocketEvent.DbUpdate, """{"$set":{"name":"Rye"}}""", false)]
    [InlineData(LegacySocketEvent.DbUpdate, """{"$set":{"name":"Rye"},"name":"Jam"}""", false)]
    [InlineData(LegacySocketEvent.DbUpdate, """{"name":"Jam","tags.$":1}""", false)]
    [InlineData(LegacySocketEvent.DbUpdate, """{"tags.$x":1}""", true)]
    [InlineData(LegacySocketEvent.DbUpdate, """{"tags.$[]":1}""", false)]
    [InlineData(LegacySocketEvent.DbUpdate, """{"tags.$[x]":1}""", false)]
    [InlineData(LegacySocketEvent.DbUpdate, """{"tags":{"$x":1}}""", true)]
    [InlineData(LegacySocketEvent.DbUpdate, """{"a$b":1}""", true)]
    [InlineData(LegacySocketEvent.DbUpdateUnset, """{"$set":1}""", true)]
    [InlineData(LegacySocketEvent.DbUpdateUnset, """{"tags.$":1}""", false)]
    public async Task An_update_by_an_operator_is_answered_as_MongoDB_takes_it(
        LegacySocketEvent socketEvent, string data, bool processed)
    {
        _food.Stored["a"] = """{"_id":"a","name":"Toast","tags":{}}""";

        var answer = await Handle(socketEvent, $$"""{"collection":"food","_id":"a","data":{{data}}}""");
        var missing = await Handle(socketEvent, $$"""{"collection":"food","_id":"none","data":{{data}}}""");

        answer.ToJsonString().Should().Be(processed ? """{"result":"success"}""" : """{"result":"Unable to process update"}""");
        _food.Changed.Should().HaveCount(processed ? 1 : 0);
        missing.ToJsonString().Should().Be("""{"result":"success"}""");
    }

    [Theory]
    [InlineData("a")]
    [InlineData("none")]
    public async Task An_update_of_a_path_with_an_empty_part_is_unable_to_process(string id)
    {
        _food.Stored["a"] = """{"_id":"a","name":"Toast"}""";

        foreach (var path in new[] { "", "o.", ".o", "o..b" })
        {
            foreach (var socketEvent in new[] { LegacySocketEvent.DbUpdate, LegacySocketEvent.DbUpdateUnset })
            {
                (await Handle(socketEvent, $$$"""{"collection":"food","_id":"{{{id}}}","data":{"{{{path}}}":1}}"""))
                    .ToJsonString().Should().Be("""{"result":"Unable to process update"}""");
            }
        }

        _food.Changed.Should().BeEmpty();
    }

    [Fact]
    public async Task DbAdd_stores_and_answers_the_text_without_its_scripts_in_the_order_it_was_sent()
    {
        _food.Answer = document => [new LegacySocketStored(new JsonObject { ["_id"] = "a" }, Written: true)];

        var answer = await Handle(
            LegacySocketEvent.DbAdd,
            """{"collection":"food","data":{"name":"<script>x</script><b>hi</b>","n":1,"deep":{"t":["<script>x</script>y"]},"created_at":"2026-01-01"}}""");

        const string stored = """{"name":"<b>hi</b>","n":1,"deep":{"t":["y"]},"created_at":"2026-01-01"}""";
        JsonNode.DeepEquals(_food.Added.Single(), JsonNode.Parse(stored)).Should().BeTrue();
        _food.Added.Single().Select(field => field.Key).Should().Equal("name", "n", "deep", "created_at");
        var acked = answer.AsArray().Single()!.AsObject();
        acked.Remove("_id");
        JsonNode.DeepEquals(acked, JsonNode.Parse(stored)).Should().BeTrue(acked.ToJsonString());
    }

    [Fact]
    public async Task An_update_that_sets_the_id_it_already_has_succeeds()
    {
        _food.Stored["a"] = """{"_id":"a","name":"Toast"}""";

        var answer = await Handle(LegacySocketEvent.DbUpdate, """{"collection":"food","_id":"a","data":{"_id":"a","name":"Jam"}}""");

        answer.ToJsonString().Should().Be("""{"result":"success"}""");
        _food.Changed.Should().ContainSingle();
    }

    private sealed class FakeCollection(string name) : ILegacySocketCollection
    {
        public string Name => name;

        public string WireName(string key) =>
            key.Equals("isValid", StringComparison.OrdinalIgnoreCase) ? "isValid" : key;

        public Dictionary<string, string> Stored { get; } = [];
        public List<JsonObject> Added { get; } = [];
        public List<(string Id, string Set, string Unset)> Changed { get; } = [];
        public List<string> Removed { get; } = [];
        public Func<JsonObject, IReadOnlyList<LegacySocketStored>> Answer { get; set; } = _ => [];
        public bool ReplaceThrows { get; set; }
        public bool ReplaceRefusesWithArgument { get; set; }
        public bool ReplaceRefused { get; set; }
        public Func<string?, JsonObject?, bool> Permits { get; set; } = (_, _) => true;
        public List<(string? Id, string? Document, IReadOnlySet<string> Scopes)> Asked { get; } = [];

        bool ILegacySocketCollection.Permits(JsonObject? document, IReadOnlySet<string> writeScopes) =>
            Ask(null, document, writeScopes);

        private bool Ask(string? id, JsonObject? document, IReadOnlySet<string> writeScopes)
        {
            Asked.Add((id, document?.ToJsonString(), writeScopes));
            return Permits(id, document);
        }

        public Task<ILegacySocketDocument?> FindAsync(string id, CancellationToken cancellationToken) =>
            Task.FromResult<ILegacySocketDocument?>(
                Stored.TryGetValue(id, out var json) ? new Found(this, id, JsonNode.Parse(json)!.AsObject()) : null);

        public Task<IReadOnlyList<LegacySocketStored>> AddAsync(JsonObject document, CancellationToken cancellationToken)
        {
            Added.Add((JsonObject)document.DeepClone());
            return Task.FromResult(Answer(document));
        }

        private Task<bool> ChangeAsync(string id, JsonObject set, IReadOnlyCollection<string> unset)
        {
            if (ReplaceRefusesWithArgument)
                throw new ArgumentException("not stored");
            if (ReplaceThrows)
                throw new JsonException("unreadable");
            if (ReplaceRefused)
                return Task.FromResult(false);
            Changed.Add((id, set.ToJsonString(), string.Join(',', unset)));
            return Task.FromResult(true);
        }

        public Task RemoveAsync(string id, CancellationToken cancellationToken)
        {
            Removed.Add(id);
            return Task.CompletedTask;
        }

        private sealed class Found(FakeCollection collection, string id, JsonObject body) : ILegacySocketDocument
        {
            public JsonObject Body => body;

            public bool Permits(JsonObject? document, IReadOnlySet<string> writeScopes) =>
                collection.Ask(id, document, writeScopes);

            public Task<bool> ChangeAsync(
                JsonObject set, IReadOnlyCollection<string> unset, CancellationToken cancellationToken) =>
                collection.ChangeAsync(id, set, unset);

            public Task RemoveAsync(CancellationToken cancellationToken) => collection.RemoveAsync(id, cancellationToken);
        }
    }
}
