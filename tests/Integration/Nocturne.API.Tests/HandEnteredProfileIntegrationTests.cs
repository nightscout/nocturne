using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// Who may change which therapy profile through the v4 API, and that v4 and v1 serve the same values after an
/// edit, on real PostgreSQL.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class HandEnteredProfileIntegrationTests : ApiIntegrationTestBase
{
    private const string UploadedId = "5f8d0c1e8a7b4c3d9e5f2101";
    private static readonly string[] Schedules = ["basal", "carb-ratio", "sensitivity", "target-range"];

    private static readonly string[] Tables =
        ["therapy_settings", "basal_schedules", "carb_ratio_schedules", "sensitivity_schedules", "target_range_schedules"];

    private HttpClient _person = null!;

    public HandEnteredProfileIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        _person = await PersonAsync("Profile Owner");
    }

    private async Task<HttpClient> PersonAsync(string name, params string[] permissions)
    {
        await using var conn = await OpenPostgresAsync();
        var (subjectId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(
            conn, await AuthTestHelpers.GetTenantIdAsync(conn), name, permissions.Length == 0 ? null : permissions);
        return AuthTestHelpers.CreateBearerClient(Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId));
    }

    private static async Task<JsonObject> SummaryAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonObject>("/api/v4/profile/summary"))!;

    private static JsonObject NewestOf(JsonObject summary, string list, string profile) =>
        summary[list]!.AsArray().First(r => r!["profileName"]!.GetValue<string>() == profile)!.AsObject();

    private static double ValueOf(JsonObject schedule) =>
        schedule["entries"]![0]!["value"]!.GetValue<double>();

    private async Task EnterAsync() =>
        (await _person.PostAsJsonAsync("/api/v4/setup-hub/therapy/entry", new
        {
            glucoseUnits = "mg/dl",
            basal = new[] { new { time = "00:00", value = 0.8 } },
            carbRatio = new[] { new { time = "00:00", value = 10 } },
            sensitivity = new[] { new { time = "00:00", value = 45 } },
            targetRange = new[] { new { time = "00:00", low = 90, high = 120 } },
        })).StatusCode.Should().Be(HttpStatusCode.OK);

    private static object Upload(DateTimeOffset startDate) => new
    {
        _id = UploadedId,
        defaultProfile = "Loop",
        startDate = startDate.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
        mills = startDate.ToUnixTimeMilliseconds(),
        units = "mg/dl",
        enteredBy = "Loop",
        deviceToken = "remote-control-token",
        store = new Dictionary<string, object>
        {
            ["Loop"] = new
            {
                dia = 6,
                timezone = "UTC",
                units = "mg/dl",
                basal = new[] { new { time = "00:00", value = 1.1 } },
                carbratio = new[] { new { time = "00:00", value = 8.0 } },
                sens = new[] { new { time = "00:00", value = 40.0 } },
                target_low = new[] { new { time = "00:00", value = 95.0 } },
                target_high = new[] { new { time = "00:00", value = 105.0 } },
            },
        },
    };

    private static async Task<JsonObject> CurrentV1Async(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonObject>("/api/v1/profile/current"))!;

    [Fact]
    public async Task EachEdit_IsServedAlikeOnV4AndV1_AndTheVersionsBeforeStand()
    {
        await EnterAsync();
        object[] edits =
        [
            new { basal = new[] { new { time = "00:00", value = 0.9 } } },
            new { carbRatio = new[] { new { time = "00:00", value = 12 } } },
            new { sensitivity = new[] { new { time = "00:00", value = 50 } } },
            new { targetRange = new[] { new { time = "00:00", low = 100, high = 130 } } },
            new { dia = 4.5 },
        ];

        foreach (var edit in edits)
        {
            var body = System.Text.Json.JsonSerializer.SerializeToNode(edit)!.AsObject();
            body["profileName"] = "Default";
            body["versionId"] = NewestOf(await SummaryAsync(_person), "therapySettings", "Default")["id"]!.GetValue<string>();
            body["glucoseUnits"] = "mg/dl";
            (await _person.PostAsJsonAsync("/api/v4/profile/edit", body)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var summary = await SummaryAsync(_person);
        ValueOf(NewestOf(summary, "basalSchedules", "Default")).Should().Be(0.9);
        ValueOf(NewestOf(summary, "carbRatioSchedules", "Default")).Should().Be(12);
        ValueOf(NewestOf(summary, "sensitivitySchedules", "Default")).Should().Be(50);
        summary["carbRatioSchedules"]!.AsArray().Should().HaveCount(6);
        ValueOf(summary["carbRatioSchedules"]!.AsArray()[^1]!.AsObject()).Should().Be(10);
        summary["defaultProfileName"]!.GetValue<string>().Should().Be("Default");
        NewestOf(summary, "therapySettings", "Default")["dia"]!.GetValue<double>().Should().Be(4.5);
        ActionTimeOf(summary).Should().Be(("Profile", 4.5));

        var document = await CurrentV1Async(CreateAuthenticatedClient());
        document["defaultProfile"]!.GetValue<string>().Should().Be("Default");
        var store = document["store"]!["Default"]!;
        store["basal"]![0]!["value"]!.GetValue<double>().Should().Be(0.9);
        store["carbratio"]![0]!["value"]!.GetValue<double>().Should().Be(12);
        store["sens"]![0]!["value"]!.GetValue<double>().Should().Be(50);
        store["target_low"]![0]!["value"]!.GetValue<double>().Should().Be(100);
        store["target_high"]![0]!["value"]!.GetValue<double>().Should().Be(130);
        store["dia"]!.GetValue<double>().Should().Be(4.5);

        (await _person.PostAsJsonAsync("/api/v4/patient-record/insulins", new
        {
            name = "Rapid",
            insulinCategory = "RapidActing",
            role = "Bolus",
            dia = 5.5,
            isCurrent = true,
            isPrimary = true,
        })).StatusCode.Should().Be(HttpStatusCode.Created);
        ActionTimeOf(await SummaryAsync(_person)).Should().Be(("PrimaryInsulin", 5.5));
    }

    private static (string Source, double Hours) ActionTimeOf(JsonObject summary) =>
        (summary["actionTime"]!["source"]!.GetValue<string>(), summary["actionTime"]!["hours"]!.GetValue<double>());

    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    public async Task AnActionTimeOfZeroOrLess_IsABadRequest(double dia)
    {
        await EnterAsync();

        (await _person.PostAsJsonAsync("/api/v4/profile/edit", new
        {
            profileName = "Default",
            versionId = NewestOf(await SummaryAsync(_person), "therapySettings", "Default")["id"]!.GetValue<string>(),
            glucoseUnits = "mg/dl",
            dia,
        })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AnEditAndACopy_LeaveLastWeeksSchedulesAsTheyWere_WithAnUploadInBetween()
    {
        var app = CreateAuthenticatedClient();
        await EnterAsync();
        await using (var conn = await OpenPostgresAsync())
        {
            await conn.PinTenantAsync(await AuthTestHelpers.GetTenantIdAsync(conn), local: false);
            foreach (var table in Tables)
                await conn.ExecuteAsync($"UPDATE {table} SET timestamp = now() - interval '5 days'");
        }
        (await app.PostAsJsonAsync("/api/v1/profile", Upload(DateTimeOffset.UtcNow.AddDays(-3)))).StatusCode
            .Should().Be(HttpStatusCode.OK);
        await using (var conn = await OpenPostgresAsync())
        {
            await conn.PinTenantAsync(await AuthTestHelpers.GetTenantIdAsync(conn), local: false);
            await conn.ExecuteAsync("UPDATE therapy_settings SET is_default = (profile_name = 'Default')");
        }

        var from = DateTime.UtcNow.AddDays(-7).ToString("O");
        var to = DateTime.UtcNow.AddMinutes(-1).ToString("O");
        Task<string> LastWeek() => _person.GetStringAsync($"/api/v4/profile/active-schedules?from={from}&to={to}");
        var before = await LastWeek();
        before.Should().Contain("Default");

        (await _person.PostAsJsonAsync("/api/v4/profile/edit", new
        {
            profileName = "Default",
            versionId = NewestOf(await SummaryAsync(_person), "therapySettings", "Default")["id"]!.GetValue<string>(),
            glucoseUnits = "mg/dl",
            carbRatio = new[] { new { time = "00:00", value = 14 } },
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await LastWeek()).Should().Be(before);

        (await _person.PostAsJsonAsync("/api/v4/profile/copy", new { profileName = "Loop", newName = "Mine", makeDefault = false }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await LastWeek()).Should().Be(before);
    }

    [Fact]
    public async Task ACorrectionOfAListedSchedule_IsTakenFromAPerson_AndTheProfileStillReads()
    {
        var app = CreateAuthenticatedClient();
        (await app.PostAsJsonAsync("/api/v1/profile", Upload(DateTimeOffset.UtcNow.AddDays(-60)))).StatusCode
            .Should().Be(HttpStatusCode.OK);
        await using (var conn = await OpenPostgresAsync())
        {
            await conn.PinTenantAsync(await AuthTestHelpers.GetTenantIdAsync(conn), local: false);
            await conn.ExecuteAsync("UPDATE therapy_settings SET units = 'mmol'");
            await conn.ExecuteAsync("""UPDATE target_range_schedules SET entries_json = '[{"Time":"00:00","Low":5,"High":6}]'""");
            foreach (var table in Tables)
                await conn.ExecuteAsync(
                    $"UPDATE {table} SET sys_created_at = now() - interval '60 days', sys_updated_at = now() - interval '60 days'");
        }

        var listed = (await _person.GetFromJsonAsync<JsonArray>("/api/v4/profile/raw-mmol"))!.Single()!;
        (await _person.PostAsJsonAsync($"/api/v4/profile/raw-mmol/{listed["id"]}/correct", new
        {
            revision = (string)listed["revision"]!,
            glucoseUnits = "mg/dl",
            targetRange = new[] { new { time = "00:00", low = 90, high = 108 } },
        })).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await SummaryAsync(_person))["origins"]![0]!["updatedRecently"]!.GetValue<bool>()
            .Should().BeFalse("the person changed the schedule, not the app");
    }

    [Fact]
    public async Task ANullTimeBlock_IsABadRequest()
    {
        await EnterAsync();

        (await _person.PostAsJsonAsync("/api/v4/profile/edit", new
        {
            profileName = "Default",
            versionId = Guid.NewGuid(),
            glucoseUnits = "mg/dl",
            basal = new object?[] { null },
        })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task TwoPeopleWhoEditTheSameVersionAtOnce_CannotBothSave()
    {
        await EnterAsync();
        var version = NewestOf(await SummaryAsync(_person), "therapySettings", "Default")["id"]!.GetValue<string>();
        Task<HttpResponseMessage> Save(object edit)
        {
            var body = System.Text.Json.JsonSerializer.SerializeToNode(edit)!.AsObject();
            body["profileName"] = "Default";
            body["versionId"] = version;
            body["glucoseUnits"] = "mg/dl";
            return _person.PostAsJsonAsync("/api/v4/profile/edit", body);
        }

        var answers = await Task.WhenAll(
            Save(new { carbRatio = new[] { new { time = "00:00", value = 12 } } }),
            Save(new { basal = new[] { new { time = "00:00", value = 0.9 } } }));

        answers.Select(a => a.StatusCode).Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict]);
    }

    [Fact]
    public async Task AnUploadedProfile_IsRefusedToAPerson_OnEveryRoute_AndStaysTheAppsOwn()
    {
        var app = CreateAuthenticatedClient();
        (await app.PostAsJsonAsync("/api/v1/profile", Upload(DateTimeOffset.UtcNow.AddDays(-60)))).StatusCode
            .Should().Be(HttpStatusCode.OK);
        var summary = await SummaryAsync(_person);
        var settings = NewestOf(summary, "therapySettings", "Loop");
        summary["origins"]![0]!["isEditable"]!.GetValue<bool>().Should().BeFalse();

        (await _person.PostAsJsonAsync("/api/v4/profile/edit", new
        {
            profileName = "Loop",
            versionId = settings["id"]!.GetValue<string>(),
            glucoseUnits = "mg/dl",
            carbRatio = new[] { new { time = "00:00", value = 12 } },
        })).StatusCode.Should().Be(HttpStatusCode.Conflict);

        foreach (var (route, list) in Schedules.Append("settings").Zip(
                     ["basalSchedules", "carbRatioSchedules", "sensitivitySchedules", "targetRangeSchedules", "therapySettings"]))
        {
            var row = NewestOf(summary, list, "Loop").DeepClone();
            var id = row["id"]!.GetValue<string>();
            (await _person.PutAsJsonAsync($"/api/v4/profile/{route}/{id}", row)).StatusCode
                .Should().Be(HttpStatusCode.Conflict, $"PUT {route} is an edit of the app's profile");
            (await _person.DeleteAsync($"/api/v4/profile/{route}/{id}")).StatusCode
                .Should().Be(HttpStatusCode.Conflict, $"DELETE {route}");
            row["id"] = Guid.NewGuid().ToString();
            row["legacyId"] = null;
            (await _person.PostAsJsonAsync($"/api/v4/profile/{route}", row)).StatusCode
                .Should().Be(HttpStatusCode.Conflict, $"POST {route}");
            row["dataSource"] = "manual";
            (await app.PostAsJsonAsync($"/api/v4/profile/{route}", row)).StatusCode
                .Should().Be(HttpStatusCode.Conflict, $"POST {route} of a value entered by hand");
        }

        (await app.PostAsJsonAsync("/api/v4/profile/carb-ratio", new
        {
            profileName = "Loop",
            timestamp = DateTimeOffset.UtcNow,
            entries = new[] { new { time = "00:00", value = 9.0 } },
        })).StatusCode.Should().Be(HttpStatusCode.Created, "an app may upload its own profile");
        (await app.DeleteAsync($"/api/v4/profile/settings/{settings["id"]!.GetValue<string>()}")).StatusCode
            .Should().Be(HttpStatusCode.NoContent, "an app may delete a record of its own profile");
    }

    [Fact]
    public async Task ACopy_IsServedOnV1_KeepsTheUploadersRemoteControl_AndFollowsThe30DayRule()
    {
        var app = CreateAuthenticatedClient();
        (await app.PostAsJsonAsync("/api/v1/profile", Upload(DateTimeOffset.UtcNow.AddDays(-60)))).StatusCode
            .Should().Be(HttpStatusCode.OK);

        object Copy(bool makeDefault) => new { profileName = "Loop", newName = "Mine", makeDefault };
        (await _person.PostAsJsonAsync("/api/v4/profile/copy", Copy(true))).StatusCode
            .Should().Be(HttpStatusCode.Conflict, "the upload arrived just now");
        (await _person.PostAsJsonAsync("/api/v4/profile/copy", Copy(false))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _person.PostAsync("/api/v4/profile/set-default/Mine", null)).StatusCode.Should().Be(HttpStatusCode.Conflict);

        var document = await CurrentV1Async(app);
        document["defaultProfile"]!.GetValue<string>().Should().Be("Loop");
        document["deviceToken"]!.GetValue<string>().Should().Be("remote-control-token");
        var stores = document["store"]!.AsObject();
        stores.Select(s => s.Key).Should().BeEquivalentTo(["Loop", "Mine"]);
        stores["Mine"]!["carbratio"]!.ToJsonString().Should().Be(stores["Loop"]!["carbratio"]!.ToJsonString());
        stores["Mine"]!["sens"]!.ToJsonString().Should().Be(stores["Loop"]!["sens"]!.ToJsonString());

        await using (var conn = await OpenPostgresAsync())
        {
            await conn.PinTenantAsync(await AuthTestHelpers.GetTenantIdAsync(conn), local: false);
            foreach (var table in Tables)
            {
                await conn.ExecuteAsync(
                    $"UPDATE {table} SET sys_created_at = now() - interval '31 days', sys_updated_at = now() - interval '31 days' WHERE profile_name = 'Loop'");
            }
        }

        (await _person.PostAsync("/api/v4/profile/set-default/Mine", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await CurrentV1Async(app))["defaultProfile"]!.GetValue<string>().Should().Be("Mine");
    }

    [Fact]
    public async Task EditAndCopy_NeedTheTherapyWriteScope()
    {
        await EnterAsync();
        using var reader = await PersonAsync("Profile Reader", Scope.TherapyRead, Scope.GlucoseReadWrite);

        (await reader.PostAsJsonAsync("/api/v4/profile/edit", new
        {
            profileName = "Default",
            versionId = NewestOf(await SummaryAsync(reader), "therapySettings", "Default")["id"]!.GetValue<string>(),
            glucoseUnits = "mg/dl",
            basal = new[] { new { time = "00:00", value = 1 } },
        })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await reader.PostAsJsonAsync("/api/v4/profile/copy", new { profileName = "Default", newName = "Mine", makeDefault = false }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
