using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Configuration;
using Nocturne.API.Controllers.V3;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Controllers.V3;

/// <summary>
/// A deleted v3 settings document is kept, as Nightscout v15.0.9 keeps it: a read, PUT or PATCH of
/// it answers 410, a search leaves it out, the history sends it whole with <c>isValid: false</c>,
/// and a create of its key restores it. A document never stored answers 404. PATCH sets the fields
/// it names, as upstream's <c>$set</c> does.
/// </summary>
[Trait("Category", "Unit")]
public class SettingsDeletedDocumentTests : IDisposable
{
    private const long Date = 1792481008798;

    private static readonly JsonSerializerOptions Wire = NightscoutJsonOptions.Create();

    private readonly NocturneDbContext _context;
    private readonly SettingsController _controller;
    private readonly TombstoneStore _tombstones;

    public SettingsDeletedDocumentTests()
    {
        _context = TestDbContextFactory.CreateInMemoryContext($"v3_settings_deleted_{Guid.NewGuid()}");
        _context.TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        _tombstones = new TombstoneStore(_context.AsFactory());
        _controller = new SettingsController(
            new SettingsRepository(_context.AsFactory()),
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<SettingsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    public void Dispose()
    {
        _context.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task A_delete_keeps_the_document_as_deleted()
    {
        await PutAsync("aaps_clientcontrol_key_c1", """{"secret":"s1"}""");

        var result = await _controller.DeleteSettings("aaps_clientcontrol_key_c1", null, _tombstones);

        Serialize(result.Should().BeOfType<OkObjectResult>().Subject.Value).GetRawText().Should().Be("""{"status":200}""");
        var row = await _context.Settings.IgnoreQueryFilters().SingleAsync();
        row.DeletedAt.Should().NotBeNull();
        row.AdditionalPropertiesJson.Should().Contain("s1", "a deleted document keeps its data until it is erased");
    }

    [Fact]
    public async Task A_read_put_and_patch_of_a_deleted_document_answer_410()
    {
        await PutAsync("aaps", """{"pump":"Dana-i"}""");
        await _controller.DeleteSettings("aaps", null, _tombstones);

        StatusOf(await _controller.GetSettingsById("aaps")).Should().Be(410);
        StatusOf(await _controller.UpdateSettings("aaps", Json(Document("""{"pump":"Omnipod"}""")))).Should().Be(410);
        StatusOf(await _controller.PatchSettings("aaps", Json("""{"runningConfig":{}}"""))).Should().Be(410);

        var gone = await _controller.GetSettingsById("aaps");
        Serialize(gone.Should().BeOfType<ObjectResult>().Subject.Value).GetRawText().Should().Be("""{"status":410}""");
        (await _context.Settings.IgnoreQueryFilters().SingleAsync()).AdditionalPropertiesJson.Should().Contain("Dana-i",
            "a refused PUT leaves the deleted document as it was");
    }

    [Fact]
    public async Task A_read_and_patch_of_a_document_never_stored_answer_404()
    {
        StatusOf(await _controller.GetSettingsById("never")).Should().Be(404);
        StatusOf(await _controller.PatchSettings("never", Json("""{"a":1}"""))).Should().Be(404);
        StatusOf(await _controller.DeleteSettings("never", null, _tombstones)).Should().Be(404);
    }

    [Fact]
    public async Task A_search_leaves_a_deleted_document_out()
    {
        await PutAsync("kept", "{}");
        await PutAsync("gone", "{}");
        await _controller.DeleteSettings("gone", null, _tombstones);

        var result = await _controller.GetSettings();

        var listed = Serialize(result.Should().BeAssignableTo<ObjectResult>().Subject.Value).GetProperty("result");
        listed.EnumerateArray().Select(d => d.GetProperty("identifier").GetString()).Should().Equal("kept");
    }

    [Fact]
    public async Task The_history_sends_a_deleted_document_whole_with_isValid_false()
    {
        await PutAsync("kept", "{}");
        await PutAsync("aaps_clientcontrol_key_c1", """{"secret":"s1"}""");
        await _controller.DeleteSettings("aaps_clientcontrol_key_c1", null, _tombstones);

        var result = await _controller.GetSettingsHistory(0);

        var documents = Serialize(result.Should().BeAssignableTo<ObjectResult>().Subject.Value)
            .GetProperty("result").EnumerateArray().ToList();
        documents.Select(d => d.GetProperty("identifier").GetString()).Should().Equal("kept", "aaps_clientcontrol_key_c1");
        documents[0].TryGetProperty("isValid", out _).Should().BeFalse("a live document carries no isValid, as upstream");
        var deleted = documents[1];
        deleted.GetProperty("isValid").GetBoolean().Should().BeFalse();
        deleted.GetProperty("runningConfig").GetProperty("secret").GetString().Should().Be("s1");
        deleted.GetProperty("app").GetString().Should().Be("AAPS");

        var stamp = deleted.GetProperty("srvModified").GetInt64();
        _controller.Response.Headers.ETag.ToString().Should().Be($"W/\"{stamp}\"",
            "the cursor is the clock the documents carry as srvModified");
    }

    [Fact]
    public async Task An_empty_history_page_carries_the_requested_cursor()
    {
        await _controller.GetSettingsHistory(4_102_444_800_000);

        _controller.Response.Headers.ETag.ToString().Should().Be("W/\"4102444800000\"");
    }

    [Fact]
    public async Task A_create_of_a_deleted_key_restores_it()
    {
        await PutAsync("units", """{"a":1}""");
        await _controller.DeleteSettings("units", null, _tombstones);

        var result = await _controller.CreateSettings(Json("""{"key":"units","value":"mmol","app":"it","date":1792481008798}"""));

        StatusOf(result).Should().Be(200, "it takes the place of the deleted document");
        var row = await _context.Settings.IgnoreQueryFilters().SingleAsync();
        row.DeletedAt.Should().BeNull();
        row.Value.Should().Be("\"mmol\"");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_write_cannot_set_isValid_false(bool put)
    {
        var result = put
            ? await _controller.UpdateSettings("aaps", Json(Document("{}", extra: "\"isValid\":false")))
            : await _controller.CreateSettings(Json("""{"key":"units","value":"mmol","isValid":false,"app":"it","date":1792481008798}"""));

        StatusOf(result).Should().Be(400);
        (await _context.Settings.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_patch_sets_the_fields_it_names_and_keeps_the_rest()
    {
        await PutAsync("aaps", """{"pump":"Dana-i","loop":"open"}""", extra: "\"kept\":1");
        var created = (await ReadAsync("aaps")).GetProperty("srvCreated").GetInt64();

        var result = await _controller.PatchSettings(
            "aaps",
            Json("""{"runningConfig":{"pump":"Omnipod"},"kept":null,"added":"x","isValid":true}"""));

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        Serialize(ok.Value).GetRawText().Should().Be("""{"status":200}""");
        _controller.Response.Headers.LastModified.ToString().Should().NotBeEmpty();
        var stored = await ReadAsync("aaps");
        stored.GetProperty("identifier").GetString().Should().Be("aaps");
        stored.GetProperty("runningConfig").GetRawText().Should().Be("""{"pump":"Omnipod"}""",
            "a patched field is replaced whole, as upstream's $set replaces it");
        stored.GetProperty("kept").ValueKind.Should().Be(JsonValueKind.Null);
        stored.GetProperty("added").GetString().Should().Be("x");
        stored.GetProperty("app").GetString().Should().Be("AAPS");
        stored.GetProperty("date").GetInt64().Should().Be(Date);
        stored.GetProperty("srvCreated").GetInt64().Should().Be(created);
        stored.TryGetProperty("isValid", out _).Should().BeFalse();
        (await _context.Settings.SingleAsync()).AdditionalPropertiesJson.Should().NotContain("identifier");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_write_that_changes_nothing_still_moves_srvModified(bool patch)
    {
        await PutAsync("aaps", """{"pump":"Dana-i"}""");
        var row = await _context.Settings.SingleAsync();
        var earlier = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        row.SysUpdatedAt = earlier;
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var result = patch
            ? await _controller.PatchSettings("aaps", Json("""{"app":"AAPS"}"""))
            : await _controller.UpdateSettings("aaps", Json(Document("""{"pump":"Dana-i"}""")));

        StatusOf(result).Should().Be(200);
        (await ReadAsync("aaps")).GetProperty("srvModified").GetInt64()
            .Should().BeGreaterThan(earlier.ToMills(), "upstream moves srvModified on every replace and patch");
    }

    [Fact]
    public async Task A_create_takes_srvCreated_from_the_server_and_a_replace_keeps_the_stored_one()
    {
        StatusOf(await _controller.CreateSettings(Json("""{"key":"units","value":"mg/dl","srvCreated":1,"srvModified":1,"app":"it","date":1792481008798}""")))
            .Should().Be(201);
        var created = (await ReadAsync("units")).GetProperty("srvCreated").GetInt64();
        created.Should().BeGreaterThan(1);

        await _controller.CreateSettings(Json("""{"key":"units","value":"mmol","app":"it","date":1792481008798}"""));

        var replaced = await ReadAsync("units");
        replaced.GetProperty("srvCreated").GetInt64().Should().Be(created);
        replaced.GetProperty("value").GetString().Should().Be("mmol");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("""{"isValid":false}""")]
    public async Task A_patch_with_nothing_to_set_or_isValid_false_is_refused(string body)
    {
        await PutAsync("aaps", "{}");

        StatusOf(await _controller.PatchSettings("aaps", Json(body))).Should().Be(400);
    }

    private async Task PutAsync(string identifier, string runningConfig, string? extra = null)
    {
        var result = await _controller.UpdateSettings(identifier, Json(Document(runningConfig, extra)));
        StatusOf(result).Should().BeOneOf(200, 201);
    }

    private async Task<JsonElement> ReadAsync(string identifier)
    {
        var result = await _controller.GetSettingsById(identifier);
        return Serialize(result.Should().BeOfType<OkObjectResult>().Subject.Value).GetProperty("result");
    }

    private static int? StatusOf(ActionResult result) => result switch
    {
        ObjectResult o => o.StatusCode ?? 200,
        StatusCodeResult s => s.StatusCode,
        _ => null,
    };

    private static JsonElement Serialize(object? value) => JsonSerializer.SerializeToElement(value, Wire);

    private static string Document(string runningConfig, string? extra = null) =>
        $$"""{"date":{{Date}},"utcOffset":660,"app":"AAPS","device":"motorola edge 50","runningConfig":{{runningConfig}}{{(extra is null ? "" : "," + extra)}}}""";

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();
}
