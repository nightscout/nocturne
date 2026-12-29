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
    private const string Reason = "This record is now stored as a data exclusion, and an upload cannot change that. The stored span was kept.";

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

    /// <summary>The event of the treatment is stored, so there is nothing to tell the owner.</summary>
    [Fact]
    public async Task A_pump_suspend_sent_again_leaves_its_moved_suspension_and_is_not_listed_as_rejected()
    {
        using var app = await UploaderAsync(Scope.TreatmentsReadWrite);
        var suspend = new[] { new { _id, eventType = "Pump Suspend", created_at = Iso(_at), enteredBy = "it-app" } };
        (await app.PostAsJsonAsync("/api/v1/treatments", suspend)).StatusCode.Should().Be(HttpStatusCode.OK);
        var key = PumpSuspensionSpanKeys.OfDeviceEvent(_id);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        await db.Set<StateSpanEntity>().Where(s => s.LegacyId == key).ExecuteUpdateAsync(set => set
            .SetProperty(s => s.Category, "DataExclusion").SetProperty(s => s.EndTimestamp, _at.AddHours(1).UtcDateTime));

        (await app.PostAsJsonAsync("/api/v1/treatments", suspend)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await db.Set<StateSpanEntity>().AsNoTracking().SingleAsync(s => s.LegacyId == key)).Category.Should().Be("DataExclusion");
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
}
