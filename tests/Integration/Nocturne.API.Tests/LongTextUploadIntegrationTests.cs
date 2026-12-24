using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
/// type or serial names no device, and the other records of the upload are stored.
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
                ["key"] = "long-text", ["date"] = MillsAt(10), ["value"] = value, [field] = name,
            };
            return (await AuthenticatedClient.PutAsJsonAsync("/api/v3/settings/long-text", body)).StatusCode;
        }

        (await PutAsync(Long('t', 300), "first")).Should().Be(HttpStatusCode.Created);
        (await PutAsync(Long('t', 300), "second")).Should().Be(HttpStatusCode.OK);
        (await PutAsync(Long('o', 300), "third")).Should().Be(HttpStatusCode.BadRequest);

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        (await db.Set<SettingsEntity>().SingleAsync(s => s.Key == "long-text")).Value.Should().Contain("second");
    }
}
