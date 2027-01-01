using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Legacy.Socket;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// An app that may write treatments sends again an activity or a treatment that a person has since made a span of
/// another kind. The span stays, the app is answered as if its record was stored, and the owner sees it.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class UploadedSpanKeptIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Reason = "The time span of this record is now stored as a data exclusion, and an upload cannot change that. The stored span was kept.";

    private readonly DateTimeOffset _at =
        DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-Random.Shared.Next(30, 900)).ToUnixTimeMilliseconds() / 60_000 * 60_000);
    private readonly string _id = Guid.NewGuid().ToString("N")[..24];

    public enum Path
    {
        V1ActivityPost, V1ActivityPut, V1ActivityPutById, SocketActivity,
        V1TreatmentPost, V1TreatmentPut, V1TreatmentPutById, V3TreatmentPost, V3TreatmentPut, V3TreatmentBulk, SocketTreatment,
    }

    private static bool IsActivity(Path path) => path <= Path.SocketActivity;

    private static bool IsV3(Path path) => path is Path.V3TreatmentPost or Path.V3TreatmentPut or Path.V3TreatmentBulk;

    private JsonObject Sent(Path path, int minutes = 60) => IsActivity(path)
        ? new() { ["_id"] = _id, ["type"] = "running", ["created_at"] = Iso(_at), ["duration"] = minutes, ["enteredBy"] = "it-app" }
        : new()
        {
            [path is Path.V3TreatmentPost or Path.V3TreatmentPut ? "identifier" : "_id"] = _id,
            ["eventType"] = "Exercise",
            ["created_at"] = Iso(_at),
            ["date"] = _at.ToUnixTimeMilliseconds(),
            ["utcOffset"] = 0,
            ["app"] = "it",
            ["duration"] = minutes,
            ["enteredBy"] = "it-app",
        };

    private static string Iso(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    private async Task<HttpClient> UploaderAsync(params string[] scopes)
    {
        await using var conn = await OpenPostgresAsync();
        var (subject, token) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, "Uploader");
        await using var transaction = await conn.BeginTransactionAsync();
        await conn.PinTenantAsync(Fixture.TenantId, local: true);
        (await conn.ExecuteAsync(
            "UPDATE oauth_grants SET scopes = @scopes WHERE subject_id = @subject", ("scopes", scopes), ("subject", subject))).Should().Be(1);
        await transaction.CommitAsync();
        return AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, token);
    }

    private async Task<(HttpStatusCode Status, JsonNode Body)> SendAsync(HttpClient client, Path path, params JsonNode[] documents)
    {
        if (path is Path.SocketActivity or Path.SocketTreatment)
        {
            return (HttpStatusCode.OK, await SocketAsync(
                path == Path.SocketActivity ? "activity" : "treatments", LegacySocketEvent.DbAdd,
                new JsonObject { ["data"] = new JsonArray(documents) }, Scope.TreatmentsReadWrite));
        }

        var (method, url) = path switch
        {
            Path.V1ActivityPost => (HttpMethod.Post, "/api/v1/activity"),
            Path.V1ActivityPut => (HttpMethod.Put, "/api/v1/activity"),
            Path.V1ActivityPutById => (HttpMethod.Put, $"/api/v1/activity/{_id}"),
            Path.V1TreatmentPost => (HttpMethod.Post, "/api/v1/treatments"),
            Path.V1TreatmentPut => (HttpMethod.Put, "/api/v1/treatments"),
            Path.V1TreatmentPutById => (HttpMethod.Put, $"/api/v1/treatments/{_id}"),
            Path.V3TreatmentPost => (HttpMethod.Post, "/api/v3/treatments"),
            Path.V3TreatmentBulk => (HttpMethod.Post, "/api/v3/treatments/bulk"),
            _ => (HttpMethod.Put, $"/api/v3/treatments/{_id}"),
        };
        JsonNode body = path is Path.V1ActivityPost or Path.V1TreatmentPost or Path.V3TreatmentBulk ? new JsonArray(documents) : documents.Single();
        var response = await client.SendAsync(new HttpRequestMessage(method, url) { Content = JsonContent.Create(body) });
        return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync())!);
    }

    private Task<JsonNode> SocketAsync(string collection, LegacySocketEvent kind, JsonObject message, params string[] scopes)
    {
        message["collection"] = collection;
        return WithTenantScopeAsync(services => services.GetRequiredService<LegacySocketWriteService>().HandleAsync(
            kind, JsonSerializer.SerializeToElement(message), authorized: true,
            new LegacySocketPermissions(Read: true, Write: true, WriteTreatment: true) { WriteScopes = scopes.ToHashSet() },
            CancellationToken.None));
    }

    /// <summary>Stores the record under the id, then makes its span one of <paramref name="category"/>, as a person does.</summary>
    private async Task StoreMovedAsync(Path path, string category = "DataExclusion")
    {
        var stored = IsActivity(path) ? Path.V1ActivityPost : Path.V1TreatmentPost;
        (await SendAsync(AuthenticatedClient, stored, Sent(stored, minutes: 45))).Status.Should().Be(HttpStatusCode.OK);
        var moved = await AuthenticatedClient.PutAsJsonAsync(
            $"/api/v4/state-spans/{_id}", new { category, state = "Moved", metadata = new { reason = "bad sensor" } });
        moved.StatusCode.Should().Be(HttpStatusCode.OK, await moved.Content.ReadAsStringAsync());
        Broadcasts.Clear();
    }

    private BroadcastLog Broadcasts => Fixture.Services.GetRequiredService<BroadcastLog>();

    /// <summary>Every column of the live span under the id that an upload could change.</summary>
    private async Task<object> StoredAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.Set<StateSpanEntity>().AsNoTracking().Where(s => s.LegacyId == _id)
            .Select(s => new { s.Id, s.Category, s.State, s.StartTimestamp, s.EndTimestamp, s.Source, s.MetadataJson, s.UpdatedAt })
            .SingleAsync();
    }

    private async Task<List<JsonElement>> RejectedUploadsAsync() =>
        (await AuthenticatedClient.GetFromJsonAsync<JsonElement>("/api/v4/rejected-uploads"))
            .GetProperty("data").EnumerateArray().ToList();

    private async Task<int> OwnerNoticesAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.InAppNotifications.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(n => n.TenantId == Fixture.TenantId && n.Type == "data.rejected_uploads");
    }

    private void ShouldBeAnsweredAsStored(Path path, (HttpStatusCode Status, JsonNode Body) answer)
    {
        answer.Status.Should().Be(IsV3(path) ? HttpStatusCode.Created : HttpStatusCode.OK, answer.Body.ToJsonString());
        answer.Body.ToJsonString().Should().NotContain("nocturneError").And.NotContain("Moved").And.NotContain("bad sensor");
        if (path is Path.V3TreatmentPost or Path.V3TreatmentPut)
        {
            answer.Body["identifier"]!.GetValue<string>().Should().Be(_id);
            return;
        }

        var record = answer.Body is JsonArray list ? list.Should().ContainSingle().Subject! : answer.Body;
        record["_id"]!.GetValue<string>().Should().Be(_id);
        record["duration"]!.GetValue<double>().Should().Be(60);
        record[IsActivity(path) ? "type" : "eventType"]!.GetValue<string>().Should().Be(IsActivity(path) ? "running" : "Exercise");
    }

    public static TheoryData<Path> Paths => [.. Enum.GetValues<Path>()];

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task A_data_exclusion_stays_when_an_app_sends_the_record_again(Path path)
    {
        await StoreMovedAsync(path);
        var stored = await StoredAsync();
        using var app = await UploaderAsync(Scope.TreatmentsReadWrite);

        var first = await SendAsync(app, path, Sent(path));

        ShouldBeAnsweredAsStored(path, first);
        (await StoredAsync()).Should().Be(stored);
        Broadcasts.Sent.Should().NotContain(sent => sent.Contains(_id), "nothing is announced for a span that did not change");
        var row = (await RejectedUploadsAsync()).Should().ContainSingle().Subject;
        row.GetProperty("reason").GetString().Should().Be(Reason);
        row.GetProperty("recordType").GetString().Should().Be(IsActivity(path) ? "activity" : "treatment");
        (await OwnerNoticesAsync()).Should().Be(1);

        ShouldBeAnsweredAsStored(path, await SendAsync(app, path, Sent(path)));

        (await RejectedUploadsAsync()).Should().ContainSingle().Which.GetProperty("occurrences").GetInt32().Should().Be(2);
        (await OwnerNoticesAsync()).Should().Be(1, "a record sent again tells the owner nothing new");
        (await StoredAsync()).Should().Be(stored);
    }

    [Theory]
    [InlineData(Path.V1ActivityPost)]
    [InlineData(Path.V1TreatmentPost)]
    public async Task A_pump_mode_stays_when_an_app_sends_the_record_again(Path path)
    {
        await StoreMovedAsync(path, "PumpMode");
        var stored = await StoredAsync();
        using var app = await UploaderAsync(Scope.TreatmentsReadWrite, Scope.GlucoseReadWrite);

        ShouldBeAnsweredAsStored(path, await SendAsync(app, path, Sent(path)));

        (await StoredAsync()).Should().Be(stored);
        (await RejectedUploadsAsync()).Should().ContainSingle().Which.GetProperty("reason").GetString()
            .Should().Contain("a pump mode");
    }

    [Theory]
    [InlineData(Path.V1ActivityPost)]
    [InlineData(Path.V1TreatmentPut)]
    [InlineData(Path.V3TreatmentPost)]
    public async Task The_span_stays_for_an_app_that_may_write_its_category_too(Path path)
    {
        await StoreMovedAsync(path);
        var stored = await StoredAsync();
        using var app = await UploaderAsync(Scope.TreatmentsReadWrite, Scope.GlucoseReadWrite);

        ShouldBeAnsweredAsStored(path, await SendAsync(app, path, Sent(path)));

        (await StoredAsync()).Should().Be(stored);
        (await RejectedUploadsAsync()).Should().ContainSingle();
    }

    [Theory]
    [InlineData(Path.V1ActivityPost)]
    [InlineData(Path.V1TreatmentPost)]
    public async Task The_other_records_of_the_upload_are_stored_and_the_answer_keeps_the_order(Path path)
    {
        await StoreMovedAsync(path);
        using var app = await UploaderAsync(Scope.TreatmentsReadWrite);
        JsonObject Other(string id, int hours)
        {
            var other = Sent(path);
            (other["_id"], other["created_at"], other["date"]) = (id, Iso(_at.AddHours(hours)), _at.AddHours(hours).ToUnixTimeMilliseconds());
            return other;
        }

        string before = Guid.NewGuid().ToString("N")[..24], after = Guid.NewGuid().ToString("N")[..24];

        var (_, body) = await SendAsync(app, path, Other(before, 2), Sent(path), Other(after, 4));

        body.AsArray().Select(r => DateTimeOffset.Parse(r!["created_at"]!.GetValue<string>(), CultureInfo.InvariantCulture))
            .Should().Equal(_at.AddHours(2), _at, _at.AddHours(4));
        body[1]!["_id"]!.GetValue<string>().Should().Be(_id);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<StateSpanEntity>().AsNoTracking().Where(s => s.LegacyId == before || s.LegacyId == after).Select(s => s.Category).ToListAsync())
            .Should().Equal("Exercise", "Exercise");
        (await RejectedUploadsAsync()).Should().ContainSingle();
        Broadcasts.Sent.Should().Contain(sent => sent.Contains(before)).And.NotContain(sent => sent.Contains(_id));
    }

    [Theory]
    [InlineData(Path.V1TreatmentPost)]
    [InlineData(Path.V1TreatmentPut)]
    [InlineData(Path.V3TreatmentPost)]
    [InlineData(Path.V3TreatmentPut)]
    public async Task The_doses_of_a_treatment_whose_span_stays_are_stored(Path path)
    {
        await StoreMovedAsync(path);
        var stored = await StoredAsync();
        using var app = await UploaderAsync(Scope.TreatmentsReadWrite);
        JsonObject WithDoses(double carbs)
        {
            var sent = Sent(path);
            (sent["carbs"], sent["insulin"]) = (carbs, 1.5);
            return sent;
        }

        ShouldBeAnsweredAsStored(path, await SendAsync(app, path, WithDoses(20)));
        // v3 refuses the second one, stored whole or not: it reads the doses back as a Meal Bolus.
        var again = path is Path.V1TreatmentPost or Path.V1TreatmentPut;
        if (again)
            ShouldBeAnsweredAsStored(path, await SendAsync(app, path, WithDoses(25)));
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.CarbIntakes.AsNoTracking().Where(c => c.LegacyId == _id).Select(c => c.Carbs).ToListAsync()).Should().Equal(again ? 25 : 20);
        (await db.Boluses.AsNoTracking().Where(b => b.LegacyId == _id).Select(b => b.Insulin).ToListAsync()).Should().Equal(1.5);
        (await StoredAsync()).Should().Be(stored);
        (await RejectedUploadsAsync()).Should().ContainSingle().Which.GetProperty("occurrences").GetInt32().Should().Be(again ? 2 : 1);
        Broadcasts.Sent.Should().Contain(sent => sent.Contains("CarbIntake")).And.NotContain(sent => sent.Contains("\"StateSpan\"") && sent.Contains(_id));
    }

    [Fact]
    public async Task A_dose_that_a_treatment_whose_span_stays_no_longer_holds_is_taken_from_clients()
    {
        const Path put = Path.V1TreatmentPut;
        await StoreMovedAsync(put);
        using var app = await UploaderAsync(Scope.TreatmentsReadWrite);
        var dosed = Sent(put);
        dosed["insulin"] = 1.5;
        dosed["carbs"] = 20;
        await SendAsync(app, put, dosed);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var bolus = await db.Boluses.AsNoTracking().Where(b => b.LegacyId == _id).Select(b => b.Id).SingleAsync();
        Broadcasts.Clear();

        ShouldBeAnsweredAsStored(put, await SendAsync(app, put, Sent(put)));

        (await db.Boluses.AsNoTracking().AnyAsync(b => b.LegacyId == _id)).Should().BeFalse();
        Broadcasts.DeletedTreatments.Should().ContainSingle().Which.Should().Be(bolus.ToString());
    }

    /// <summary>
    /// Two apps reported one exercise, and a person made the copy shown a data exclusion. The other app writes over its
    /// own copy, or deletes it.
    /// </summary>
    [Theory]
    [InlineData("retyped")]
    [InlineData("invalid")]
    [InlineData("deleted treatment")]
    [InlineData("deleted activity")]
    public async Task A_data_exclusion_stays_when_another_app_changes_the_copy_hidden_behind_it(string change)
    {
        var activity = change == "deleted activity";
        var path = activity ? Path.V1ActivityPost : Path.V1TreatmentPost;
        await StoreMovedAsync(path);
        var stored = await StoredAsync();
        var copy = Guid.NewGuid().ToString("N")[..24];
        using var app = await UploaderAsync(Scope.TreatmentsReadWrite);
        var sent = Sent(path);
        sent["_id"] = copy;
        sent["created_at"] = Iso(_at.AddDays(1));
        sent.Remove("date");
        await SendAsync(app, path, sent);
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            var rows = await db.Set<StateSpanEntity>().AsNoTracking().Where(s => s.LegacyId == _id || s.LegacyId == copy)
                .ToDictionaryAsync(s => s.LegacyId!, s => s.Id);
            Guid[] ids = [.. rows.Values];
            await db.LinkedRecords.Where(l => ids.Contains(l.RecordId)).ExecuteDeleteAsync();
            await DuplicateGroups.LinkAsync(db, RecordType.StateSpan, rows[_id], rows[copy]);
        }

        if (change.StartsWith("deleted", StringComparison.Ordinal))
        {
            var answer = await app.DeleteAsync(activity ? $"/api/v4/activity/{copy}" : $"/api/v1/treatments/{copy}");
            answer.StatusCode.Should().Be(activity ? HttpStatusCode.NoContent : HttpStatusCode.OK);
            if (!activity)
                JsonNode.Parse(await answer.Content.ReadAsStringAsync())!["n"]!.GetValue<int>().Should().Be(0);
        }
        else
        {
            var again = (JsonObject)sent.DeepClone();
            if (change == "invalid")
                again["isValid"] = false;
            else
                (again["eventType"], again["notes"]) = ("Note", "not an exercise");
            (await SendAsync(app, path, again)).Status.Should().Be(HttpStatusCode.OK);
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            (await db.Set<StateSpanEntity>().AnyAsync(s => s.LegacyId == copy)).Should().BeFalse("the app's own copy goes");
            (await db.Notes.AnyAsync(n => n.LegacyId == copy)).Should().Be(change == "retyped");
        }

        (await StoredAsync()).Should().Be(stored);
    }

    /// <summary>
    /// An app reported one exercise under two ids and another app reported it too. A person made the app's first copy a
    /// data exclusion, and the app takes its second one back.
    /// </summary>
    [Fact]
    public async Task A_data_exclusion_stays_when_its_own_app_takes_back_the_other_copy_it_sent()
    {
        const Path path = Path.V1TreatmentPost;
        await StoreMovedAsync(path);
        string second = Guid.NewGuid().ToString("N")[..24], other = Guid.NewGuid().ToString("N")[..24];
        foreach (var (id, day) in new[] { (second, 1), (other, 2) })
        {
            var copy = Sent(path);
            (copy["_id"], copy["created_at"]) = (id, Iso(_at.AddDays(day)));
            copy.Remove("date");
            (await SendAsync(AuthenticatedClient, path, copy)).Status.Should().Be(HttpStatusCode.OK);
        }

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        async Task<Guid> RowAsync(string id, string source)
        {
            await db.Set<StateSpanEntity>().Where(s => s.LegacyId == id).ExecuteUpdateAsync(set => set.SetProperty(s => s.Source, source));
            return await db.Set<StateSpanEntity>().Where(s => s.LegacyId == id).Select(s => s.Id).SingleAsync();
        }

        Guid[] copies = [await RowAsync(_id, "one-app"), await RowAsync(second, "one-app")];
        var shown = await RowAsync(other, "other-app");
        await db.LinkedRecords.Where(l => copies.Contains(l.RecordId) || l.RecordId == shown).ExecuteDeleteAsync();
        await DuplicateGroups.LinkAsync(db, RecordType.StateSpan, shown, copies);
        var stored = await StoredAsync();

        await SocketAsync(
            "treatments", LegacySocketEvent.DbUpdate,
            new JsonObject { ["_id"] = second, ["data"] = new JsonObject { ["isValid"] = false } }, Scope.TreatmentsReadWrite);

        (await StoredAsync()).Should().Be(stored);
        (await db.Set<StateSpanEntity>().AsNoTracking().Where(s => s.LegacyId == second || s.LegacyId == other).Select(s => s.LegacyId).ToListAsync())
            .Should().Equal(other);
    }

    [Fact]
    public async Task A_span_a_person_deleted_is_answered_as_before_and_listed_nowhere()
    {
        await StoreMovedAsync(Path.V1ActivityPost);
        (await AuthenticatedClient.DeleteAsync($"/api/v4/state-spans/{_id}")).EnsureSuccessStatusCode();
        using var app = await UploaderAsync(Scope.TreatmentsReadWrite);

        var (status, body) = await SendAsync(app, Path.V1ActivityPost, Sent(Path.V1ActivityPost));

        (status, body.AsArray().Count).Should().Be((HttpStatusCode.OK, 0));
        (await RejectedUploadsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task An_app_that_may_write_treatments_alone_sends_a_pump_suspend_twice_and_a_resume()
    {
        using var app = await UploaderAsync(Scope.TreatmentsReadWrite);
        object Event(string type, string id, int minutes) => new { _id = id, eventType = type, created_at = Iso(_at.AddMinutes(minutes)), enteredBy = "it-app" };
        foreach (var sent in new[] { Event("Pump Suspend", _id, 0), Event("Pump Suspend", _id, 0), Event("Pump Resume", Guid.NewGuid().ToString("N")[..24], 30) })
            (await app.PostAsJsonAsync("/api/v1/treatments", new[] { sent })).StatusCode.Should().Be(HttpStatusCode.OK);

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var span = await db.Set<StateSpanEntity>().AsNoTracking().SingleAsync(s => s.LegacyId == PumpSuspensionSpanKeys.OfDeviceEvent(_id));
        (span.Category, span.StartTimestamp, span.EndTimestamp).Should().Be(("PumpMode", _at.UtcDateTime, _at.AddMinutes(30).UtcDateTime));
        (await RejectedUploadsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(WriteOrigin.Live)]
    [InlineData(WriteOrigin.Backfill)]
    public async Task A_write_for_no_caller_leaves_the_span_too(WriteOrigin origin)
    {
        await StoreMovedAsync(Path.V1ActivityPost);
        var stored = await StoredAsync();

        await WithTenantScopeAsync(async services =>
        {
            await services.GetRequiredService<IActivityService>().CreateActivitiesAsync(
                [new Activity { Id = _id, Type = "running", CreatedAt = Iso(_at), Duration = 60 }], origin);
            return true;
        });

        (await StoredAsync()).Should().Be(stored);
    }

    public enum StatusPath { V1Post, V3Post, V3Put, V3Patch, Socket }

    /// <summary>What a status makes a span of, under a key of its own: an override, a suspension, a loop mode.</summary>
    public enum Made { Override, Suspension, LoopMode }

    public static TheoryData<StatusPath, Made> StatusPaths
    {
        get
        {
            var paths = new TheoryData<StatusPath, Made>();
            foreach (var path in Enum.GetValues<StatusPath>())
            {
                foreach (var made in Enum.GetValues<Made>())
                    paths.Add(path, made);
            }

            return paths;
        }
    }

    private JsonObject Status(Made made, int reservoir = 100)
    {
        var at = Iso(_at);
        var status = new JsonObject
        {
            ["_id"] = _id,
            ["device"] = "it-loop",
            ["app"] = "it",
            ["created_at"] = at,
            ["date"] = _at.ToUnixTimeMilliseconds(),
            ["utcOffset"] = 0,
            ["pump"] = new JsonObject { ["clock"] = at, ["reservoir"] = reservoir, ["suspended"] = made == Made.Suspension },
            ["loop"] = new JsonObject { ["name"] = "Loop", ["timestamp"] = at },
        };
        if (made == Made.Override)
            status["override"] = new JsonObject { ["active"] = true, ["name"] = "Run", ["multiplier"] = 0.6, ["timestamp"] = at };
        if (made == Made.LoopMode)
            status["pump"]!["status"] = new JsonObject { ["status"] = "Closed Loop", ["timestamp"] = at };
        return status;
    }

    private async Task<Guid> MadeSpanAsync(Made made)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var prefix = made switch { Made.Override => _id, Made.Suspension => PumpSuspensionSpanKeys.StatusPrefix, _ => "pump-mode:" };
        return (await db.Set<StateSpanEntity>().AsNoTracking().Where(s => s.LegacyId!.StartsWith(prefix)).ToListAsync())
            .Should().ContainSingle().Subject.Id;
    }

    /// <summary>Stores the status, then moves the span it made to <paramref name="category"/>, as a person does.</summary>
    private async Task<Guid> StoreMovedStatusAsync(
        Made made, JsonObject status, StateSpanCategory category = StateSpanCategory.DataExclusion)
    {
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", new JsonArray(status))).EnsureSuccessStatusCode();
        var span = await MadeSpanAsync(made);
        await MoveAsync(span, category);
        return span;
    }

    private Task MoveToExclusionAsync(Guid span) => MoveAsync(span, StateSpanCategory.DataExclusion);

    private async Task MoveAsync(Guid span, StateSpanCategory category)
    {
        var moved = await AuthenticatedClient.PutAsJsonAsync($"/api/v4/state-spans/{span}", new
        {
            category = category.ToString(),
            state = "Moved",
            startMills = _at.ToUnixTimeMilliseconds(),
            endMills = _at.AddHours(1).ToUnixTimeMilliseconds(),
            metadata = new { reason = "bad sensor" },
        });
        moved.StatusCode.Should().Be(HttpStatusCode.OK, await moved.Content.ReadAsStringAsync());
        Broadcasts.Clear();
    }

    private async Task<StateSpanEntity> SpanAsync(Guid id)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await db.Set<StateSpanEntity>().AsNoTracking().SingleAsync(s => s.Id == id);
    }

    private async Task SendStatusAsync(HttpClient app, StatusPath path, JsonObject status, params string[] scopes)
    {
        if (path == StatusPath.Socket)
        {
            var ack = await SocketAsync(
                "devicestatus", LegacySocketEvent.DbUpdate,
                new JsonObject { ["_id"] = _id, ["data"] = new JsonObject { ["pump"] = status["pump"]!.DeepClone() } }, scopes);
            ack.ToJsonString().Should().Contain("success");
            return;
        }

        var (method, url, body) = path switch
        {
            StatusPath.V1Post => (HttpMethod.Post, "/api/v1/devicestatus", (JsonNode)new JsonArray(status)),
            StatusPath.V3Post => (HttpMethod.Post, "/api/v3/devicestatus", status),
            StatusPath.V3Put => (HttpMethod.Put, $"/api/v3/devicestatus/{_id}", status),
            _ => (HttpMethod.Patch, $"/api/v3/devicestatus/{_id}", new JsonObject { ["pump"] = status["pump"]!.DeepClone() }),
        };
        var response = await app.SendAsync(new HttpRequestMessage(method, url) { Content = JsonContent.Create(body) });
        var text = await response.Content.ReadAsStringAsync();
        ((int)response.StatusCode).Should().BeInRange(200, 201, text);
        text.Should().NotContain("nocturneError").And.NotContain("Moved").And.NotContain("bad sensor");
    }

    [Theory]
    [MemberData(nameof(StatusPaths))]
    public async Task A_data_exclusion_stays_when_an_app_sends_the_status_again(StatusPath path, Made made)
    {
        var id = await StoreMovedStatusAsync(made, Status(made));
        var stored = await SpanAsync(id);
        using var app = await UploaderAsync(Scope.DevicesReadWrite);

        await SendStatusAsync(app, path, Status(made, reservoir: 90), Scope.DevicesReadWrite);
        await SendStatusAsync(app, path, Status(made, reservoir: 80), Scope.DevicesReadWrite);

        (await SpanAsync(id)).Should().BeEquivalentTo(stored);
        Broadcasts.Sent.Should().NotContain(sent => sent.Contains(id.ToString()));
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.PumpSnapshots.AsNoTracking().Where(p => p.LegacyId == _id).Select(p => p.Reservoir).ToListAsync())
            .Should().Equal([80], "the rest of the status is stored");
        var row = (await RejectedUploadsAsync()).Should().ContainSingle().Subject;
        row.GetProperty("reason").GetString().Should().Be(Reason);
        row.GetProperty("recordType").GetString().Should().Be("device status");
        row.GetProperty("occurrences").GetInt32().Should().Be(2);
        (await OwnerNoticesAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData(Made.Override, StateSpanCategory.DataExclusion)]
    [InlineData(Made.Suspension, StateSpanCategory.DataExclusion)]
    [InlineData(Made.LoopMode, StateSpanCategory.DataExclusion)]
    [InlineData(Made.Override, StateSpanCategory.Exercise)]
    [InlineData(Made.Suspension, StateSpanCategory.PumpConnectivity)]
    [InlineData(Made.LoopMode, StateSpanCategory.PumpConnectivity)]
    public async Task The_span_of_a_status_stays_for_an_app_that_may_write_its_category_too(Made made, StateSpanCategory movedTo)
    {
        var id = await StoreMovedStatusAsync(made, Status(made), movedTo);
        var stored = await SpanAsync(id);
        using var app = await UploaderAsync(Scope.DevicesReadWrite, Scope.GlucoseReadWrite, Scope.TreatmentsReadWrite);

        await SendStatusAsync(app, StatusPath.V1Post, Status(made));

        (await SpanAsync(id)).Should().BeEquivalentTo(stored);
        (await RejectedUploadsAsync()).Should().ContainSingle();
    }

    /// <summary>A status with an override alone has no snapshot that holds its id, which can be longer than the one it is stored under.</summary>
    [Theory]
    [InlineData(StatusPath.V1Post, false)]
    [InlineData(StatusPath.V1Post, true)]
    [InlineData(StatusPath.V3Post, false)]
    [InlineData(StatusPath.V3Post, true)]
    [InlineData(StatusPath.V3Put, false)]
    [InlineData(StatusPath.V3Put, true)]
    [InlineData(StatusPath.V3Patch, false)]
    [InlineData(StatusPath.V3Patch, true)]
    public async Task A_data_exclusion_stays_when_an_app_sends_a_status_without_a_snapshot_again(StatusPath path, bool uuid)
    {
        var name = uuid ? Guid.NewGuid().ToString() : _id;
        using var app = await UploaderAsync(Scope.DevicesReadWrite);
        async Task SendAsync(int note)
        {
            var status = Status(Made.Override);
            status.Remove("pump");
            status.Remove("loop");
            status.Remove("_id");
            (status[path == StatusPath.V1Post ? "_id" : "identifier"], status["note"]) = (name, note);
            var response = path switch
            {
                StatusPath.V1Post => await app.PostAsJsonAsync("/api/v1/devicestatus", new JsonArray(status)),
                StatusPath.V3Put when note > 0 => await app.PutAsJsonAsync($"/api/v3/devicestatus/{name}", status),
                StatusPath.V3Patch when note > 0 => await app.PatchAsJsonAsync(
                    $"/api/v3/devicestatus/{name}", new JsonObject { ["override"] = status["override"]!.DeepClone() }),
                _ => await app.PostAsJsonAsync("/api/v3/devicestatus", status),
            };
            response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        }

        await SendAsync(0);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var id = await db.Set<StateSpanEntity>().Select(s => s.Id).SingleAsync();
        await MoveToExclusionAsync(id);
        var stored = await SpanAsync(id);

        await SendAsync(1);

        (await db.Set<StateSpanEntity>().AsNoTracking().ToListAsync()).Should().ContainSingle().Which.Should().BeEquivalentTo(stored);
        (await RejectedUploadsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task A_data_exclusion_stays_when_an_app_sends_the_v4_pump_snapshot_again()
    {
        using var app = await UploaderAsync(Scope.DevicesReadWrite);
        async Task SendAsync(int reservoir) => (await app.PostAsJsonAsync("/api/v4/device-status/pump", new[]
        {
            new { timestamp = _at, device = "it-loop", dataSource = "it-app", syncIdentifier = _id, reservoir, suspended = true },
        })).StatusCode.Should().Be(HttpStatusCode.Created);
        await SendAsync(100);
        var id = await MadeSpanAsync(Made.Suspension);
        await MoveToExclusionAsync(id);
        var stored = await SpanAsync(id);

        await SendAsync(90);

        (await SpanAsync(id)).Should().BeEquivalentTo(stored);
        (await RejectedUploadsAsync()).Should().ContainSingle().Which.GetProperty("reason").GetString().Should().Be(Reason);
    }

    [Fact]
    public async Task A_data_exclusion_stays_when_an_app_sends_the_pump_suspend_again()
    {
        using var app = await UploaderAsync(Scope.TreatmentsReadWrite);
        async Task SendAsync() => (await app.PostAsJsonAsync("/api/v1/treatments", new[]
        {
            new { _id, eventType = "Pump Suspend", created_at = Iso(_at), enteredBy = "it-app" },
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        await SendAsync();
        Guid id;
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            id = await db.Set<StateSpanEntity>().Where(s => s.LegacyId == PumpSuspensionSpanKeys.OfDeviceEvent(_id)).Select(s => s.Id).SingleAsync();
        await MoveToExclusionAsync(id);
        var stored = await SpanAsync(id);

        await SendAsync();

        (await SpanAsync(id)).Should().BeEquivalentTo(stored);
        (await RejectedUploadsAsync()).Should().ContainSingle().Which.GetProperty("reason").GetString().Should().Be(Reason);
    }

    [Fact]
    public async Task A_data_exclusion_stays_when_an_app_deletes_a_suspend_that_covered_the_status_it_came_from()
    {
        var id = await StoreMovedStatusAsync(Made.Suspension, Status(Made.Suspension));
        var stored = await SpanAsync(id);
        using var app = await UploaderAsync(Scope.TreatmentsReadWrite);
        var suspend = Guid.NewGuid().ToString("N")[..24];
        (await app.PostAsJsonAsync("/api/v1/treatments", new[]
        {
            new { _id = suspend, eventType = "Pump Suspend", created_at = Iso(_at.AddMinutes(-10)), enteredBy = "it-app" },
        })).EnsureSuccessStatusCode();

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<StateSpanEntity>().AnyAsync(s => s.LegacyId == PumpSuspensionSpanKeys.OfDeviceEvent(suspend))).Should().BeTrue();

        (await app.DeleteAsync($"/api/v1/treatments/{suspend}")).EnsureSuccessStatusCode();

        (await SpanAsync(id)).Should().BeEquivalentTo(stored);
        (await db.Set<StateSpanEntity>().AnyAsync(s => s.LegacyId == PumpSuspensionSpanKeys.OfDeviceEvent(suspend))).Should().BeFalse();
    }

    [Fact]
    public async Task An_app_that_may_write_statuses_alone_still_writes_over_the_override_of_its_status()
    {
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", new JsonArray(Status(Made.Override)))).EnsureSuccessStatusCode();
        var id = await MadeSpanAsync(Made.Override);
        (await AuthenticatedClient.PutAsJsonAsync($"/api/v4/state-spans/{id}", new
        {
            category = "Override",
            state = "Custom",
            startMills = _at.AddMinutes(20).ToUnixTimeMilliseconds(),
            metadata = new { name = "Other" },
        })).EnsureSuccessStatusCode();
        using var app = await UploaderAsync(Scope.DevicesReadWrite);

        await SendStatusAsync(app, StatusPath.V1Post, Status(Made.Override));

        (await SpanAsync(id)).StartTimestamp.Should().Be(_at.UtcDateTime);
        (await RejectedUploadsAsync()).Should().BeEmpty();
    }

    /// <summary>
    /// The second status opened the override again, so the first one, sent again, meets an override that starts later
    /// and a key that the moved span holds.
    /// </summary>
    [Fact]
    public async Task A_status_sent_again_before_the_next_one_of_its_override_is_stored()
    {
        var id = await StoreMovedStatusAsync(Made.Override, Status(Made.Override));
        var next = Status(Made.Override);
        var at = _at.AddMinutes(5);
        (next["_id"], next["created_at"], next["date"]) = (Guid.NewGuid().ToString("N")[..24], Iso(at), at.ToUnixTimeMilliseconds());
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", new JsonArray(next))).EnsureSuccessStatusCode();
        using var app = await UploaderAsync(Scope.DevicesReadWrite);

        await SendStatusAsync(app, StatusPath.V1Post, Status(Made.Override, reservoir: 80));

        var span = await SpanAsync(id);
        (span.Category, span.StartTimestamp, span.EndTimestamp).Should().Be(
            ("DataExclusion", _at.UtcDateTime, _at.AddHours(1).UtcDateTime));
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<StateSpanEntity>().AsNoTracking().Where(s => s.LegacyId == next["_id"]!.GetValue<string>()).Select(s => s.StartTimestamp).ToListAsync())
            .Should().Equal(at.UtcDateTime);
        (await RejectedUploadsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task An_app_that_may_write_statuses_alone_cannot_write_over_the_override_of_a_treatment()
    {
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new[]
        {
            new { _id, eventType = "Temporary Override", reason = "Sport", duration = 30, created_at = Iso(_at), enteredBy = "Loop" },
        })).EnsureSuccessStatusCode();
        var id = await MadeSpanAsync(Made.Override);
        var stored = await SpanAsync(id);
        using var app = await UploaderAsync(Scope.DevicesReadWrite);

        await SendStatusAsync(app, StatusPath.V1Post, Status(Made.Override));

        (await SpanAsync(id)).Should().BeEquivalentTo(stored);
        (await RejectedUploadsAsync()).Should().ContainSingle().Which.GetProperty("reason").GetString().Should().Contain("an override");
    }

    /// <summary>The suspension opens no span under the suspend, so the delete folds the status and its loop mode again.</summary>
    [Fact]
    public async Task A_moved_loop_mode_stays_when_an_app_deletes_the_suspend_that_covered_its_status()
    {
        using var app = await UploaderAsync(Scope.TreatmentsReadWrite);
        var suspend = Guid.NewGuid().ToString("N")[..24];
        (await app.PostAsJsonAsync("/api/v1/treatments", new[]
        {
            new { _id = suspend, eventType = "Pump Suspend", created_at = Iso(_at.AddMinutes(-10)), enteredBy = "it-app" },
        })).EnsureSuccessStatusCode();
        var status = Status(Made.LoopMode);
        status["pump"]!["suspended"] = true;
        status["pump"]!["status"]!["suspended"] = true;
        var id = await StoreMovedStatusAsync(Made.LoopMode, status);
        var stored = await SpanAsync(id);

        (await app.DeleteAsync($"/api/v1/treatments/{suspend}")).EnsureSuccessStatusCode();

        (await SpanAsync(id)).Should().BeEquivalentTo(stored);
        await MadeSpanAsync(Made.Suspension);
    }

    [Fact]
    public async Task A_data_exclusion_stays_when_the_suspend_it_came_from_is_deleted_and_restored()
    {
        object suspend = new { _id, eventType = "Pump Suspend", created_at = Iso(_at), enteredBy = "it-app" };
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new[] { suspend })).EnsureSuccessStatusCode();
        Guid id, row;
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            id = await db.Set<StateSpanEntity>().Where(s => s.LegacyId == PumpSuspensionSpanKeys.OfDeviceEvent(_id)).Select(s => s.Id).SingleAsync();
            row = await db.DeviceEvents.Where(e => e.LegacyId == _id).Select(e => e.Id).SingleAsync();
        }

        await MoveToExclusionAsync(id);
        var stored = await SpanAsync(id);
        (await AuthenticatedClient.DeleteAsync($"/api/v4/observations/device-events/{row}")).EnsureSuccessStatusCode();

        (await AuthenticatedClient.PostAsync($"/api/v4/observations/device-events/{row}/restore", null)).EnsureSuccessStatusCode();

        (await SpanAsync(id)).Should().BeEquivalentTo(stored);
    }

    [Fact]
    public async Task A_data_exclusion_stays_when_the_status_whose_override_it_was_a_copy_of_is_edited()
    {
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", new JsonArray(Status(Made.Override)))).EnsureSuccessStatusCode();
        var own = await MadeSpanAsync(Made.Override);
        var id = Guid.CreateVersion7();
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            db.Set<StateSpanEntity>().Add(new StateSpanEntity
            {
                Id = id,
                TenantId = Fixture.TenantId,
                Category = "DataExclusion",
                State = "Moved",
                Source = "other-app",
                StartTimestamp = _at.UtcDateTime,
                EndTimestamp = _at.AddHours(1).UtcDateTime,
                LegacyId = Guid.NewGuid().ToString("N")[..24],
            });
            await db.SaveChangesAsync();
            await db.LinkedRecords.Where(l => l.RecordId == own).ExecuteDeleteAsync();
            await DuplicateGroups.LinkAsync(db, RecordType.StateSpan, own, id);
        }

        var edited = Status(Made.Suspension);
        (await AuthenticatedClient.PutAsJsonAsync($"/api/v3/devicestatus/{_id}", edited)).EnsureSuccessStatusCode();

        (await SpanAsync(id)).IsDuplicate.Should().BeFalse("the exclusion is all that is left of the group");
        await using var after = Fixture.CreateDbContext(Fixture.TenantId);
        (await after.Set<StateSpanEntity>().AnyAsync(s => s.Id == own)).Should().BeFalse();
    }
}
