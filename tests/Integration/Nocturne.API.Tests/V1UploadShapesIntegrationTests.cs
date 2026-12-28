using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Legacy.Socket;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>The bodies Nightscout 15.0.9 stores on v1, sent through the whole request pipeline and read back.</summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class V1UploadShapesIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Id = "65a1b2c3d4e5f60718293a4c";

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
    [InlineData("insulin", "5,5", false)]
    [InlineData("insulin", "abc", true)]
    [InlineData("carbs", "abc", false)]
    [InlineData("carbs", "abc", true)]
    public async Task A_dose_that_cannot_be_read_leaves_the_stored_one(string field, string sent, bool put)
    {
        var meal = new Dictionary<string, object>
        {
            ["_id"] = Id,
            ["eventType"] = "Meal Bolus",
            ["insulin"] = 5.0,
            ["carbs"] = 40.0,
            ["created_at"] = RecentText,
        };
        await PostAsync("treatments", meal);

        meal[field] = sent;
        using var response = put
            ? await AuthenticatedClient.PutAsJsonAsync($"/api/v1/treatments/{Id}", meal)
            : await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", meal);
        await ReadAsync(response);

        var served = (await GetAsync("treatments")).EnumerateArray().Should().ContainSingle().Subject;
        served.GetProperty("insulin").GetDouble().Should().Be(5);
        served.GetProperty("carbs").GetDouble().Should().Be(40);
    }

    /// <summary>A temp basal follows each field that can be read, and keeps the stored value of the one that cannot.</summary>
    [Theory]
    [InlineData("absolute", "abc", 10, 1.5, 10)]
    [InlineData("rate", "abc", 10, 1.5, 10)]
    [InlineData("percent", "abc", 10, 1.5, 10)]
    [InlineData("absolute", 0.2, "abc", 0.2, 30)]
    public async Task An_unreadable_field_of_a_temp_basal_keeps_the_stored_value_of_that_field_alone(
        string field, object rate, object duration, double storedRate, double storedDuration)
    {
        await PostAsync("treatments", new { _id = Id, eventType = "Temp Basal", absolute = 1.5, duration = 30, created_at = RecentText });

        await PostAsync("treatments", new Dictionary<string, object>
        {
            ["_id"] = Id,
            ["eventType"] = "Temp Basal",
            [field] = rate,
            ["duration"] = duration,
            ["created_at"] = RecentText,
        });

        var served = (await GetAsync("treatments")).EnumerateArray().Should().ContainSingle().Subject;
        served.GetProperty("absolute").GetDouble().Should().Be(storedRate);
        served.GetProperty("duration").GetDouble().Should().Be(storedDuration);
    }

    [Theory]
    [InlineData("absolute", "abc", 30)]
    [InlineData("rate", "abc", 30)]
    [InlineData("absolute", 1.2, "abc")]
    public async Task A_new_temp_basal_with_an_unreadable_field_is_stored_without_a_made_up_rate(string field, object rate, object duration)
    {
        await PostAsync("treatments", new Dictionary<string, object>
        {
            ["eventType"] = "Temp Basal",
            [field] = rate,
            ["duration"] = duration,
            ["created_at"] = RecentText,
        });

        var served = (await GetAsync("treatments")).EnumerateArray().Should().ContainSingle().Subject;
        served.GetProperty("eventType").GetString().Should().Be("Temp Basal");
        served.TryGetProperty("absolute", out _).Should().BeFalse();
        served.TryGetProperty("rate", out _).Should().BeFalse();
    }

    [Fact]
    public async Task An_activity_stored_under_another_id_stays_editable_and_a_blank_id_is_refused()
    {
        await WithTenantScopeAsync(async services =>
            await services.GetRequiredService<IActivityService>().CreateActivitiesAsync(
                [new Activity { Id = "walk-7", Type = "walk", Description = "before", Duration = 30, CreatedAt = RecentText }], WriteOrigin.Live));

        using var edit = await AuthenticatedClient.PutAsJsonAsync(
            "/api/v1/activity", new { _id = "walk-7", type = "walk", description = "after", duration = 30, created_at = RecentText });
        using var blank = await AuthenticatedClient.PutAsJsonAsync(
            "/api/v1/activity", new { _id = " ", type = "walk", created_at = RecentText });

        edit.StatusCode.Should().Be(HttpStatusCode.OK, await edit.Content.ReadAsStringAsync());
        blank.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await GetAsync("activity")).EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("description").GetString().Should().Be("after");
    }

    [Fact]
    public async Task A_treatment_with_nothing_but_a_dose_that_cannot_be_read_is_answered_as_refused_beside_a_stored_one()
    {
        using var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new object[]
        {
            new { eventType = "Correction Bolus", insulin = "2,5U", created_at = Recent },
            new { eventType = "Correction Bolus", insulin = 1.5, created_at = Recent.AddMinutes(5) },
        });

        var answer = await ReadAsync(response);
        answer.GetRawText().Should().NotContain("2,5U");
        answer.GetArrayLength().Should().Be(2);
        answer[0].TryGetProperty("nocturneError", out _).Should().BeTrue();
        answer[1].TryGetProperty("nocturneError", out _).Should().BeFalse();
        (await GetAsync("treatments")).EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("insulin").GetDouble().Should().Be(1.5);
        Kept((await RejectedAsync()).Should().ContainSingle().Subject).GetProperty("insulin").GetString().Should().Be("2,5U");
    }

    /// <summary>What is stored without its dose tells the uploader and the owner, by each way a v1 client writes it.</summary>
    [Theory]
    [InlineData("Correction Bolus", "insulin", "notes", "hi", false)]
    [InlineData("Meal Bolus", "insulin", "carbs", 20, false)]
    [InlineData("Meal Bolus", "insulin", "carbs", 20, true)]
    [InlineData("Meal Bolus", "carbs", "insulin", 2, false)]
    [InlineData("Temp Basal", "absolute", "duration", 30, false)]
    [InlineData("Temp Basal", "duration", "absolute", 1.5, false)]
    [InlineData("Temp Basal", "absolute", "duration", 30, true)]
    public async Task A_treatment_stored_without_its_dose_is_told_to_the_uploader_and_the_owner(
        string eventType, string unreadable, string field, object value, bool put)
    {
        var sent = new Dictionary<string, object>
        {
            ["_id"] = Id,
            ["eventType"] = eventType,
            [unreadable] = "2,5U",
            [field] = value,
            ["created_at"] = RecentText,
        };

        // The second is a resend over what the first stored.
        foreach (var _ in new[] { 1, 2 })
        {
            using var response = put
                ? await AuthenticatedClient.PutAsJsonAsync("/api/v1/treatments", sent)
                : await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", sent);
            var answer = await ReadAsync(response);
            answer.GetRawText().Should().NotContain("2,5U");
            (answer.ValueKind == JsonValueKind.Array ? answer[0] : answer).GetProperty("nocturneError").GetString()
                .Should().Contain(unreadable == "absolute" ? "basal rate" : unreadable).And.Contain("the rest of the treatment is stored");
        }

        var served = (await GetAsync("treatments")).EnumerateArray().Should().ContainSingle().Subject;
        served.TryGetProperty("nocturneError", out _).Should().BeFalse();
        served.GetRawText().Should().NotContain("2,5U");
        var rejected = (await RejectedAsync()).Should().ContainSingle().Subject;
        rejected.Occurrences.Should().Be(2);
        Kept(rejected).GetProperty(unreadable).GetString().Should().Be("2,5U");
    }

    [Fact]
    public async Task A_treatment_whose_dose_is_read_from_another_field_or_sent_again_tells_nothing()
    {
        await PostAsync("treatments", new object[]
        {
            new { eventType = "Temp Basal", rate = "abc", absolute = 1.5, duration = 30, created_at = Recent },
            new { _id = Id, eventType = "Meal Bolus", insulin = "abc", carbs = 20, created_at = Recent.AddMinutes(1) },
            new { _id = Id, eventType = "Meal Bolus", insulin = 2, carbs = 20, created_at = Recent.AddMinutes(1) },
            new { eventType = "Note", notes = "hi", duration = "abc", created_at = Recent.AddMinutes(5) },
        });

        (await RejectedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task The_reason_stands_beside_the_treatment_it_is_about()
    {
        using var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new object[]
        {
            new { _id = "65a1b2c3d4e5f60718293a41", eventType = "Correction Bolus", insulin = "abc", created_at = Recent },
            new { _id = "65a1b2c3d4e5f60718293a42", eventType = "Correction Bolus", insulin = 1, created_at = Recent.AddMinutes(1) },
            new { _id = "65a1b2c3d4e5f60718293a43", eventType = "Meal Bolus", insulin = 1, carbs = "abc", created_at = Recent.AddMinutes(2) },
        });

        (await ReadAsync(response)).EnumerateArray()
            .Select(t => t.TryGetProperty("nocturneError", out var reason) ? reason.GetString()!.Contains("is stored") : (bool?)null)
            .Should().Equal(false, null, true);
    }

    [Fact]
    public async Task The_reason_stays_on_its_treatment_after_a_meal_that_is_answered_as_two()
    {
        using var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new object[]
        {
            new { _id = "65a1b2c3d4e5f60718293a41", eventType = "Meal Bolus", insulin = 2, carbs = 30, preBolus = 15, created_at = Recent },
            new { _id = "65a1b2c3d4e5f60718293a42", eventType = "Snack Bolus", insulin = "abc", carbs = 10, created_at = Recent.AddMinutes(1) },
            new { _id = "65a1b2c3d4e5f60718293a43", eventType = "Correction Bolus", insulin = 1, created_at = Recent.AddMinutes(2) },
        });

        (await ReadAsync(response)).EnumerateArray().Select(t => t.TryGetProperty("nocturneError", out _))
            .Should().Equal(false, false, true, false);
    }

    [Fact]
    public async Task A_treatment_without_an_id_sent_again_is_one_rejected_upload()
    {
        var sent = new { eventType = "Correction Bolus", insulin = "abc", notes = "hi", created_at = RecentText };
        await PostAsync("treatments", sent);
        await PostAsync("treatments", sent);

        (await RejectedAsync()).Should().ContainSingle().Which.Occurrences.Should().Be(2);
    }

    [Fact]
    public async Task An_answer_sent_back_with_the_dose_corrected_does_not_keep_the_reason()
    {
        await PostAsync("treatments", new { _id = Id, eventType = "Meal Bolus", insulin = "abc", carbs = 20, created_at = RecentText });

        await PostAsync("treatments", new { _id = Id, eventType = "Meal Bolus", insulin = 2, carbs = 20, nocturneError = "left out", created_at = RecentText });

        var served = (await GetAsync("treatments")).EnumerateArray().Should().ContainSingle().Subject;
        served.GetProperty("insulin").GetDouble().Should().Be(2);
        served.TryGetProperty("nocturneError", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_dose_a_nightscout_pull_cannot_read_is_no_rejected_upload()
    {
        await WithTenantScopeAsync(async services =>
        {
            using var pull = NightscoutPull.Begin();
            return await services.GetRequiredService<ITreatmentService>().CreateTreatmentsAsync(
                [new Treatment { Id = Id, EventType = "Meal Bolus", Carbs = 20, UnreadDoses = UnreadDoses.Insulin, CreatedAt = RecentText }]);
        });

        (await GetAsync("treatments")).GetArrayLength().Should().Be(1);
        (await RejectedAsync()).Should().BeEmpty();
    }

    /// <summary>v3 and the socket read a temp basal whose rate or length is no number, and refuse any other such dose.</summary>
    [Theory]
    [InlineData("v3")]
    [InlineData("v3 bulk")]
    [InlineData("v3 replace")]
    [InlineData("socket")]
    [InlineData("socket update")]
    public async Task A_length_that_cannot_be_read_is_shown_to_the_owner_as_it_was_sent_by_every_client(string client)
    {
        const string sent = "30 min 7";
        var body = new JsonObject
        {
            ["identifier"] = Id,
            ["_id"] = Id,
            ["eventType"] = "Temp Basal",
            ["absolute"] = 1.5,
            ["duration"] = sent,
            ["date"] = Recent.ToUnixTimeMilliseconds(),
            ["created_at"] = RecentText,
            ["utcOffset"] = 0,
            ["app"] = "synthetic",
        };
        var change = new JsonObject { ["duration"] = sent };
        var stored = body.DeepClone().AsObject();
        stored.Remove("duration");
        if (client is "v3 replace" or "socket update")
        {
            await PostAsync("treatments", stored);
            (await RejectedAsync()).Should().BeEmpty();
        }

        using var response = client switch
        {
            "v3" => await AuthenticatedClient.PostAsJsonAsync("/api/v3/treatments", body),
            "v3 bulk" => await AuthenticatedClient.PostAsJsonAsync("/api/v3/treatments/bulk", new JsonArray(
                new JsonObject { ["eventType"] = "Note", ["notes"] = "hi", ["created_at"] = RecentText }, body)),
            "v3 replace" => await AuthenticatedClient.PutAsJsonAsync($"/api/v3/treatments/{Id}", body),
            _ => null,
        };
        if (response is not null)
        {
            var answer = await response.Content.ReadAsStringAsync();
            response.IsSuccessStatusCode.Should().BeTrue(answer);
            answer.Should().NotContain(sent);
        }
        else
        {
            await WithTenantScopeAsync(async services =>
            {
                var treatments = services.GetServices<ILegacySocketCollection>().Single(c => c.Name == "treatments");
                if (client == "socket")
                    return (await treatments.AddAsync(body, CancellationToken.None)).Count > 0;
                var document = await treatments.FindAsync(Id, CancellationToken.None);
                return await document!.ChangeAsync(change, [], CancellationToken.None);
            });
        }

        Kept((await RejectedAsync()).Should().ContainSingle().Subject).GetProperty("duration").GetString().Should().Be(sent);
        (await GetAsync("treatments")).GetRawText().Should().NotContain(sent);
    }

    /// <summary>A patch keeps the stored length for one that is no number, and answers as Nightscout does.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(1_800_000L)]
    public async Task A_length_that_cannot_be_read_in_a_v3_patch_is_shown_to_the_owner(long? exactly)
    {
        await PostAsync("treatments", new { _id = Id, eventType = "Temp Basal", absolute = 1.5, duration = 30, durationInMilliseconds = exactly, created_at = Recent });

        using var response = await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/treatments/{Id}", new { duration = "45 min" });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be("""{"status":200}""");
        var rejected = (await RejectedAsync()).Should().ContainSingle().Subject;
        rejected.Reason.Should().Contain("duration").And.Contain("the rest of the treatment is stored").And.NotContain("45");
        Kept(rejected).GetProperty("duration").GetString().Should().Be("45 min");
        Kept(rejected).GetProperty("absolute").GetDouble().Should().Be(1.5);
        (await GetAsync("treatments")).EnumerateArray().Should().ContainSingle().Which.GetProperty("duration").GetDouble().Should().Be(30);

        using var readable = await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/treatments/{Id}", new { duration = 45, notes = "abc" });
        readable.StatusCode.Should().Be(HttpStatusCode.OK);
        (await RejectedAsync()).Should().ContainSingle().Which.Occurrences.Should().Be(1, "this one lost no dose");
    }

    /// <summary>v3 and the socket refuse a dose that is no number while they read it. The answer stays, and the owner is told.</summary>
    [Theory]
    [InlineData("v3", "insulin")]
    [InlineData("v3", "carbs")]
    [InlineData("v3 bulk", "insulin")]
    [InlineData("v3 replace", "insulin")]
    [InlineData("v3 patch", "insulin")]
    [InlineData("v3 patch", "carbs")]
    [InlineData("socket", "insulin")]
    [InlineData("socket", "carbs")]
    [InlineData("socket update", "insulin")]
    public async Task A_dose_that_a_client_is_refused_for_is_shown_to_the_owner_as_it_was_sent(string client, string field)
    {
        const string sent = "7 units";
        var stored = new JsonObject
        {
            ["identifier"] = Id,
            ["_id"] = Id,
            ["eventType"] = "Meal Bolus",
            ["insulin"] = 2,
            ["carbs"] = 20,
            ["date"] = Recent.ToUnixTimeMilliseconds(),
            ["created_at"] = RecentText,
            ["utcOffset"] = 0,
            ["app"] = "synthetic",
        };
        var body = stored.DeepClone().AsObject();
        body[field] = sent;
        var change = new JsonObject { ["notes"] = "changed", [field] = sent };
        var changes = client is "v3 replace" or "v3 patch" or "socket update";
        if (changes)
            await PostAsync("treatments", stored);

        // The second is a resend.
        foreach (var _ in new[] { 1, 2 })
        {
            using var response = client switch
            {
                "v3" => await AuthenticatedClient.PostAsJsonAsync("/api/v3/treatments", body),
                "v3 bulk" => await AuthenticatedClient.PostAsJsonAsync("/api/v3/treatments/bulk", new JsonArray(
                    new JsonObject { ["eventType"] = "Note", ["notes"] = "hi", ["created_at"] = RecentText }, body.DeepClone())),
                "v3 replace" => await AuthenticatedClient.PutAsJsonAsync($"/api/v3/treatments/{Id}", WithoutIds(body)),
                "v3 patch" => await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/treatments/{Id}", change),
                _ => null,
            };
            if (response is not null)
            {
                response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("message").GetString()
                    .Should().Be(client == "v3 patch" ? "Invalid request data" : $"Bad or missing {field} field");
                continue;
            }

            var refused = () => WithTenantScopeAsync(async services =>
            {
                var treatments = services.GetServices<ILegacySocketCollection>().Single(c => c.Name == "treatments");
                if (client == "socket")
                    return (await treatments.AddAsync(body.DeepClone().AsObject(), CancellationToken.None)).Count > 0;
                var document = await treatments.FindAsync(Id, CancellationToken.None);
                return await document!.ChangeAsync(change.DeepClone().AsObject(), [], CancellationToken.None);
            });
            await refused.Should().ThrowAsync<JsonException>();
        }

        var rejected = (await RejectedAsync()).Should().ContainSingle().Subject;
        rejected.Occurrences.Should().Be(2);
        rejected.Reason.Should().Contain(field).And.Contain("refused").And.NotContain(sent);
        var kept = Kept(rejected);
        kept.GetProperty(field).GetString().Should().Be(sent);
        kept.GetProperty(field == "insulin" ? "carbs" : "insulin").GetDouble().Should().Be(field == "insulin" ? 20 : 2);
        kept.GetProperty("eventType").GetString().Should().Be("Meal Bolus");
        kept.TryGetProperty("notes", out var notes).Should().Be(notes.ValueKind == JsonValueKind.Null, "a refused change changes nothing");
        kept.GetProperty("_id").GetString().Should().Be(Id);
        var served = (await GetAsync("treatments")).EnumerateArray().ToList();
        served.Should().HaveCount(changes ? 1 : 0);
        served.Should().OnlyContain(t => !t.GetRawText().Contains(sent) && !t.GetRawText().Contains("changed"));

        static JsonObject WithoutIds(JsonObject document)
        {
            var copy = document.DeepClone().AsObject();
            copy.Remove("_id");
            copy.Remove("identifier");
            return copy;
        }
    }

    /// <summary>A change does not repeat what an earlier write lost, so it does not take the place of that in the list.</summary>
    [Fact]
    public async Task A_refused_change_leaves_the_rejected_upload_of_the_same_treatment()
    {
        await PostAsync("treatments", new { _id = Id, eventType = "Meal Bolus", insulin = "2,5U", carbs = 20, created_at = Recent });

        using var response = await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/treatments/{Id}", new { carbs = "20 g" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var kept = (await RejectedAsync()).Select(Kept).ToList();
        kept.Should().HaveCount(2);
        kept.Should().ContainSingle(k => k.GetRawText().Contains("2,5U"));
        kept.Should().ContainSingle(k => k.GetProperty("carbs").ToString() == "20 g");
    }

    [Fact]
    public async Task A_rate_that_a_socket_update_sends_as_no_number_is_shown_to_the_owner()
    {
        await PostAsync("treatments", new { _id = Id, eventType = "Temp Basal", absolute = "1,5U", duration = 30, durationInMilliseconds = 1_800_000, created_at = Recent });

        await WithTenantScopeAsync(async services =>
        {
            var treatments = services.GetServices<ILegacySocketCollection>().Single(c => c.Name == "treatments");
            var document = await treatments.FindAsync(Id, CancellationToken.None);
            return await document!.ChangeAsync(new JsonObject { ["rate"] = "abc" }, [], CancellationToken.None);
        });

        var kept = (await RejectedAsync()).Select(r => Kept(r).GetRawText()).ToList();
        kept.Should().HaveCount(2).And.ContainSingle(k => k.Contains("abc")).And.ContainSingle(k => k.Contains("1,5U"));
    }

    /// <summary>Half a surrogate pair is no text a store takes. It is refused as before, and told with the half replaced.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_dose_with_half_a_surrogate_pair_is_refused_and_told(bool patch)
    {
        if (patch)
            await PostAsync("treatments", new { _id = Id, eventType = "Correction Bolus", insulin = 2, created_at = Recent });
        using var content = new StringContent(
            patch
                ? """{"insulin":"\ud800"}"""
                : $$"""{"eventType":"Correction Bolus","insulin":"\ud800","date":{{Recent.ToUnixTimeMilliseconds()}},"app":"synthetic"}""",
            Encoding.UTF8, "application/json");

        using var response = patch
            ? await AuthenticatedClient.PatchAsync($"/api/v3/treatments/{Id}", content)
            : await AuthenticatedClient.PostAsync("/api/v3/treatments", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Kept((await RejectedAsync()).Should().ContainSingle().Subject).GetProperty("insulin").GetString().Should().Be("\ufffd");
    }

    /// <summary>An app whose token may read treatments and not write them.</summary>
    private async Task<HttpClient> ReaderAsync()
    {
        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (subjectId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Reader");
        using var member = AuthTestHelpers.CreateAuthenticatedSubjectClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId));
        using var response = await member.PostAsJsonAsync("/api/auth/direct-grants", new { label = "reader", scopes = new[] { "treatments.read" } });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return AuthTestHelpers.CreateBearerClient(Fixture, (await ReadAsync(response)).GetProperty("token").GetString()!);
    }

    /// <summary>A text that is no UTF-8 is answered as before, and tells nothing.</summary>
    [Fact]
    public async Task A_v3_body_that_is_no_utf8_is_refused()
    {
        using var content = new ByteArrayContent(Encoding.Latin1.GetBytes(
            $$"""{"eventType":"Correction Bolus","insulin":"7 units","notes":"caf\u00e9","date":{{Recent.ToUnixTimeMilliseconds()}},"app":"synthetic"}"""
                .Replace("\\u00e9", "\u00e9")));
        content.Headers.ContentType = new("application/json");

        using var response = await AuthenticatedClient.PostAsync("/api/v3/treatments", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await RejectedAsync()).Should().BeEmpty();
    }

    /// <summary>A body refused for another field, one that is no JSON and one that deletes lose no dose. A caller who may not write tells the owner nothing.</summary>
    [Fact]
    public async Task A_refused_v3_body_that_loses_no_dose_is_no_rejected_upload()
    {
        var dose = new { identifier = Id, eventType = "Correction Bolus", insulin = "7 units", date = Recent.ToUnixTimeMilliseconds(), app = "synthetic" };
        foreach (var body in new[]
                 {
                     $$"""{"eventType":"Correction Bolus","insulin":2,"utcOffset":"abc","date":{{Recent.ToUnixTimeMilliseconds()}},"app":"synthetic"}""",
                     """{"eventType":"Correction Bolus","insulin":""",
                     $$"""{"identifier":"{{Id}}","isValid":false,"insulin":"7 units","date":{{Recent.ToUnixTimeMilliseconds()}},"app":"synthetic"}""",
                 })
        {
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await AuthenticatedClient.PostAsync("/api/v3/treatments", content);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        using var stranger = await ApiClient.PostAsJsonAsync("/api/v3/treatments", dose);
        stranger.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var reader = await ReaderAsync();
        using var refused = await reader.PostAsJsonAsync("/api/v3/treatments", dose);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await RejectedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_dose_in_a_form_the_store_refuses_is_kept_and_does_not_fail_the_batch()
    {
        using var content = new StringContent(
            $$"""
            [{"eventType":"Correction Bolus","insulin":1e200000,"created_at":"{{RecentText}}"},
             {"eventType":"Correction Bolus","insulin":{"a":1,"a":2},"date":{{Recent.AddMinutes(1).ToUnixTimeMilliseconds()}}},
             {"eventType":"Correction Bolus","insulin":1.5,"date":{{Recent.AddMinutes(2).ToUnixTimeMilliseconds()}}}]
            """, Encoding.UTF8, "application/json");
        using var response = await AuthenticatedClient.PostAsync("/api/v1/treatments", content);

        (await ReadAsync(response)).GetArrayLength().Should().Be(3);
        (await RejectedAsync()).Select(r => Kept(r).GetProperty("insulin").ToString().Replace(" ", ""))
            .Should().BeEquivalentTo("1e200000", """{"a":2}""");
    }

    private static JsonElement Kept(RejectedUpload upload) => JsonDocument.Parse(upload.Payload).RootElement;

    private async Task<IReadOnlyList<RejectedUpload>> RejectedAsync() =>
        [.. (await WithTenantScopeAsync(services => services.GetRequiredService<IRejectedUploadStore>().GetAsync(10, 0, default))).Data];

    [Fact]
    public async Task A_meal_moved_with_a_dose_that_cannot_be_read_is_answered_as_the_next_read_serves_it()
    {
        await PostAsync("treatments", new { _id = Id, eventType = "Meal Bolus", insulin = 5, carbs = 40, created_at = RecentText });

        using var response = await AuthenticatedClient.PutAsJsonAsync(
            $"/api/v1/treatments/{Id}",
            new { eventType = "Meal Bolus", insulin = "abc", carbs = 50, created_at = Recent.AddMinutes(10) });
        var answer = await ReadAsync(response);

        var served = (await GetAsync("treatments")).EnumerateArray().Should().ContainSingle().Subject;
        served.GetProperty("insulin").GetDouble().Should().Be(5);
        served.GetProperty("carbs").GetDouble().Should().Be(50);
        answer.GetProperty("insulin").GetDouble().Should().Be(5);
        answer.GetProperty("carbs").GetDouble().Should().Be(50);
        answer.GetProperty("created_at").GetString().Should().Be(served.GetProperty("created_at").GetString());
    }

    [Fact]
    public async Task A_treatment_saved_by_id_keeps_a_text_with_half_a_surrogate_pair()
    {
        using var content = new StringContent(
            $$"""{"eventType":"Note","notes":"important \ud83d edit","created_at":"{{RecentText}}"}""", Encoding.UTF8, "application/json");
        using var response = await AuthenticatedClient.PutAsync($"/api/v1/treatments/{Id}", content);
        await ReadAsync(response);

        (await GetAsync("treatments"))[0].GetProperty("notes").GetString().Should().Be("important \uFFFD edit");
    }

    [Fact]
    public async Task A_profile_stored_under_another_id_stays_editable()
    {
        const string stored = "profile-1A2B3C";
        var document = JsonSerializer.SerializeToNode(new
        {
            _id = stored,
            startDate = RecentText,
            defaultProfile = "Day",
            store = new { Day = new { dia = 5, units = "mg/dl", basal = new[] { new { time = "00:00", value = 0.8 } } } },
        })!.AsObject();
        await WithTenantScopeAsync(async services =>
            await services.GetServices<ILegacySocketCollection>().Single(c => c.Name == "profile")
                .AddAsync(document, CancellationToken.None));

        using var response = await AuthenticatedClient.PutAsJsonAsync("/api/v1/profile", document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_form_body_saves_a_food()
    {
        using var content = new StringContent($"_id={Id}&type=food&name=Apple&carbs=14", Encoding.UTF8, "application/x-www-form-urlencoded");
        using var response = await AuthenticatedClient.PutAsync("/api/v1/food", content);

        (await ReadAsync(response))[0].GetProperty("carbs").GetDouble().Should().Be(14);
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
        { "devicestatus", $"device=form&created_at={RecentText}&uploader[battery]=55", "uploader", """{"battery":55}""" },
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
