using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Services.Notifications;
using Nocturne.API.Services.Uploads;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The <c>remove-stored-credentials</c> job takes the <c>secret</c> and <c>token</c> out of the records that were stored
/// with them and tells the owners of each key that still opens the site. The records are stored through the write paths,
/// then given both fields in SQL, as they were stored before uploads lost them.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class RemoveStoredCredentialsJobIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string OfTreatment = "{uploadedRest,fields}";

    /// <summary>Each column that kept them, with the object they were in.</summary>
    private static readonly (string Table, string Column, string Path)[] Places =
    [
        ("boluses", "additional_properties", OfTreatment),
        ("carb_intakes", "additional_properties", OfTreatment),
        ("bg_checks", "additional_properties", OfTreatment),
        ("notes", "additional_properties", OfTreatment),
        ("device_events", "additional_properties", OfTreatment),
        ("bolus_calculations", "additional_properties", OfTreatment),
        ("temp_basals", "additional_properties", OfTreatment),
        ("profile_activations", "additional_properties", OfTreatment),
        ("state_spans", "metadata", OfTreatment),
        ("state_spans", "metadata", "{additionalProperties}"),
        ("device_status_extras", "extras", "{}"),
        ("therapy_settings", "additional_properties", "{extensionData}"),
        ("rejected_uploads", "payload", "{}"),
    ];

    private static readonly string[] Tables = [.. Places.Select(place => place.Table).Distinct()];

    private readonly DateTimeOffset _at = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(-6).ToUnixTimeSeconds());
    private readonly RecordingLogger _log = new();

    private TenantContext Tenant => new(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false);

    private async Task<NpgsqlConnection> OpenPinnedAsync()
    {
        var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        return conn;
    }

    private async Task ExecuteAsync(string sql, params (string, object)[] parameters)
    {
        await using var conn = await OpenPinnedAsync();
        await conn.ExecuteAsync(sql, parameters);
    }

    private async Task PostAsync(string path, object body)
    {
        using var response = await AuthenticatedClient.PostAsJsonAsync(path, body);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    /// <summary>Stores a record in each table, one of them deleted.</summary>
    private async Task StoreRecordsAsync()
    {
        JsonObject Uploaded(int minutes, string fields)
        {
            var document = JsonNode.Parse(fields)!.AsObject();
            document["created_at"] = IsoTimestamp.Format(_at.AddMinutes(minutes).UtcDateTime);
            document["otherField"] = "kept";
            document["nested"] = new JsonObject { ["token"] = "nested" };
            return document;
        }

        const string store = """{"Default":{"dia":5,"timezone":"UTC","units":"mg/dl","basal":[{"time":"00:00","value":0.9}],"carbratio":[{"time":"00:00","value":8}],"sens":[{"time":"00:00","value":35}],"target_low":[{"time":"00:00","value":100}],"target_high":[{"time":"00:00","value":100}]}}""";
        var profile = Uploaded(0, $$"""{"defaultProfile":"Default","units":"mg/dl","store":{{store}}}""");
        profile["startDate"] = profile["created_at"]!.DeepClone();
        await PostAsync("/api/v1/profile", profile);
        await PostAsync("/api/v1/treatments", new JsonArray(
            Uploaded(0, """{"eventType":"Meal Bolus","insulin":1,"carbs":10}"""),
            Uploaded(5, """{"eventType":"BG Check","glucose":100,"glucoseType":"Finger","units":"mg/dl"}"""),
            Uploaded(10, """{"eventType":"Note","notes":"synthetic"}"""),
            Uploaded(12, """{"eventType":"Note","notes":"deleted"}"""),
            Uploaded(15, """{"eventType":"Site Change"}"""),
            Uploaded(20, """{"eventType":"Bolus Wizard","insulin":1,"carbs":5,"boluscalc":{"bg":120,"carbs":5,"insulin":1}}"""),
            Uploaded(25, """{"eventType":"Temp Basal","absolute":0.5,"duration":30}"""),
            Uploaded(60, """{"eventType":"Profile Switch","profile":"Default"}"""),
            Uploaded(70, """{"eventType":"Temporary Override","reason":"synthetic","duration":30,"enteredBy":"Loop"}""")));
        await PostAsync("/api/v1/activity", Uploaded(80, """{"type":"exercise","duration":30}"""));
        await PostAsync("/api/v1/devicestatus", Uploaded(90, """{"device":"synthetic","uploader":{"battery":80}}"""));
        await ExecuteAsync(
            """
            INSERT INTO rejected_uploads (id, tenant_id, record_type, identity, payload, payload_bytes, reason, occurrences, first_seen_at, last_seen_at)
            VALUES (gen_random_uuid(), @tenant, 'treatment', 'synthetic', '{"eventType":"Note","otherField":"kept"}', 40, 'synthetic', 1, now(), now())
            """, ("tenant", Fixture.TenantId));
        await ExecuteAsync("UPDATE notes SET deleted_at = now() WHERE text = 'deleted'");
        await SettleHistoryAsync();
    }

    /// <summary>Adds both fields to every row, as uploads left them there.</summary>
    private async Task AddCredentialsAsync(string secret = "synthetic-secret", string token = "synthetic-token")
    {
        await using var conn = await OpenPinnedAsync();
        var both = new JsonObject { ["secret"] = secret, ["token"] = token }.ToJsonString();
        foreach (var (table, column, path) in Places)
        {
            var value = path == "{}" ? $"{column} || @both::jsonb" : $"jsonb_set({column}, '{path}', ({column} #> '{path}') || @both::jsonb)";
            (await conn.ExecuteAsync($"UPDATE {table} SET {column} = {value} WHERE {column} #> '{path}' ? 'otherField'", ("both", both)))
                .Should().BePositive($"{table} holds a record with {path}");
        }
    }

    /// <summary>Every row of the tables, whole.</summary>
    private async Task<List<string>> RowsAsync(params string[] tables)
    {
        await using var conn = await OpenPinnedAsync();
        var rows = new List<string>();
        foreach (var table in tables)
        {
            await using var read = new NpgsqlCommand($"SELECT to_jsonb(t)::text FROM {table} t ORDER BY id", conn);
            await using var reader = await read.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows.Add($"{table} {reader.GetString(0)}");
        }

        return rows;
    }

    private async Task<int> RunAsync(int pagesPerRun = RemoveStoredCredentialsJob.PagesPerRun)
    {
        JobCursor? cursor = null;
        for (var runs = 1; runs < 100; runs++)
        {
            await using var scope = TenantJobScope.Open(Fixture.Services, Tenant, JobScheduler.AuditEndpointOf(RemoveStoredCredentialsJob.JobName));
            var job = new RemoveStoredCredentialsJob(scope.ServiceProvider.GetRequiredService<OwnerNotices>(), _log, pagesPerRun);
            var outcome = await job.RunAsync(new JobRun(Tenant, cursor, 0, scope.ServiceProvider, DateTimeOffset.UtcNow), default);
            if (outcome == JobOutcome.Done)
                return runs;
            cursor = ((JobOutcome.Resumed)outcome).Cursor;
        }

        throw new InvalidOperationException("The job did not finish.");
    }

    [Theory]
    [InlineData(RemoveStoredCredentialsJob.PagesPerRun)]
    [InlineData(1)]
    public async Task Both_fields_go_from_every_table_and_every_row_is_else_as_it_was(int pagesPerRun)
    {
        await StoreRecordsAsync();
        var before = await RowsAsync(Tables);
        var audited = await RowsAsync("mutation_audit_log");
        await AddCredentialsAsync();
        (await RowsAsync(Tables)).Should().NotEqual(before);

        (await RunAsync(pagesPerRun)).Should().BeGreaterThan(pagesPerRun == 1 ? Tables.Length : 0);

        (await RowsAsync(Tables)).Should().Equal(before);
        (await RowsAsync("mutation_audit_log")).Should().Equal(audited, "the job is no person's edit");
        _log.Text.Should().Contain("Removed an API secret or token").And.NotContain("synthetic-secret").And.NotContain("synthetic-token");
        (await NoticesAsync()).Should().BeEmpty("neither value opens the site");
    }

    [Fact]
    public async Task A_removed_field_is_served_no_more_from_a_cached_read()
    {
        await StoreRecordsAsync();
        await AddCredentialsAsync();
        var client = AuthenticatedClient;
        string[] paths = ["treatments", "devicestatus", "profiles", "activity"];
        foreach (var path in paths)
            (await client.GetStringAsync($"/api/v1/{path}.json?count=50")).Should().Contain("synthetic-secret");

        await RunAsync();

        foreach (var path in paths)
            (await client.GetStringAsync($"/api/v1/{path}.json?count=50")).Should().NotContain("synthetic-secret").And.Contain("otherField");
    }

    [Fact]
    public async Task An_audit_row_that_copied_a_record_loses_them_and_keeps_the_rest()
    {
        const string held = """{"uploadedRest":{"fields":{"secret":"synthetic-secret","token":{"a":1},"otherField":"kept"}}}""";
        const string clean = """{"uploadedRest":{"fields":{"otherField":"kept"}}}""";
        JsonObject Changes(string document) => new()
        {
            ["Text"] = "the \"secret\" of a note",
            ["AdditionalPropertiesJson"] = new JsonObject { ["old"] = document, ["new"] = null },
            ["ExtrasJson"] = document.Replace("uploadedRest", "other"),
        };
        await ExecuteAsync(
            "INSERT INTO mutation_audit_log (id, tenant_id, entity_type, action, changes, created_at) VALUES (gen_random_uuid(), @tenant, 'Note', 'update', @changes::jsonb, now())",
            ("tenant", Fixture.TenantId), ("changes", Changes(held).ToJsonString()));

        await RunAsync();

        var row = JsonNode.Parse((await RowsAsync("mutation_audit_log")).Single(r => r.Contains("of a note"))["mutation_audit_log ".Length..])!;
        var changes = row["changes"]!.AsObject();
        JsonNode.DeepEquals(JsonNode.Parse(changes["AdditionalPropertiesJson"]!["old"]!.GetValue<string>()), JsonNode.Parse(clean)).Should().BeTrue();
        changes["Text"]!.GetValue<string>().Should().Be("the \"secret\" of a note");
        changes["ExtrasJson"]!.GetValue<string>().Should().Be(held.Replace("uploadedRest", "other"), "the fields of a nested object are not the document's");
    }

    /// <summary>A permanent delete empties the audit rows of its record while the job holds what it read of them.</summary>
    [Fact]
    public async Task An_audit_row_erased_at_the_same_time_stays_empty()
    {
        // The log holds the rows of earlier tests, which can fill the first page.
        var at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await ExecuteAsync(
            """
            INSERT INTO mutation_audit_log (id, tenant_id, entity_type, action, changes, created_at)
            VALUES (gen_random_uuid(), @tenant, 'Erased', 'delete', jsonb_build_object('Text', 'erased text', 'AdditionalPropertiesJson', '{"uploadedRest":{"fields":{"token":"synthetic-token"}}}'), @at)
            """, ("tenant", Fixture.TenantId), ("at", at.UtcDateTime));
        await using var scope = TenantJobScope.Open(Fixture.Services, Tenant, JobScheduler.AuditEndpointOf(RemoveStoredCredentialsJob.JobName));
        var sweep = scope.ServiceProvider.GetRequiredService<IStoredCredentialSweep>();
        var audit = sweep.TableCount - 1;
        var page = await sweep.ReadAsync(audit, new StoredCredentialPosition(at, Guid.Empty), 500);
        page.Holding.Should().ContainSingle();

        await using var erasing = await OpenPinnedAsync();
        await using var transaction = await erasing.BeginTransactionAsync();
        await erasing.ExecuteAsync("UPDATE mutation_audit_log SET changes = NULL WHERE entity_type = 'Erased'");
        var removing = sweep.RemoveAsync(audit, page);
        await using (var probe = await OpenPostgresAsync())
        {
            await using var waits = new NpgsqlCommand("SELECT count(*) FROM pg_locks WHERE NOT granted AND locktype = 'transactionid' AND transactionid = (SELECT backend_xid FROM pg_stat_activity WHERE pid = @pid)", probe);
            waits.Parameters.AddWithValue("pid", erasing.ProcessID);
            for (var tries = 0; tries < 200 && (long)(await waits.ExecuteScalarAsync())! == 0; tries++)
                await Task.Delay(50);
        }
        removing.IsCompleted.Should().BeFalse("it waits for the erasure");
        await transaction.CommitAsync();

        (await removing).Should().Be(0);
        (await RowsAsync("mutation_audit_log")).Single(row => row.Contains("Erased")).Should().Contain("\"changes\": null");
    }

    /// <summary>A treatment too long to keep whole is kept as the start of its JSON, which can end inside a value.</summary>
    [Fact]
    public async Task The_cut_text_of_a_long_refused_treatment_loses_them()
    {
        var key = await KeyAsync("token_hash", HashUtils.Sha256Hex("noc_in \"an\" excerpt"));
        foreach (var excerpt in (string[])
            [
                """{"eventType":"Note","token":"noc_in \"an\" excerpt","otherField":"kept"}""",
                """{"eventType":"Note","otherField":"kept","secret":"synthetic-sec""",
            ])
            await ExecuteAsync(
                """
                INSERT INTO rejected_uploads (id, tenant_id, record_type, identity, payload, payload_bytes, reason, occurrences, first_seen_at, last_seen_at)
                VALUES (gen_random_uuid(), @tenant, 'treatment', gen_random_uuid()::text, @payload::jsonb, 20, 'synthetic', 1, now(), now())
                """, ("tenant", Fixture.TenantId), ("payload", new JsonObject { ["excerpt"] = excerpt }.ToJsonString()));

        await RunAsync();

        (await RowsAsync("rejected_uploads")).Select(row => JsonNode.Parse(row["rejected_uploads ".Length..])!["payload"]!["excerpt"]!.GetValue<string>())
            .Should().BeEquivalentTo("""{"eventType":"Note","otherField":"kept"}""", """{"eventType":"Note","otherField":"kept",""");
        (await NoticesAsync()).Select(n => n.SourceId).Distinct().Should().Equal(key.ToString());
    }

    [Fact]
    public async Task Another_tenants_records_and_the_settings_keep_theirs()
    {
        var other = await AuthTestHelpers.SeedTenantAsync(Fixture, $"creds-{Guid.NewGuid():N}"[..20], "Other");
        await using (var conn = await OpenPostgresAsync())
        {
            await conn.PinTenantAsync(other);
            await conn.ExecuteAsync(
                """
                INSERT INTO rejected_uploads (id, tenant_id, record_type, identity, payload, payload_bytes, reason, occurrences, first_seen_at, last_seen_at)
                VALUES (gen_random_uuid(), @tenant, 'treatment', 'other', '{"secret":"others"}', 20, 'synthetic', 1, now(), now())
                """, ("tenant", other));
        }

        await PostAsync("/api/v3/settings", new { identifier = "kept", date = _at.ToUnixTimeMilliseconds(), app = "AAPS", secret = "of-settings", token = "of-settings" });
        var settings = await RowsAsync("settings");

        await RunAsync();

        (await RowsAsync("settings")).Should().Equal(settings).And.ContainSingle(row => row.Contains("of-settings"));
        await using var check = await OpenPostgresAsync();
        await check.PinTenantAsync(other);
        await using var read = new NpgsqlCommand("SELECT payload ->> 'secret' FROM rejected_uploads WHERE tenant_id = @tenant", check);
        read.Parameters.AddWithValue("tenant", other);
        (await read.ExecuteScalarAsync()).Should().Be("others");
    }

    #region Notices

    private sealed record Notice(string Owner, string SourceId, string Subtitle, string Metadata, string Actions, string Urgency);

    private async Task<List<Notice>> NoticesAsync()
    {
        await using var conn = await OpenPinnedAsync();
        await using var read = new NpgsqlCommand(
            "SELECT user_id, source_id, subtitle, metadata_json::text, actions_json::text, urgency::text, title FROM in_app_notifications WHERE type = 'api-key-stored-in-records' AND NOT is_archived", conn);
        await using var reader = await read.ExecuteReaderAsync();
        var notices = new List<Notice>();
        while (await reader.ReadAsync())
        {
            reader.GetString(6).Should().Be("api_key_in_records");
            notices.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? "" : reader.GetString(3), reader.GetString(4), reader.GetString(5)));
        }

        return notices;
    }

    private async Task<Guid> KeyAsync(string column, string stored, string? label = "Synthetic key", string state = "", Guid? subject = null, string scope = "*")
    {
        var id = Guid.CreateVersion7();
        await ExecuteAsync(
            $"INSERT INTO oauth_grants (id, tenant_id, subject_id, grant_type, scopes, label, {column}, created_at, expires_at, revoked_at) " +
            $"VALUES (@id, @tenant, @subject, 'direct', ARRAY[@scope], @label, @stored, now(), {(state == "expired" ? "now() - interval '1 day'" : "NULL")}, {(state == "revoked" ? "now()" : "NULL")})",
            ("id", id), ("tenant", Fixture.TenantId), ("subject", subject ?? Fixture.OwnerSubjectId), ("label", (object?)label ?? DBNull.Value), ("stored", stored), ("scope", scope));
        return id;
    }

    private async Task HoldAsync(params string[] values)
    {
        foreach (var value in values)
            await ExecuteAsync(
                """
                INSERT INTO rejected_uploads (id, tenant_id, record_type, identity, payload, payload_bytes, reason, occurrences, first_seen_at, last_seen_at)
                VALUES (gen_random_uuid(), @tenant, 'treatment', gen_random_uuid()::text, jsonb_build_object('token', @value::text), 20, 'synthetic', 1, now(), now())
                """, ("tenant", Fixture.TenantId), ("value", value));
    }

    /// <summary>A token sent with and without its prefix, an imported Nightscout token, a hashed secret and a plain one.</summary>
    [Fact]
    public async Task Each_key_that_still_opens_the_site_is_told_to_each_owner_once()
    {
        const string digest = "0123456789abcdef0123456789abcdef01234567";
        Guid[] keys =
        [
            await KeyAsync("token_hash", HashUtils.Sha256Hex("noc_synthetic-one")),
            await KeyAsync("token_hash", HashUtils.Sha256Hex("noc_synthetic-two")),
            await KeyAsync("legacy_token_digest", digest),
            await KeyAsync("legacy_secret_hash", HashUtils.Sha1Hex("hashed-secret")),
            await KeyAsync("legacy_secret_hash", HashUtils.Sha1Hex("plain secret of a site")),
        ];
        await using (var conn = await OpenPinnedAsync())
        {
            var (second, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, "Second Owner");
            await conn.ExecuteAsync(
                """
                INSERT INTO tenant_member_roles (id, tenant_member_id, tenant_role_id)
                SELECT gen_random_uuid(), id, @role FROM tenant_members WHERE tenant_id = @tenant AND subject_id = @subject
                """,
                ("role", await AuthTestHelpers.GetTenantRoleIdAsync(conn, Fixture.TenantId, "owner")), ("tenant", Fixture.TenantId), ("subject", second));
        }

        var owners = await OwnersAsync();
        owners.Should().HaveCount(2);
        string[] values =
            ["noc_synthetic-one", "synthetic-two", "script-0123456789abcdef", HashUtils.Sha1Hex("hashed-secret").ToUpperInvariant(), "plain secret of a site"];

        await HoldAsync(values);
        await RunAsync();
        await HoldAsync(values);
        await RunAsync();

        var notices = await NoticesAsync();
        notices.Select(n => (n.Owner, n.SourceId)).Should().BeEquivalentTo(
            owners.SelectMany(owner => keys.Select(key => (owner, key.ToString()))));
        notices.Should().OnlyContain(n => n.Actions.Contains("manage-keys") && n.Metadata.Contains("Synthetic key"));
        notices.Should().OnlyContain(n => n.Subtitle == (n.Owner == Fixture.OwnerSubjectId.ToString()
            ? "api_key_in_records_full_access_subtitle"
            : "api_key_in_records_member_full_access_subtitle"));
        notices.Should().OnlyContain(n => values.All(value => !(n.Metadata + n.Subtitle).Contains(value)));
        values.Should().OnlyContain(value => !_log.Text.Contains(value));
        (await RowsAsync("oauth_grants")).Where(row => keys.Any(key => row.Contains(key.ToString())))
            .Select(row => JsonNode.Parse(row["oauth_grants ".Length..])!["last_used_at"])
            .Should().HaveCount(keys.Length).And.OnlyContain(used => used == null, "a lookup is no use of the key");
    }

    /// <summary>The values must still be there to look up when a notice could not be sent.</summary>
    [Fact]
    public async Task A_notice_that_fails_fails_the_run_before_the_values_are_removed()
    {
        var key = await KeyAsync("token_hash", HashUtils.Sha256Hex("noc_not-told"));
        await HoldAsync("noc_not-told");
        await using (var scope = TenantJobScope.Open(Fixture.Services, Tenant, JobScheduler.AuditEndpointOf(RemoveStoredCredentialsJob.JobName)))
        {
            var job = new RemoveStoredCredentialsJob(scope.ServiceProvider.GetRequiredService<OwnerNotices>(), _log);
            var run = new JobRun(Tenant, null, 0, new WithoutNotifications(scope.ServiceProvider), DateTimeOffset.UtcNow);

            var act = () => job.RunAsync(run, default);

            (await act.Should().ThrowAsync<InvalidOperationException>()).Which.ToString().Should().NotContain("noc_not-told");
        }

        (await RowsAsync("rejected_uploads")).Should().ContainSingle(row => row.Contains("noc_not-told"));
        (await NoticesAsync()).Should().BeEmpty();

        await RunAsync();

        (await RowsAsync("rejected_uploads")).Should().NotContain(row => row.Contains("noc_not-told"));
        (await NoticesAsync()).Should().NotBeEmpty().And.OnlyContain(n => n.SourceId == key.ToString());
    }

    private sealed class WithoutNotifications(IServiceProvider services) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(IInAppNotificationService)
            ? throw new InvalidOperationException("The notice could not be sent.")
            : services.GetService(serviceType);
    }

    [Fact]
    public async Task A_key_that_opens_nothing_is_not_told()
    {
        await KeyAsync("token_hash", HashUtils.Sha256Hex("noc_revoked"), state: "revoked");
        await KeyAsync("token_hash", HashUtils.Sha256Hex("noc_expired"), state: "expired");
        await KeyAsync("token_hash", HashUtils.Sha256Hex("eyJhbGciOiJIUzI1NiJ9.e30.c2ln"));
        await HoldAsync("noc_revoked", "noc_expired", "unknown", "", "eyJhbGciOiJIUzI1NiJ9.e30.c2ln");

        await RunAsync();

        (await NoticesAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("*", "api_key_in_records_member_full_access_subtitle")]
    [InlineData("health.readwrite", "api_key_in_records_member_subtitle")]
    public async Task The_key_of_another_member_is_told_without_their_name(string scope, string subtitle)
    {
        Guid member;
        await using (var conn = await OpenPostgresAsync())
            (member, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, "Synthetic Member", ["glucose.read"]);
        await KeyAsync("token_hash", HashUtils.Sha256Hex("noc_of-member"), label: null, subject: member, scope: scope);
        await HoldAsync("noc_of-member");

        await RunAsync();

        (await NoticesAsync()).Should().NotBeEmpty().And.OnlyContain(n =>
            n.Subtitle == subtitle && !n.Metadata.Contains("Synthetic Member") && !n.Metadata.Contains("keyName"));
    }

    /// <summary>
    /// What the notice says of API tokens: a key makes and reads them with full access and not without, sent as a token or as
    /// a secret, and one that it got works on when the key is deleted.
    /// </summary>
    [Theory]
    [InlineData("token_hash", "*", true)]
    [InlineData("legacy_secret_hash", "*", true)]
    [InlineData("token_hash", "health.readwrite", false)]
    [InlineData("legacy_secret_hash", "health.readwrite", false)]
    public async Task Only_a_key_with_full_access_gets_API_tokens_and_its_notice_says_that_they_outlive_it(
        string column, string scope, bool makes)
    {
        const string value = "noc_synthetic-maker";
        var isToken = column == "token_hash";
        var key = await KeyAsync(column, isToken ? HashUtils.Sha256Hex(value) : HashUtils.Sha1Hex(value), scope: scope);
        using var holder = Fixture.CreateHttpClient(new HttpClientHandler());
        if (isToken)
            holder.DefaultRequestHeaders.Authorization = new("Bearer", value);
        else
            holder.DefaultRequestHeaders.Add("api-secret", HashUtils.Sha1Hex(value));

        var made = await holder.PostAsJsonAsync("/api/v2/authorization/subjects", new { name = "made", roles = new[] { "readable" } });

        made.StatusCode.Should().Be(makes ? HttpStatusCode.OK : HttpStatusCode.Forbidden);
        var listed = await holder.GetAsync("/api/v2/authorization/subjects");
        listed.StatusCode.Should().Be(made.StatusCode);
        await HoldAsync(value);
        await RunAsync();
        (await NoticesAsync()).Should().NotBeEmpty().And.OnlyContain(n =>
            n.Subtitle == (makes ? "api_key_in_records_full_access_subtitle" : "api_key_in_records_subtitle"));
        if (!makes)
            return;

        var token = JsonNode.Parse(await made.Content.ReadAsStringAsync())!["accessToken"]!.GetValue<string>();
        (await listed.Content.ReadAsStringAsync()).Should().Contain(token);
        using var owner = AuthTestHelpers.CreateBearerClient(Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId));
        (await owner.DeleteAsync($"/api/auth/direct-grants/{key}")).IsSuccessStatusCode.Should().BeTrue();
        (await holder.GetAsync("/api/v1/entries.json?count=1")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var app = Fixture.CreateHttpClient(new HttpClientHandler());
        (await app.GetAsync($"/api/v1/entries.json?count=1&token={token}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<IReadOnlyList<string>> OwnersAsync()
    {
        using var scope = Fixture.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<Nocturne.Core.Contracts.Identity.ITenantOwnerResolver>().GetOwnerSubjectIdsAsync(Fixture.TenantId);
    }

    #endregion

    private sealed class RecordingLogger : ILogger<RemoveStoredCredentialsJob>
    {
        private readonly List<string> _lines = [];

        public string Text => string.Join('\n', _lines);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _lines.Add(formatter(state, exception) + exception);
    }
}
