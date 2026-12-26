using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// One text longer than its column does not refuse an upload: a text that is only read is stored cut, a device's
/// type or serial names no device, a record whose identity or unit is too long is refused alone and kept in the
/// rejected uploads, and the other records of the upload are stored.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class LongTextUploadIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static string At(int minutesAgo) => Now.AddMinutes(-minutesAgo).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private static long MillsAt(int minutesAgo) => Now.AddMinutes(-minutesAgo).ToUnixTimeMilliseconds();

    private static string Long(char c, int length = 1200) => new(c, length);

    private async Task PostAsync(string path, object body, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await AuthenticatedClient.PostAsJsonAsync(path, body);
        response.StatusCode.Should().Be(expected, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_status_batch_is_stored_with_the_long_texts_cut_and_no_device_for_the_long_type()
    {
        object Status(int minutesAgo, string text) => new
        {
            device = "openaps://phone",
            created_at = At(minutesAgo),
            pump = new
            {
                manufacturer = text,
                model = text,
                serial = "SN-1",
                reservoir_display_override = text,
                clock = At(minutesAgo),
                pumpMode = text,
                reservoir = 80,
                status = new { status = text, bolusing = false, suspended = false },
            },
            uploader = new { name = text, type = text, battery = 70 },
        };

        await PostAsync("/api/v1/devicestatus", new[] { Status(10, Long('m')), Status(5, "Insulet") });

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var pumps = await db.Set<PumpSnapshotEntity>().OrderBy(p => p.Timestamp).ToListAsync();
        pumps.Should().HaveCount(2);
        var cut = pumps[0];
        (cut.Manufacturer, cut.Model, cut.ReservoirDisplay, cut.PumpStatus, cut.PumpMode)
            .Should().Be((Long('m', 128), Long('m', 128), Long('m', 64), Long('m', 64), Long('m', 64)));
        cut.DeviceId.Should().BeNull();
        pumps[1].DeviceId.Should().NotBeNull();

        var uploaders = await db.Set<UploaderSnapshotEntity>().OrderBy(u => u.Timestamp).ToListAsync();
        uploaders.Should().HaveCount(2);
        (uploaders[0].Name, uploaders[0].Type).Should().Be((Long('m', 256), Long('m', 128)));

        (await db.Set<DeviceEntity>().Select(d => d.Type).Distinct().ToListAsync())
            .Should().Equal(["Insulet"], "a cut type could make two pumps one");
    }

    [Fact]
    public async Task A_treatment_batch_is_stored_with_the_long_uploader_cut_and_no_device_for_the_long_serial()
    {
        object TempBasal(int minutesAgo, string enteredBy, string serial) => new
        {
            eventType = "Temp Basal",
            created_at = At(minutesAgo),
            duration = 30,
            absolute = 0.8,
            rate = 0.8,
            enteredBy,
            pumpType = "Omnipod",
            pumpSerial = serial,
        };

        await PostAsync("/api/v1/treatments", new[] { TempBasal(90, Long('u'), Long('s')), TempBasal(30, "phone", "SN-1") });

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var basals = await db.Set<TempBasalEntity>().OrderBy(b => b.Timestamp).ToListAsync();
        basals.Select(b => b.Device).Should().Equal(Long('u', 256), "phone");
        basals[0].DeviceId.Should().BeNull();
        basals[1].DeviceId.Should().NotBeNull();
        (await db.Set<DeviceEntity>().Select(d => d.Serial).ToListAsync()).Should().Equal("SN-1");
    }

    [Fact]
    public async Task A_long_food_type_is_stored_cut_as_the_food_line_of_its_treatment()
    {
        await PostAsync("/api/v1/treatments", new[]
        {
            new { eventType = "Meal Bolus", carbs = 30, foodType = Long('f'), created_at = At(20) },
            new { eventType = "Meal Bolus", carbs = 20, foodType = "toast", created_at = At(10) },
        });

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<TreatmentFoodEntity>().OrderByDescending(l => l.Carbs).Select(l => l.Note).ToListAsync())
            .Should().Equal(Long('f', 1000), "toast");
    }

    [Theory]
    [InlineData("devicestatus", "find[device]={0}")]
    [InlineData("devicestatus", "find[device]={0}&find[uploader.battery]=70")]
    [InlineData("devicestatus", "find[device][$in][]={0}")]
    [InlineData("devicestatus", "find[device][$ne]=phone")]
    [InlineData("devicestatus", "find[_id]=65f0000000000000000000d0&find[device]={0}")]
    [InlineData("entries", "find[device]={0}")]
    public async Task A_find_by_the_whole_long_device_name_lists_and_counts_the_same_records(string collection, string find)
    {
        var device = Long('d', 300);
        await PostAsync("/api/v1/devicestatus", new[] { device, "phone" }.Select((name, i) =>
            new { _id = $"65f0000000000000000000d{i}", device = name, created_at = At(10 - i), uploader = new { battery = 70 } }));
        await PostAsync("/api/v1/entries", new[] { device, "phone" }.Select((name, i) =>
            new { type = "sgv", sgv = 120, date = MillsAt(10 - i), dateString = At(10 - i), device = name }));
        var query = string.Format(find, device);

        var listed = JsonDocument.Parse(await AuthenticatedClient.GetStringAsync($"/api/v1/{collection}.json?count=10&{query}"));
        var counted = JsonDocument.Parse(await AuthenticatedClient.GetStringAsync($"/api/v1/count/{collection}/where?{query}"));

        listed.RootElement.EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("device").GetString().Should().Be(Long('d', 256));
        counted.RootElement[0].GetProperty("count").GetInt64().Should().Be(1);
    }

    [Fact]
    public async Task A_find_by_the_whole_long_device_name_matches_the_activities_that_hold_it_cut_and_whole()
    {
        var device = Long('d', 300);
        await PostAsync("/api/v1/activity", new object[]
        {
            new { type = "hr-bpm", timeStamp = MillsAt(10), bpm = 70, device },
            new { type = "hr-bpm", timeStamp = MillsAt(9), bpm = 71, device = "watch" },
            new { type = "Exercise", created_at = At(8), duration = 10, device },
        });

        var listed = JsonDocument.Parse(await AuthenticatedClient.GetStringAsync($"/api/v1/activity?count=10&find[device]={device}"));
        var counted = JsonDocument.Parse(await AuthenticatedClient.GetStringAsync($"/api/v1/count/activity/where?find[device]={device}"));

        listed.RootElement.EnumerateArray().Select(a => a.GetProperty("device").GetString()).Should().BeEquivalentTo([device[..255], device]);
        counted.RootElement[0].GetProperty("count").GetInt64().Should().Be(2);
    }

    [Fact]
    public async Task Deleting_statuses_by_the_whole_long_device_name_deletes_only_its_own()
    {
        var device = Long('d', 300);
        await PostAsync("/api/v1/devicestatus", new[] { device, "phone" }.Select((name, i) =>
            new { device = name, created_at = At(10 - i), uploader = new { battery = 70 } }));

        var deleted = await AuthenticatedClient.DeleteAsync($"/api/v1/devicestatus/*?find[device]={device}");
        deleted.StatusCode.Should().Be(HttpStatusCode.OK, await deleted.Content.ReadAsStringAsync());

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<UploaderSnapshotEntity>().Select(u => u.Device).ToListAsync()).Should().Equal("phone");
    }

    [Fact]
    public async Task An_entry_batch_sent_twice_under_a_long_device_name_is_stored_once()
    {
        object[] batch =
        [
            new { type = "sgv", sgv = 120, date = MillsAt(10), dateString = At(10), device = Long('d') },
            new { type = "sgv", sgv = 125, date = MillsAt(5), dateString = At(5), device = "phone" },
        ];

        await PostAsync("/api/v1/entries", batch);
        await PostAsync("/api/v1/entries", batch);

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<SensorGlucoseEntity>().OrderBy(e => e.Timestamp).Select(e => e.Device).ToListAsync())
            .Should().Equal(Long('d', 256), "phone");
    }

    [Fact]
    public async Task An_activity_batch_is_stored_with_the_long_device_cut()
    {
        object HeartRate(int minutesAgo, string device) =>
            new { type = "hr-bpm", timeStamp = MillsAt(minutesAgo), bpm = 70, device, enteredBy = device };

        await PostAsync("/api/v1/activity", new[] { HeartRate(10, Long('w')), HeartRate(5, "watch") });

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<HeartRateEntity>().OrderBy(h => h.Timestamp).Select(h => new { h.Device, h.EnteredBy }).ToListAsync())
            .Should().Equal(
                new { Device = (string?)Long('w', 255), EnteredBy = (string?)Long('w', 255) },
                new { Device = (string?)"watch", EnteredBy = (string?)"watch" });
    }

    [Fact]
    public async Task A_profile_is_stored_with_the_long_uploader_cut()
    {
        await PostAsync("/api/v1/profile", new
        {
            defaultProfile = "Default",
            startDate = At(60),
            mills = MillsAt(60),
            units = "mg/dl",
            enteredBy = Long('p'),
            store = new Dictionary<string, object>
            {
                ["Default"] = new
                {
                    dia = 4,
                    timezone = "UTC",
                    units = "mg/dl",
                    basal = new[] { new { time = "00:00", value = 0.5, timeAsSeconds = 0 } },
                },
            },
        });

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<TherapySettingsEntity>().Select(t => t.EnteredBy).ToListAsync()).Should().Equal(Long('p', 100));
        (await db.Set<BasalScheduleEntity>().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_food_batch_is_stored_with_the_long_texts_cut()
    {
        object Food(string text) => new { type = "food", name = text, category = text, subcategory = text, unit = text, portion = 1, carbs = 10 };

        await PostAsync("/api/v1/food", new[] { Food(Long('f')), Food("Oats") });

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var foods = await db.Set<FoodEntity>().OrderByDescending(f => f.Name.Length).ToListAsync();
        foods.Should().HaveCount(2);
        (foods[0].Name, foods[0].Category, foods[0].Subcategory, foods[0].Unit)
            .Should().Be((Long('f', 500), Long('f', 200), Long('f', 200), Long('f', 30)));
        foods[1].Name.Should().Be("Oats");
    }

    [Fact]
    public async Task A_settings_document_is_stored_with_the_long_texts_cut()
    {
        var text = Long('t');
        await PostAsync("/api/v3/settings",
            new { key = "long-text", date = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), value = "kept", app = text, device = text, enteredBy = text, notes = text },
            HttpStatusCode.Created);

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var stored = await db.Set<SettingsEntity>().SingleAsync(s => s.Key == "long-text");
        (stored.App, stored.Device, stored.EnteredBy, stored.Notes)
            .Should().Be((Long('t', 200), Long('t', 200), Long('t', 200), Long('t', 1000)));
    }

    [Fact]
    public async Task Deleting_a_source_by_its_whole_name_deletes_the_records_that_hold_it_cut()
    {
        var device = "rig-".PadRight(300, 'x');
        object Status(int minutesAgo, string name) => new
        {
            device = name,
            created_at = At(minutesAgo),
            loop = new { name = "Loop", timestamp = At(minutesAgo) },
        };
        await PostAsync("/api/v1/devicestatus", new[] { Status(10, device), Status(5, "phone") });

        var deleted = await AuthenticatedClient.DeleteAsync($"/api/v4/services/data-sources/{device}");
        deleted.StatusCode.Should().Be(HttpStatusCode.OK, await deleted.Content.ReadAsStringAsync());

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<ApsSnapshotEntity>().Select(a => a.Device).ToListAsync()).Should().Equal("phone");
    }

    [Fact]
    public async Task A_v3_entry_sent_again_under_a_long_device_name_is_a_duplicate()
    {
        object Entry(string device) =>
            new { type = "sgv", sgv = 120, date = MillsAt(10), device, app = "xdrip" };

        await PostAsync("/api/v3/entries", Entry(Long('d', 300)), HttpStatusCode.Created);
        await PostAsync("/api/v3/entries", Entry(Long('d', 300)));

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<SensorGlucoseEntity>().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_v3_temp_basal_sent_again_under_a_long_app_name_is_a_duplicate()
    {
        var body = new
        {
            _id = "65f0000000000000000000e1",
            eventType = "Temp Basal",
            date = MillsAt(30),
            duration = 30,
            absolute = 0.8,
            rate = 0.8,
            app = Long('a', 300),
        };

        await PostAsync("/api/v3/treatments", body, HttpStatusCode.Created);
        await PostAsync("/api/v3/treatments", body);

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<TempBasalEntity>().CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData("app")]
    [InlineData("device")]
    public async Task A_v3_settings_document_put_again_with_a_long_name_is_replaced_and_another_name_is_refused(string field)
    {
        async Task<HttpStatusCode> PutAsync(string name, string value)
        {
            var body = new Dictionary<string, object>
            {
                ["key"] = "long-text",
                ["date"] = MillsAt(10),
                ["value"] = value,
                [field] = name,
            };
            return (await AuthenticatedClient.PutAsJsonAsync("/api/v3/settings/long-text", body)).StatusCode;
        }

        (await PutAsync(Long('t', 300), "first")).Should().Be(HttpStatusCode.Created);
        (await PutAsync(Long('t', 300), "second")).Should().Be(HttpStatusCode.OK);
        (await PutAsync(Long('o', 300), "third")).Should().Be(HttpStatusCode.BadRequest);

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<SettingsEntity>().SingleAsync(s => s.Key == "long-text")).Value.Should().Contain("second");
    }

    private static object Heart(int minutesAgo, string source) =>
        new { type = "hr-bpm", timeStamp = MillsAt(minutesAgo), bpm = 70, data_source = source };

    private static object Sleep(int minutesAgo, string id, string source = "watch") =>
        new { _id = id, type = "sleep", created_at = At(minutesAgo), duration = 10, data_source = source };

    private static object ProfileDocument(string id, string name = "Default", string timezone = "UTC", string units = "mg/dl", string? startDate = null) => new
    {
        _id = id,
        defaultProfile = name,
        startDate = startDate ?? At(60),
        units,
        store = new Dictionary<string, object>
        {
            [name] = new { dia = 4, timezone, units, basal = new[] { new { time = "00:00", value = 0.5, timeAsSeconds = 0 } } },
        },
    };

    private const string GoodId = "65f0000000000000000000a1";
    private const string OtherId = "65f0000000000000000000a2";

    public static TheoryData<string, string, object, object, string> RefusedRecords => new()
    {
        { "entries", "entry", new { _id = Long('i', 300), type = "sgv", sgv = 120, date = MillsAt(10) }, new { _id = GoodId, type = "sgv", sgv = 125, date = MillsAt(5) }, "_id" },
        { "entries", "entry", new { _id = OtherId, type = "mbg", mbg = 120, date = MillsAt(10), data_source = Long('s', 300) }, new { _id = GoodId, type = "sgv", sgv = 125, date = MillsAt(5) }, "data_source" },
        { "activity", "activity", Heart(10, Long('s', 300)), Heart(5, "watch"), "data_source" },
        { "activity", "activity", Sleep(100, OtherId, Long('s', 300)), Sleep(50, GoodId), "data_source" },
        { "profile", "profile", ProfileDocument(OtherId, name: Long('n', 101)), ProfileDocument(GoodId), "profile name" },
        { "profile", "profile", ProfileDocument(OtherId, timezone: Long('z', 65)), ProfileDocument(GoodId), "timezone" },
        { "profile", "profile", ProfileDocument(OtherId, units: Long('u', 11)), ProfileDocument(GoodId), "units" },
        { "profile", "profile", ProfileDocument(OtherId, startDate: Long('d', 51)), ProfileDocument(GoodId), "startDate" },
        { "food", "food", new { type = "food", name = "Rice", data_source = Long('s', 51), carbs = 10 }, new { type = "food", name = "Oats", carbs = 10 }, "data_source" },
    };

    [Theory]
    [MemberData(nameof(RefusedRecords))]
    public async Task A_record_with_a_long_text_that_cannot_be_cut_is_refused_alone_and_kept(
        string collection, string recordType, object refused, object good, string field)
    {
        for (var sent = 0; sent < 2; sent++)
        {
            var response = await AuthenticatedClient.PostAsJsonAsync($"/api/v1/{collection}", new[] { refused, good, refused });
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            var echo = JsonDocument.Parse(body).RootElement;
            echo.GetArrayLength().Should().Be(3);
            foreach (var at in new[] { 0, 2 })
                echo[at].GetProperty("nocturneError").GetString().Should().StartWith($"The {field} is longer than");
            echo[1].TryGetProperty("nocturneError", out _).Should().BeFalse();
        }

        var alone = await AuthenticatedClient.PostAsJsonAsync($"/api/v1/{collection}", new[] { refused });
        alone.StatusCode.Should().Be(HttpStatusCode.OK, await alone.Content.ReadAsStringAsync());

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var kept = await db.RejectedUploads.SingleAsync();
        (kept.RecordType, kept.Occurrences, kept.Payload).Should().Be(
            (recordType, 5, "{}"), "who reads the list need not be allowed to read the record");
        (collection switch
        {
            "entries" => await db.Set<SensorGlucoseEntity>().CountAsync() + await db.Set<MeterGlucoseEntity>().CountAsync(),
            "activity" => await db.Set<HeartRateEntity>().CountAsync() + await db.Set<SleepSessionEntity>().CountAsync(),
            "profile" => await db.Set<TherapySettingsEntity>().CountAsync(),
            _ => await db.Set<FoodEntity>().CountAsync(),
        }).Should().Be(collection == "food" ? 2 : 1, "only the good record is stored, a food without an id once per upload");
    }

    public static TheoryData<string, object, string> RefusedV3Documents => new()
    {
        { "entries", new { _id = Long('i', 300), type = "sgv", sgv = 120, date = MillsAt(10), device = "rig", app = "app" }, "_id" },
        { "devicestatus", new { _id = Long('i', 300), date = MillsAt(10), device = "rig", app = "app", uploader = new { battery = 70 } }, "_id" },
        { "devicestatus", new { _id = Long('i', 300), date = MillsAt(10), device = "rig", app = "app", @override = new { active = true, name = "Run", timestamp = At(10) } }, "_id" },
        { "food", new { type = "food", name = "Rice", date = MillsAt(10), data_source = Long('s', 51), app = "app" }, "data_source" },
        { "settings", new { key = Long('k', 501), date = MillsAt(10), app = "app", value = "x" }, "key" },
        { "settings", new[] { new { key = "k", date = MillsAt(10), created_at = Long('c', 51), app = "app", value = "x" } }, "created_at" },
    };

    [Theory]
    [MemberData(nameof(RefusedV3Documents))]
    public async Task A_v3_document_with_a_long_text_that_cannot_be_cut_is_refused_with_its_reason(
        string collection, object document, string field)
    {
        var response = await AuthenticatedClient.PostAsJsonAsync($"/api/v3/{collection}", document);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain($"The {field} is longer than");
    }

    /// <summary>A v3 document alone is stored under the text of its date (<see cref="Filters.V3UploadDateAttribute"/>), so nothing long is left to refuse.</summary>
    [Fact]
    public async Task A_v3_settings_document_with_a_long_created_at_is_stored_with_its_date()
    {
        var date = MillsAt(10);

        await PostAsync(
            "/api/v3/settings", new { key = "k", date, created_at = Long('c', 51), app = "app", value = "x" }, HttpStatusCode.Created);

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Settings.SingleAsync(s => s.Key == "k")).CreatedAt
            .Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(date).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"));
    }

    [Fact]
    public async Task An_edit_that_names_a_long_unit_is_refused_and_changes_nothing()
    {
        await PostAsync("/api/v1/profile", ProfileDocument(GoodId));

        var response = await AuthenticatedClient.PutAsJsonAsync("/api/v1/profile", ProfileDocument(GoodId, units: Long('u', 11)));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<TherapySettingsEntity>().Select(t => t.Units).ToListAsync()).Should().Equal("mg/dl");
        (await db.RejectedUploads.SingleAsync()).RecordType.Should().Be("profile", "the owner is told of a refused edit too");
    }

    [Fact]
    public async Task A_long_start_date_that_names_a_time_keeps_its_time()
    {
        const string long_ = "Thu Dec 10 2026 08:00:00 GMT+1100 (Australian Eastern Daylight Time)";
        await PostAsync("/api/v1/profile", ProfileDocument(GoodId, startDate: long_));

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var stored = await db.Set<TherapySettingsEntity>().SingleAsync();
        (stored.StartDate, stored.Timestamp).Should().Be(
            ("2026-12-09T21:00:00.000Z", new DateTime(2026, 12, 9, 21, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public async Task Refused_records_with_one_cause_are_one_rejected_upload()
    {
        for (var i = 0; i < 3; i++)
            await PostAsync("/api/v1/entries", new[]
            {
                new { _id = $"65f0000000000000000000b{i}", type = "sgv", sgv = 120, date = MillsAt(10 + i), data_source = Long('s', 300) },
            });

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.RejectedUploads.SingleAsync()).Occurrences.Should().Be(3);
    }

    [Fact]
    public async Task Each_refused_profile_is_a_rejected_upload_of_its_own()
    {
        foreach (var id in new[] { GoodId, OtherId, OtherId })
            await PostAsync("/api/v1/profile", ProfileDocument(id, units: Long('u', 11)));

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.RejectedUploads.Select(r => r.Occurrences).ToListAsync()).Should().BeEquivalentTo([1, 2]);
    }

    public static TheoryData<string, object[], int> V3Arrays => new()
    {
        { "entries/bulk", [new { _id = GoodId, type = "sgv", sgv = 125, date = MillsAt(5) }, new { _id = Long('i', 300), type = "sgv", sgv = 120, date = MillsAt(10) }], 1 },
        { "devicestatus", [new { _id = GoodId, device = "rig", app = "app", date = MillsAt(5), uploader = new { battery = 71 } }, new { _id = Long('i', 300), device = "rig", app = "app", date = MillsAt(10), uploader = new { battery = 70 } }], 1 },
        { "food", [new { type = "food", name = "Oats", date = MillsAt(5) }, new { type = "food", name = "Rice", date = MillsAt(5), data_source = Long('s', 51) }], 1 },
        { "profile", [ProfileDocument(GoodId), ProfileDocument(OtherId, units: Long('u', 11))], 1 },
    };

    [Theory]
    [MemberData(nameof(V3Arrays))]
    public async Task A_v3_array_names_the_reason_beside_the_document_it_refused(string path, object[] documents, int refusedAt)
    {
        var response = await AuthenticatedClient.PostAsJsonAsync($"/api/v3/{path}", documents);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, body);
        var root = JsonDocument.Parse(body).RootElement;
        var echo = root.ValueKind == JsonValueKind.Array ? root : root.GetProperty("result");
        echo.EnumerateArray().Select(e => e.TryGetProperty("nocturneError", out _))
            .Should().Equal(Enumerable.Range(0, documents.Length).Select(i => i == refusedAt));
    }

    [Fact]
    public async Task A_stored_reading_sent_again_under_a_long_id_is_not_refused()
    {
        await PostAsync("/api/v1/entries", new[] { new { _id = GoodId, type = "sgv", sgv = 120, date = MillsAt(10), device = "phone" } });

        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/entries",
            new[] { new { _id = Long('i', 300), type = "sgv", sgv = 120, date = MillsAt(10), device = "phone" } });

        (await response.Content.ReadAsStringAsync()).Should().NotContain("nocturneError");
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<SensorGlucoseEntity>().CountAsync()).Should().Be(1);
        (await db.RejectedUploads.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_status_that_stores_nothing_under_its_long_id_is_not_refused()
    {
        await PostAsync("/api/v3/devicestatus",
            new { _id = Long('i', 300), device = "rig", app = "app", date = MillsAt(10), xdripjs = new { state = 6 } }, HttpStatusCode.Created);

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.RejectedUploads.CountAsync()).Should().Be(0);
    }

    public static TheoryData<string, string> SecondVersions()
    {
        var data = new TheoryData<string, string>();
        foreach (var path in new[] { "/api/v1/treatments", "/api/v3/treatments/bulk" })
        {
            foreach (var key in new[] { "_id", "syncIdentifier" })
                data.Add(path, key);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(SecondVersions))]
    public async Task A_refused_version_of_a_dose_leaves_the_last_one_before_it_that_can_be_stored(string path, string key)
    {
        JsonObject Version(double insulin, string source) => new()
        {
            [key] = key == "_id" ? "65f0000000000000000000e1" : "dose-1",
            ["eventType"] = "Correction Bolus",
            ["created_at"] = At(20),
            ["app"] = "test",
            ["insulin"] = insulin,
            ["data_source"] = source,
        };

        var response = await AuthenticatedClient.PostAsJsonAsync(
            path, new JsonArray(Version(1, "test"), Version(2, "test"), Version(3, Long('s', 400)), Version(4, Long('s', 400))));

        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(body);
        JsonNode.Parse(body)!.AsArray().Select(t => t!["nocturneError"] is null).Should().Equal(true, true, false, false);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<BolusEntity>().Select(b => b.Insulin).ToListAsync()).Should().Equal(2);
        (await db.RejectedUploads.SumAsync(r => r.Occurrences)).Should().Be(2);
    }

    [Theory]
    [InlineData("/api/v1/treatments", false)]
    [InlineData("/api/v1/treatments", true)]
    [InlineData("/api/v3/treatments/bulk", false)]
    [InlineData("/api/v3/treatments/bulk", true)]
    public async Task A_dose_sent_as_deleted_before_a_refused_version_is_not_live(string path, bool stored)
    {
        JsonObject Version(double insulin, string source) => new()
        {
            ["_id"] = "65f0000000000000000000e3",
            ["eventType"] = "Correction Bolus",
            ["created_at"] = At(20),
            ["app"] = "test",
            ["insulin"] = insulin,
            ["data_source"] = source,
        };
        if (stored)
            (await AuthenticatedClient.PostAsJsonAsync(path, new JsonArray(Version(1, "test")))).IsSuccessStatusCode.Should().BeTrue();
        var deleted = Version(2, "test");
        deleted["isValid"] = false;

        // A stored dose keeps its source, so there only a length past the end of time is refused.
        var refused = Version(3, stored ? "test" : Long('s', 400));
        if (stored)
            (refused["eventType"], refused["absolute"], refused["duration"]) = ("Temp Basal", 1, 1e15);

        var response = await AuthenticatedClient.PostAsJsonAsync(path, new JsonArray(deleted, refused));

        JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray()[^1]!["nocturneError"].Should().NotBeNull();
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<BolusEntity>().CountAsync()).Should().Be(0);
        (await db.Set<TempBasalEntity>().CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(6, false)]
    public async Task A_dose_before_many_refused_versions_is_stored_or_answered_as_refused(int refused, bool stored)
    {
        var versions = Enumerable.Range(0, refused + 1).Select(i => (JsonNode)new JsonObject
        {
            ["_id"] = "65f0000000000000000000e4",
            ["eventType"] = "Correction Bolus",
            ["created_at"] = At(20),
            ["insulin"] = i + 1,
            ["data_source"] = i == 0 ? "test" : Long('s', 400),
        }).ToArray();

        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new JsonArray(versions));

        JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray().Select(t => t!["nocturneError"] is null)
            .Should().Equal([stored, .. Enumerable.Repeat(false, refused)]);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<BolusEntity>().Select(b => b.Insulin).ToListAsync()).Should().Equal(stored ? [1] : Array.Empty<double>());
    }
}
