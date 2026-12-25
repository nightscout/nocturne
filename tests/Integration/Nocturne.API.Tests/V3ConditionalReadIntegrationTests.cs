using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A conditional read answers 304 only while the client holds what is stored, through the real writes that change it.
/// </summary>
[Collection(ApiIntegrationShards.Two)]
[Trait("Category", "Integration")]
public class V3ConditionalReadIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    /// <summary>Past the second of the last write, which no <c>Last-Modified</c> is sent in; the commit margin is zero here.</summary>
    private static Task NextSecondAsync() => Task.Delay(TimeSpan.FromMilliseconds(1100));

    private static async Task<HttpResponseMessage> ReadAsync(HttpClient client, string path, DateTimeOffset? since = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.IfModifiedSince = since;
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> ResultAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result");

    private static string Iso(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("food")]
    [InlineData("settings")]
    public async Task A_document_by_id_is_not_modified_until_it_is_written_and_gone_once_deleted(string collection)
    {
        var client = AuthenticatedClient;
        var id = Guid.NewGuid().ToString("N")[..24];
        var date = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        object Document(int carbs) => new
        {
            identifier = id,
            _id = id,
            key = id,
            date,
            app = "test",
            type = "food",
            name = "Apple",
            carbs,
        };
        var created = await client.PostAsJsonAsync($"/api/v3/{collection}", Document(20));
        created.IsSuccessStatusCode.Should().BeTrue(await created.Content.ReadAsStringAsync());
        await NextSecondAsync();
        var path = $"/api/v3/{collection}/{id}";
        var first = await ReadAsync(client, path);
        var lastModified = first.Content.Headers.LastModified;
        lastModified.Should().NotBeNull();
        ShouldAskAgain(first);

        var unchanged = await ReadAsync(client, path, lastModified);
        unchanged.StatusCode.Should().Be(HttpStatusCode.NotModified);
        (await unchanged.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
        ShouldAskAgain(unchanged);

        var put = await client.PutAsJsonAsync(path, Document(25));
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        var changed = await ReadAsync(client, path, lastModified);
        changed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ResultAsync(changed)).GetProperty("carbs").GetDouble().Should().Be(25);

        (await client.DeleteAsync(path)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadAsync(client, path, DateTimeOffset.UtcNow.AddDays(1))).StatusCode.Should().Be(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task A_meal_bolus_whose_newer_half_is_deleted_is_sent_again_although_its_stamp_goes_back()
    {
        var client = AuthenticatedClient;
        var id = Guid.NewGuid().ToString("N")[..24];
        var at = DateTimeOffset.UtcNow.AddMinutes(-10);
        (await client.PostAsJsonAsync("/api/v1/treatments", new[]
        {
            new { _id = id, eventType = "Meal Bolus", insulin = 2.0, carbs = 20.0, created_at = Iso(at), enteredBy = "loop" },
        })).EnsureSuccessStatusCode();
        Guid bolus;
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            bolus = await db.Boluses.Where(b => b.LegacyId == id).Select(b => b.Id).SingleAsync();
            await db.CarbIntakes.Where(c => c.LegacyId == id)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.SysUpdatedAt, DateTime.UtcNow.AddMinutes(-5)));
            await db.Boluses.Where(b => b.Id == bolus)
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.SysUpdatedAt, DateTime.UtcNow.AddMinutes(-3)));
        }
        var path = $"/api/v3/treatments/{id}";
        var held = await ResultAsync(await ReadAsync(client, path));
        held.GetProperty("insulin").GetDouble().Should().Be(2);
        var heldStamp = held.GetProperty("srvModified").GetInt64();

        (await client.DeleteAsync($"/api/v4/insulin/boluses/{bolus}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var after = await ReadAsync(client, path, DateTimeOffset.FromUnixTimeMilliseconds(heldStamp));
        after.StatusCode.Should().Be(HttpStatusCode.OK);
        after.Content.Headers.LastModified.Should().BeNull();
        var served = await ResultAsync(after);
        served.GetProperty("srvModified").GetInt64().Should().BeLessThanOrEqualTo(heldStamp, "a 304 compared on it would keep the deleted dose");
        (served.TryGetProperty("insulin", out var insulin) && insulin.ValueKind == JsonValueKind.Number && insulin.GetDouble() > 0)
            .Should().BeFalse("the dose is deleted");
        served.GetProperty("carbs").GetDouble().Should().Be(20);
    }

    [Theory]
    [InlineData("entries")]
    [InlineData("treatments")]
    [InlineData("devicestatus")]
    [InlineData("food")]
    [InlineData("settings")]
    [InlineData("profile")]
    public async Task A_search_that_names_a_condition_is_sent_every_document(string collection)
    {
        var client = AuthenticatedClient;
        var id = Guid.NewGuid().ToString("N")[..24];
        var at = DateTimeOffset.UtcNow.AddMinutes(-10);
        if (collection == "profile")
            await CreateStoreAsync(client, "Day", at, 4, isDefault: true);
        else
            (await client.PostAsJsonAsync($"/api/v3/{collection}", new
            {
                identifier = id,
                _id = id,
                key = id,
                date = at.ToUnixTimeMilliseconds(),
                created_at = Iso(at),
                app = "test",
                device = "test",
                type = collection == "entries" ? "sgv" : "food",
                sgv = 120,
                name = "Apple",
                carbs = 20,
                eventType = "Carb Correction",
                uploaderBattery = 80,
            })).IsSuccessStatusCode.Should().BeTrue();
        var path = $"/api/v3/{collection}?limit=5";
        var whole = await client.GetAsync(path);
        var documents = (await ResultAsync(whole)).GetRawText();
        (await ResultAsync(whole)).GetArrayLength().Should().BeGreaterThan(0);

        var conditions = new List<string> { "if-modified-since=2100-01-01T00:00:00Z" };
        if (whole.Headers.ETag is { } etag)
            conditions.Add($"if-none-match={Uri.EscapeDataString(etag.ToString())}");
        foreach (var condition in conditions)
        {
            var response = await ReadAsync(client, $"{path}&{condition}", DateTimeOffset.UtcNow.AddYears(1));

            response.StatusCode.Should().Be(HttpStatusCode.OK, condition);
            (await ResultAsync(response)).GetRawText().Should().Be(documents, condition);
        }
    }

    [Fact]
    public async Task A_profile_whose_newest_store_is_permanently_deleted_is_sent_again()
    {
        var client = AuthenticatedClient;
        var now = DateTimeOffset.UtcNow;
        await CreateStoreAsync(client, "Day", now.AddHours(-3), 4, isDefault: true);
        await CreateStoreAsync(client, "Night", now.AddHours(-2), 3);
        await NextSecondAsync();
        var newerNight = await CreateStoreAsync(client, "Night", now.AddHours(-1), 5);
        await NextSecondAsync();

        const string current = "/api/v1/profile/current";
        const string search = "/api/v3/profile?limit=1&sort$desc=created_at";
        var v1 = await ReadAsync(client, current);
        var lastModified = v1.Content.Headers.LastModified!.Value;
        var cursor = CursorOf(await client.GetAsync(search));
        (await ReadAsync(client, current, lastModified)).StatusCode.Should().Be(HttpStatusCode.NotModified, "nothing has changed yet");

        var erased = MongoObjectId.FromGuid(newerNight);
        (await client.DeleteAsync($"/api/v3/profile/{erased}?permanent=true")).StatusCode.Should().Be(HttpStatusCode.OK);
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.TherapySettings.IgnoreQueryFilters().AnyAsync(t => t.Id == newerNight)).Should().BeFalse("it is erased");

        var v1After = await ReadAsync(client, current, lastModified);
        v1After.StatusCode.Should().Be(HttpStatusCode.OK);
        DiaOfNight(await v1After.Content.ReadFromJsonAsync<JsonElement>()).Should().Be(3);
        var searched = await client.GetAsync(search);
        CursorOf(searched).Should().BeGreaterThan(cursor, "the delete is a change, although the stamps still served are older");

        var identifier = (await ResultAsync(searched)).EnumerateArray().Single().GetProperty("identifier").GetString();
        var byId = await ReadAsync(client, $"/api/v3/profile/{identifier}", lastModified);
        byId.StatusCode.Should().Be(HttpStatusCode.OK);
        byId.Content.Headers.LastModified.Should().BeNull();
        DiaOfNight(await ResultAsync(byId)).Should().Be(3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_a_share_cannot_read_when_a_profile_last_changed(bool share)
    {
        await CreateStoreAsync(AuthenticatedClient, "Day", DateTimeOffset.UtcNow.AddHours(-3), 4, isDefault: true);

        var change = await WithTenantScopeAsync(async services =>
        {
            if (share)
                services.GetRequiredService<ICategoryReadContext>().MarkShare();
            return await services.GetRequiredService<ICollectionLastModifiedReader>().ProfileChangeAsync(default);
        });

        change.Unreadable.Should().Be(share);
        change.At.HasValue.Should().Be(!share);
    }

    private static long CursorOf(HttpResponseMessage response) => long.Parse(response.Headers.ETag!.Tag.Trim('"'));

    private static void ShouldAskAgain(HttpResponseMessage response)
    {
        response.Headers.CacheControl!.NoCache.Should().BeTrue();
        response.Headers.CacheControl.Private.Should().BeTrue();
    }

    private static double DiaOfNight(JsonElement profile) =>
        profile.GetProperty("store").GetProperty("Night").GetProperty("dia").GetDouble();

    private static async Task<Guid> CreateStoreAsync(
        HttpClient client, string profileName, DateTimeOffset at, double dia, bool isDefault = false)
    {
        var response = await client.PostAsJsonAsync("/api/v4/profile/settings", new
        {
            timestamp = Iso(at),
            profileName,
            isDefault,
            dia,
            dataSource = "trio",
        });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }
}
