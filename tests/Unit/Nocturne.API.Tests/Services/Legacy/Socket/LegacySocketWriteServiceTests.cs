using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Legacy.Socket;
using Xunit;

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
            [_treatments, _food], clock, NullLogger<LegacySocketWriteService>.Instance);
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
    public async Task DbAdd_answers_a_match_with_only_the_stored_id_to_a_socket_that_may_not_read()
    {
        _treatments.Answer = _ => [new LegacySocketStored(JsonNode.Parse("""{"_id":"abc","notes":"stored"}""")!.AsObject(), Written: false)];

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
        _food.Replaced.Should().BeEmpty();
    }

    [Fact]
    public async Task DbUpdate_sets_the_fields_on_the_stored_document_without_its_computed_mills()
    {
        _food.Stored["a"] = """{"_id":"a","name":"Toast","mills":5,"portion":{"size":1}}""";

        var answer = await Handle(
            LegacySocketEvent.DbUpdate, """{"collection":"food","_id":"a","data":{"name":"Rye","portion.unit":"g"}}""");

        answer.ToJsonString().Should().Be("""{"result":"success"}""");
        _food.Replaced.Should().ContainSingle().Which.Should().Be(
            ("a", """{"_id":"a","name":"Rye","portion":{"size":1,"unit":"g"}}"""));
    }

    [Fact]
    public async Task DbUpdate_that_marks_the_document_invalid_removes_it()
    {
        _treatments.Stored["a"] = """{"_id":"a","eventType":"Note"}""";

        var answer = await Handle(LegacySocketEvent.DbUpdate, """{"collection":"treatments","_id":"a","data":{"isValid":false}}""");

        answer.ToJsonString().Should().Be("""{"result":"success"}""");
        _treatments.Removed.Should().Equal("a");
        _treatments.Replaced.Should().BeEmpty();
    }

    [Fact]
    public async Task DbUpdate_through_a_field_that_is_not_an_object_is_unable_to_process()
    {
        _food.Stored["a"] = """{"_id":"a","name":"Toast"}""";

        var answer = await Handle(LegacySocketEvent.DbUpdate, """{"collection":"food","_id":"a","data":{"name.en":"Rye"}}""");

        answer.ToJsonString().Should().Be("""{"result":"Unable to process update"}""");
        _food.Replaced.Should().BeEmpty();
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
        _food.Replaced.Should().ContainSingle().Which.Should().Be(("a", """{"_id":"a","name":"Toast","srvModified":1}"""));
    }

    [Fact]
    public async Task DbRemove_removes_the_document_and_succeeds()
    {
        var answer = await Handle(LegacySocketEvent.DbRemove, """{"collection":"treatments","_id":12}""");

        answer.ToJsonString().Should().Be("""{"result":"success"}""");
        _treatments.Removed.Should().Equal("12");
    }

    private sealed class FakeCollection(string name) : ILegacySocketCollection
    {
        public string Name => name;

        public Dictionary<string, string> Stored { get; } = [];
        public List<JsonObject> Added { get; } = [];
        public List<(string Id, string Document)> Replaced { get; } = [];
        public List<string> Removed { get; } = [];
        public Func<JsonObject, IReadOnlyList<LegacySocketStored>> Answer { get; set; } = _ => [];
        public bool ReplaceThrows { get; set; }
        public bool ReplaceRefused { get; set; }

        public Task<JsonObject?> FindAsync(string id, CancellationToken cancellationToken) =>
            Task.FromResult(Stored.TryGetValue(id, out var json) ? JsonNode.Parse(json)!.AsObject() : null);

        public Task<IReadOnlyList<LegacySocketStored>> AddAsync(JsonObject document, CancellationToken cancellationToken)
        {
            Added.Add((JsonObject)document.DeepClone());
            return Task.FromResult(Answer(document));
        }

        public Task<bool> ReplaceAsync(string id, JsonObject document, CancellationToken cancellationToken)
        {
            if (ReplaceThrows)
                throw new JsonException("unreadable");
            if (ReplaceRefused)
                return Task.FromResult(false);
            Replaced.Add((id, document.ToJsonString()));
            return Task.FromResult(true);
        }

        public Task RemoveAsync(string id, CancellationToken cancellationToken)
        {
            Removed.Add(id);
            return Task.CompletedTask;
        }
    }
}
