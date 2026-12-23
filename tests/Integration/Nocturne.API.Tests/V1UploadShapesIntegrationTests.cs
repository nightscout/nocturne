using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>The bodies Nightscout 15.0.9 stores on v1, sent through the whole request pipeline and read back.</summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class V1UploadShapesIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly DateTimeOffset Recent =
        DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(-30).ToUnixTimeSeconds());

    private static readonly string RecentText = Recent.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    [Fact]
    public async Task A_treatment_with_one_unreadable_value_is_stored_with_its_batch()
    {
        await PostAsync("treatments", new object[]
        {
            new { eventType = "Meal Bolus", carbs = 20, insulin = "abc", created_at = Recent },
            new { eventType = "Correction Bolus", insulin = 1.5, created_at = Recent.AddMinutes(5) },
        });

        var served = (await GetAsync("treatments")).EnumerateArray().ToList();
        served.Should().HaveCount(2);
        served.Single(t => t.GetProperty("eventType").GetString() == "Correction Bolus")
            .GetProperty("insulin").GetDouble().Should().Be(1.5);
        served.Single(t => t.GetProperty("eventType").GetString() == "Meal Bolus")
            .GetProperty("carbs").GetDouble().Should().Be(20);
    }

    [Theory]
    [InlineData("treatments")]
    [InlineData("devicestatus")]
    [InlineData("activity")]
    public async Task A_number_as_created_at_is_stored_as_the_time_it_names(string collection)
    {
        await PostAsync(collection, new[]
        {
            new { eventType = "Note", notes = "n", type = "walk", device = "d", created_at = Recent.ToUnixTimeMilliseconds() },
        });

        (await GetAsync(collection)).EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("created_at").GetString().Should().Be(RecentText);
    }

    [Fact]
    public async Task A_profile_with_a_number_as_its_start_is_stored_as_the_time_it_names()
    {
        await PostAsync("profile", new
        {
            startDate = Recent.ToUnixTimeMilliseconds(),
            defaultProfile = "Day",
            store = new { Day = new { dia = 5, units = "mg/dl", basal = new[] { new { time = "00:00", value = 0.8 } } } },
        });

        var served = (await GetAsync("profile")).EnumerateArray().Should().ContainSingle().Subject;
        DateTimeOffset.Parse(served.GetProperty("startDate").GetString()!).Should().Be(Recent);
    }

    [Fact]
    public async Task An_activity_is_dated_by_a_timestamp_that_is_text()
    {
        await PostAsync("activity", new { timestamp = RecentText, heartrate = 70 });

        (await GetAsync("activity")).EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("mills").GetInt64().Should().Be(Recent.ToUnixTimeMilliseconds());
    }

    public static TheoryData<string, string, string, string> Forms => new()
    {
        { "entries", $"type=sgv&sgv=123&date={Recent.ToUnixTimeMilliseconds()}", "sgv", "123" },
        { "treatments", $"eventType=Correction+Bolus&insulin=1.5&created_at={RecentText}", "insulin", "1.5" },
        { "devicestatus", $"device=form&created_at={RecentText}&uploader[battery]=55", "uploaderBattery", "55" },
        { "food", "type=quickpick&name=Form&hidden=false&position=2&foods[0][name]=Apple&foods[0][gi]=2", "position", "2" },
        { "activity", $"type=walk&duration=30&created_at={RecentText}", "duration", "30" },
    };

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task A_form_body_is_stored(string collection, string form, string field, string value)
    {
        using var content = new StringContent(form, Encoding.UTF8, "application/x-www-form-urlencoded");
        using var response = await AuthenticatedClient.PostAsync($"/api/v1/{collection}", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await GetAsync(collection)).EnumerateArray().Should().ContainSingle()
            .Which.GetProperty(field).GetRawText().Should().Be(value);
    }

    [Theory]
    [InlineData("{\"eventType\":\"Note\",\"notes\":\"n\"}", null)]
    [InlineData("eventType=Note&notes=n", "cross-site")]
    public async Task Json_named_a_form_and_a_form_from_another_site_are_refused(string body, string? site)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/treatments")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded"),
        };
        if (site is not null)
            request.Headers.Add("Sec-Fetch-Site", site);

        using var response = await AuthenticatedClient.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        (await GetAsync("treatments")).GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_treatment_saved_by_id_leaves_out_a_value_that_cannot_be_read()
    {
        const string id = "65a1b2c3d4e5f60718293a4c";
        using var response = await AuthenticatedClient.PutAsJsonAsync(
            $"/api/v1/treatments/{id}", new { eventType = "Meal Bolus", carbs = 20, insulin = "abc", created_at = Recent.ToUnixTimeMilliseconds() });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await GetAsync("treatments")).EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("created_at").GetString().Should().Be(RecentText);
    }

    [Theory]
    [InlineData("activity")]
    [InlineData("profile")]
    [InlineData("food")]
    public async Task A_save_under_a_malformed_id_stores_nothing(string collection)
    {
        using var response = await AuthenticatedClient.PutAsJsonAsync(
            $"/api/v1/{collection}", new { _id = "bad", type = "food", name = "n", created_at = RecentText });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Invalid _id format");
        (await GetAsync(collection)).EnumerateArray().Should().NotContain(d => d.GetProperty("_id").GetString() == "bad");
    }

    [Fact]
    public async Task Quick_picks_are_listed_from_position_zero()
    {
        await PostAsync("food", new object[]
        {
            new { type = "quickpick", name = "second", position = 1 },
            new { type = "quickpick", name = "last" },
            new { type = "quickpick", name = "first", position = 0 },
        });

        (await GetAsync("food/quickpicks")).EnumerateArray().Select(f => f.GetProperty("name").GetString())
            .Should().Equal("first", "second", "last");
    }

    [Fact]
    public async Task The_foods_of_a_quick_pick_are_served_as_sent()
    {
        await PostAsync("food", new
        {
            type = "quickpick",
            name = "snack",
            foods = new[]
            {
                new { _id = "65a1b2c3d4e5f60718293a4c", type = "food", category = "Fruit", subcategory = "Fresh", name = "Apple", gi = 2, carbs = 14.0, fat = 0, portions = 2.0 },
            },
        });

        var food = (await GetAsync("food/quickpicks"))[0].GetProperty("foods")[0];
        food.GetProperty("_id").GetString().Should().Be("65a1b2c3d4e5f60718293a4c");
        food.GetProperty("type").GetString().Should().Be("food");
        food.GetProperty("category").GetString().Should().Be("Fruit");
        food.GetProperty("subcategory").GetString().Should().Be("Fresh");
        food.GetProperty("gi").GetInt32().Should().Be(2);
        food.GetProperty("fat").GetInt32().Should().Be(0);
        food.GetProperty("carbs").GetDouble().Should().Be(14);
        food.GetProperty("portions").GetDouble().Should().Be(2);
    }

    [Fact]
    public async Task A_saved_food_is_created_replaced_and_answered_in_an_array()
    {
        const string id = "65a1b2c3d4e5f60718293a4c";

        var created = await PutFoodAsync(new { _id = id, name = "Apple", type = "food", carbs = 14 });
        created.GetArrayLength().Should().Be(1);
        created[0].GetProperty("_id").GetString().Should().Be(id);

        var saved = await PutFoodAsync(new object[]
        {
            new { _id = id, name = "Pear", type = "food", carbs = 15 },
            new { name = "Plum", type = "food" },
        });
        saved.EnumerateArray().Select(f => f.GetProperty("name").GetString()).Should().Equal("Pear", "Plum");

        (await GetAsync("food")).EnumerateArray().Select(f => f.GetProperty("name").GetString())
            .Should().BeEquivalentTo("Pear", "Plum");
        (await PutFoodAsync(Array.Empty<object>())).GetArrayLength().Should().Be(0);
    }

    /// <summary>A food stored without an id is served under its uuid, and v3 names it by the first 24 digits of that.</summary>
    [Fact]
    public async Task A_food_is_replaced_under_every_id_it_is_served_with()
    {
        var uuid = (await PutFoodAsync(new { name = "Apple" }))[0].GetProperty("_id").GetString()!;

        foreach (var id in new[] { uuid, uuid.Replace("-", "")[..24] })
            await PutFoodAsync(new { _id = id, name = "Pear" });

        (await GetAsync("food")).EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("name").GetString().Should().Be("Pear");
    }

    [Fact]
    public async Task A_food_saved_as_invalid_is_deleted()
    {
        const string id = "65a1b2c3d4e5f60718293a4c";
        await PutFoodAsync(new { _id = id, name = "Apple" });

        await PutFoodAsync(new { _id = id, name = "Apple", isValid = false });

        (await GetAsync("food")).GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_food_delete_answers_an_empty_object_and_refuses_a_malformed_id()
    {
        const string id = "65a1b2c3d4e5f60718293a4c";
        await PutFoodAsync(new { _id = id, name = "Apple" });

        for (var i = 0; i < 2; i++)
        {
            using var deleted = await AuthenticatedClient.DeleteAsync($"/api/v1/food/{id}");
            deleted.StatusCode.Should().Be(HttpStatusCode.OK);
            (await deleted.Content.ReadAsStringAsync()).Should().Be("{}");
        }

        (await GetAsync("food")).GetArrayLength().Should().Be(0);
        using var malformed = await AuthenticatedClient.DeleteAsync("/api/v1/food/bad");
        malformed.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task<JsonElement> PutFoodAsync(object body)
    {
        using var response = await AuthenticatedClient.PutAsJsonAsync("/api/v1/food", body);
        return await ReadAsync(response);
    }

    private async Task PostAsync(string collection, object body)
    {
        using var response = await AuthenticatedClient.PostAsJsonAsync($"/api/v1/{collection}", body);
        await ReadAsync(response);
    }

    private async Task<JsonElement> GetAsync(string path)
    {
        using var response = await AuthenticatedClient.GetAsync($"/api/v1/{path}");
        return await ReadAsync(response);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(body);
        return JsonSerializer.Deserialize<JsonElement>(body);
    }
}
