using System.Security.Cryptography;
using System.Text;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Interceptors;

/// <summary>An <see cref="IAuditEntityIdKey"/> under a fixed key.</summary>
internal sealed class TestAuditEntityIdKey : IAuditEntityIdKey
{
    private static readonly byte[] Key = Encoding.UTF8.GetBytes("test-audit-entity-id-key-of-32-characters");

    public Guid Of(string entityType, Guid id) =>
        new(HMACSHA256.HashData(Key, Encoding.UTF8.GetBytes($"{entityType}/{id:D}")).AsSpan(0, 16));
}

/// <summary>
/// The mutation audit of a clock face, whose id is its public link and whose config is a JSON layout of
/// any size: the id is recorded as a keyed hash, and the config value by value within a bound.
/// </summary>
[Trait("Category", "Unit")]
public class ClockFaceAuditTests : IDisposable
{
    private static readonly Guid TenantId = Guid.CreateVersion7();

    private readonly TestAuditEntityIdKey _key = new();
    private readonly SqliteTestDatabase _db;

    public ClockFaceAuditTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId, "test", new MutationAuditInterceptor(_key));
    }

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task A_faces_rows_record_a_keyed_hash_of_its_id_and_not_the_id()
    {
        var faceId = await CreateAsync("{}");
        await UpdateAsync(faceId, """{"settings":{"showAlerts":true}}""");
        await DeleteAsync(faceId);

        var rows = await RowsAsync();

        rows.Select(r => r.Action).Should().BeEquivalentTo("create", "update", "delete");
        rows.Should().AllSatisfy(r => r.EntityId.Should().Be(_key.Of("ClockFace", faceId)));
        rows.Should().NotContain(r => r.EntityId == faceId);
        rows.Should().NotContain(r => r.ChangesJson != null && r.ChangesJson.Contains(faceId.ToString()));
    }

    [Fact]
    public async Task A_face_saved_without_a_key_is_refused_rather_than_recording_its_id()
    {
        using var db = TestDbContextFactory.CreateSqliteWithTenant(TenantId, "test", new MutationAuditInterceptor());
        await using var context = db.CreateContext().AttributedTo(new MemberAuditContext());
        context.ClockFaces.Add(new ClockFaceEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Name = "Bedside" });

        var save = () => context.SaveChangesAsync();

        await save.Should().ThrowAsync<InvalidOperationException>().WithMessage("*keyed hash*");
    }

    [Fact]
    public async Task The_bulk_delete_helpers_refuse_a_face_rather_than_record_its_id()
    {
        var faceId = await CreateAsync("{}");
        await using var context = _db.CreateContext().AttributedTo(new MemberAuditContext());

        var delete = () => context.AuditedExecuteDeleteAsync(context.ClockFaces, context.AuditContext);

        await delete.Should().ThrowAsync<InvalidOperationException>().WithMessage("*keyed hash*");
        (await context.ClockFaces.AnyAsync(f => f.Id == faceId)).Should().BeTrue();
    }

    [Fact]
    public async Task A_config_change_records_each_changed_value_as_its_json_text()
    {
        var faceId = await CreateAsync(
            """{"rows":[{"elements":[{"type":"sg"}]}],"settings":{"showAlerts":false,"allowMarkSeen":false}}""");

        var changes = await UpdateAsync(faceId,
            """{"rows":[{"elements":[{"type":"sg"},{"type":"time"}]}],"settings":{"showAlerts":true,"allowMarkSeen":false}}""");

        changes!.Keys.Should().BeEquivalentTo(
            "ConfigJson/settings/showAlerts", "ConfigJson/rows[0]/elements[1]/type");
        Old(changes, "ConfigJson/settings/showAlerts").Should().Be("false");
        New(changes, "ConfigJson/settings/showAlerts").Should().Be("true");
        Old(changes, "ConfigJson/rows[0]/elements[1]/type").Should().BeNull("the value was absent");
        New(changes, "ConfigJson/rows[0]/elements[1]/type").Should().Be("\"time\"");
    }

    [Fact]
    public async Task A_config_rewritten_in_another_key_order_records_nothing()
    {
        var faceId = await CreateAsync("""{"settings":{"showAlerts":true,"allowMarkSeen":false}}""");

        var changes = await UpdateAsync(faceId, """{"settings":{"allowMarkSeen":false,"showAlerts":true}}""");

        changes.Should().BeNull();
    }

    [Fact]
    public async Task A_long_value_is_recorded_by_its_length_and_hash_so_a_change_inside_it_shows()
    {
        var before = new string('a', 300);
        var after = new string('a', 299) + "b";
        var faceId = await CreateAsync($$$"""{"text":"{{{before}}}"}""");

        var changes = await UpdateAsync(faceId, $$$"""{"text":"{{{after}}}"}""");

        var old = Old(changes!, "ConfigJson/text");
        var @new = New(changes!, "ConfigJson/text");
        old.Should().StartWith("[300 characters, sha256 ");
        @new.Should().StartWith("[300 characters, sha256 ");
        @new.Should().NotBe(old);
    }

    [Fact]
    public async Task A_string_that_reads_like_a_marker_is_recorded_as_a_string()
    {
        var faceId = await CreateAsync("""{"text":"x"}""");

        var changes = await UpdateAsync(faceId, """{"text":"[redacted]"}""");

        New(changes!, "ConfigJson/text").Should().Be("\"[redacted]\"");
    }

    [Fact]
    public async Task A_background_image_is_recorded_as_changed_but_not_what_it_holds()
    {
        const string before = "https://images.example/a.png?sig=abc";
        const string after = "https://images.example/b.png?sig=def";
        var faceId = await CreateAsync($$$"""{"settings":{"backgroundImage":"{{{before}}}"}}""");

        var changes = await UpdateAsync(faceId, $$$"""{"settings":{"backgroundImage":"{{{after}}}"}}""");
        await DeleteAsync(faceId);

        Old(changes!, "ConfigJson/settings/backgroundImage").Should().Be("[redacted]");
        New(changes!, "ConfigJson/settings/backgroundImage").Should().Be("[redacted]");
        var snapshot = Parse((await RowsAsync()).Single(r => r.Action == "delete").ChangesJson!);
        snapshot["ConfigJson/settings/backgroundImage"].GetString().Should().Be("[redacted]");
        (await RowsAsync()).Should().NotContain(r => r.ChangesJson != null && r.ChangesJson.Contains("images.example"));
    }

    [Fact]
    public async Task Keys_holding_the_path_separators_give_paths_of_their_own()
    {
        var faceId = await CreateAsync("""{"a/b":1,"rows":{"0":1}}""");

        var changes = await UpdateAsync(faceId, """{"a":{"b":1},"rows":[1]}""");

        changes!.Keys.Should().BeEquivalentTo("ConfigJson/a~1b", "ConfigJson/a/b", "ConfigJson/rows/0", "ConfigJson/rows[0]");
    }

    [Fact]
    public async Task A_config_with_a_repeated_key_is_recorded_with_its_last_value()
    {
        var faceId = await CreateAsync("{}");

        var changes = await UpdateAsync(faceId, """{"a":1,"a":2}""");

        New(changes!, "ConfigJson/a").Should().Be("2");
    }

    [Fact]
    public async Task A_config_that_is_not_json_is_recorded_as_the_string_it_is()
    {
        var faceId = await CreateAsync("not json");

        var changes = await UpdateAsync(faceId, """{"settings":{"showAlerts":true}}""");

        Old(changes!, "ConfigJson").Should().Be("\"not json\"");
        New(changes!, "ConfigJson").Should().BeNull();
        New(changes!, "ConfigJson/settings/showAlerts").Should().Be("true");
    }

    [Fact]
    public async Task A_deleted_faces_snapshot_records_each_value_of_its_config()
    {
        var faceId = await CreateAsync(
            $$$"""{"rows":[{"elements":[{"type":"sg"}]}],"settings":{"showAlerts":true},"text":"{{{new string('x', 400)}}}"}""");

        await DeleteAsync(faceId);

        var snapshot = Parse((await RowsAsync()).Single(r => r.Action == "delete").ChangesJson!);
        snapshot["Name"].GetString().Should().Be("Bedside");
        snapshot["ConfigJson/rows[0]/elements[0]/type"].GetString().Should().Be("\"sg\"");
        snapshot["ConfigJson/settings/showAlerts"].GetString().Should().Be("true");
        snapshot["ConfigJson/text"].GetString().Should().StartWith("[400 characters, sha256 ");
        snapshot.Should().NotContainKeys(
            nameof(ClockFaceEntity.UpdatedAt), nameof(ClockFaceEntity.SysCreatedAt), nameof(ClockFaceEntity.SysUpdatedAt));
    }

    [Fact]
    public async Task An_element_inserted_at_the_front_of_a_long_list_is_recorded_as_a_count_within_the_bound()
    {
        var elements = Enumerable.Range(0, 2000).Select(i => $$"""{"type":"t{{i}}"}""").ToList();
        var faceId = await CreateAsync(Rows(elements));

        var changes = await UpdateAsync(faceId, Rows([.. new[] { """{"type":"new"}""" }, .. elements]));

        changes!.Keys.Should().Equal("ConfigJson");
        changes["ConfigJson"].GetString().Should().Be("[2001 values changed]");
        await AssertRowsWithinTheBoundAsync();
    }

    [Fact]
    public async Task A_change_to_every_key_of_a_wide_object_is_recorded_as_a_count_within_the_bound()
    {
        var faceId = await CreateAsync(Wide(5000, "a"));

        var changes = await UpdateAsync(faceId, Wide(5000, "b"));

        changes!["ConfigJson"].GetString().Should().Be("[5000 values changed]");
        await AssertRowsWithinTheBoundAsync();
    }

    [Fact]
    public async Task A_few_long_changed_values_past_the_byte_bound_are_recorded_as_a_count()
    {
        var faceId = await CreateAsync(Wide(150, new string('a', 250)));

        var changes = await UpdateAsync(faceId, Wide(150, new string('b', 250)));

        changes!["ConfigJson"].GetString().Should().Be("[150 values changed]");
        await AssertRowsWithinTheBoundAsync();
    }

    [Fact]
    public async Task A_document_past_the_value_limit_is_recorded_by_its_length_and_its_snapshot_too()
    {
        var elements = Enumerable.Range(0, 20_000).Select(i => $$$"""{"type":"t{{{i}}}","size":{{{i}}}}""").ToList();
        var faceId = await CreateAsync(Rows(elements));

        var changes = await UpdateAsync(faceId, Rows(elements.Select(e => e.Replace("\"t", "\"u")).ToList()));
        await DeleteAsync(faceId);

        changes!["ConfigJson"].GetString().Should().MatchRegex(@"^\[a document of \d+ characters changed\]$");
        var snapshot = Parse((await RowsAsync()).Single(r => r.Action == "delete").ChangesJson!);
        snapshot["ConfigJson"].GetString().Should().MatchRegex(@"^\[a document of \d+ characters\]$");
        await AssertRowsWithinTheBoundAsync();
    }

    private static string Rows(IReadOnlyList<string> elements) => $$"""{"rows":[{"elements":[{{string.Join(',', elements)}}]}]}""";

    private static string Wide(int keys, string value) =>
        "{" + string.Join(',', Enumerable.Range(0, keys).Select(i => $"\"k{i}\":\"{value}\"")) + "}";

    private async Task AssertRowsWithinTheBoundAsync()
    {
        foreach (var row in await RowsAsync())
            (row.ChangesJson?.Length ?? 0).Should().BeLessThan(AuditJsonDiff.MaxBytes + 1024, row.Action);
    }

    private async Task<Guid> CreateAsync(string config)
    {
        await using var context = _db.CreateContext().AttributedTo(new MemberAuditContext());
        var face = new ClockFaceEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Name = "Bedside", ConfigJson = config };
        context.ClockFaces.Add(face);
        await context.SaveChangesAsync();
        return face.Id;
    }

    /// <summary>The changes of the update row the save writes, or null when it writes none.</summary>
    private async Task<Dictionary<string, JsonElement>?> UpdateAsync(Guid faceId, string config)
    {
        var before = (await RowsAsync()).Select(r => r.Id).ToHashSet();
        await using (var context = _db.CreateContext().AttributedTo(new MemberAuditContext()))
        {
            var face = await context.ClockFaces.SingleAsync(f => f.Id == faceId);
            face.ConfigJson = config;
            face.UpdatedAt = DateTime.UtcNow.AddMinutes(1);
            await context.SaveChangesAsync();
        }

        var written = (await RowsAsync()).SingleOrDefault(r => !before.Contains(r.Id));
        return written is null ? null : Parse(written.ChangesJson!);
    }

    private async Task DeleteAsync(Guid faceId)
    {
        await using var context = _db.CreateContext().AttributedTo(new MemberAuditContext());
        context.ClockFaces.Remove(await context.ClockFaces.SingleAsync(f => f.Id == faceId));
        await context.SaveChangesAsync();
    }

    private async Task<List<MutationAuditLogEntity>> RowsAsync()
    {
        await using var context = _db.CreateContext();
        return await context.MutationAuditLog.AsNoTracking().ToListAsync();
    }

    private static Dictionary<string, JsonElement> Parse(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    private static string? Old(Dictionary<string, JsonElement> changes, string path) =>
        changes[path].GetProperty("old").GetString();

    private static string? New(Dictionary<string, JsonElement> changes, string path) =>
        changes[path].GetProperty("new").GetString();

    private sealed class MemberAuditContext : IAuditContext
    {
        public Guid? SubjectId { get; } = Guid.CreateVersion7();
        public string? SubjectName => "Member";
        public string? AuthType => "SessionCookie";
        public string? IpAddress => null;
        public Guid? TokenId => null;
        public string? TraceId => null;
        public string? Endpoint => "PUT /api/v4/clockfaces/{id}";
        public bool IsSystem => false;
    }
}
