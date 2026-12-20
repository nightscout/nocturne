using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.GoldenFiles.Infrastructure;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.GoldenFiles.V3;

/// <summary>
/// AAPS, Loop and xDrip match their records by the <c>enteredBy</c> and <c>device</c> they sent, so
/// a decomposed treatment serves each as uploaded on v1 and v3: one never sent is not served, and
/// one sent is not dropped.
/// </summary>
public class TreatmentUploaderFieldsTests : GoldenFileTestBase
{
    private const long Date = 1768566512196L;

    public TreatmentUploaderFieldsTests(GoldenFileWebAppFactory factory) : base(factory) { }

    public static TheoryData<string, string> Records()
    {
        var data = new TheoryData<string, string>();
        foreach (var record in Payloads.Keys)
        foreach (var version in new[] { "v1", "v3" })
            data.Add(record, version);
        return data;
    }

    private static readonly Dictionary<string, (Dictionary<string, object?> Payload, Type Entity)> Payloads = new()
    {
        ["Bolus"] = (new() { ["eventType"] = "Correction Bolus", ["insulin"] = 1.5 }, typeof(BolusEntity)),
        ["MealBolus"] = (new() { ["eventType"] = "Meal Bolus", ["insulin"] = 2.5, ["carbs"] = 30 }, typeof(BolusEntity)),
        ["CarbIntake"] = (new() { ["eventType"] = "Carb Correction", ["carbs"] = 12 }, typeof(CarbIntakeEntity)),
        ["BGCheck"] = (
            new() { ["eventType"] = "BG Check", ["glucose"] = 110, ["glucoseType"] = "Finger", ["units"] = "mg/dl" },
            typeof(BGCheckEntity)),
        ["Note"] = (new() { ["eventType"] = "Note", ["notes"] = "walked" }, typeof(NoteEntity)),
        ["DeviceEvent"] = (new() { ["eventType"] = "Site Change" }, typeof(DeviceEventEntity)),
        ["PumpSuspend"] = (new() { ["eventType"] = "Pump Suspend" }, typeof(DeviceEventEntity)),
        ["OpenApsOffline"] = (new() { ["eventType"] = "OpenAPS Offline", ["notes"] = "offline", ["duration"] = 30 }, typeof(NoteEntity)),
        ["BolusCalculation"] = (
            new() { ["eventType"] = "Bolus Wizard", ["bloodGlucoseInput"] = 140, ["insulinOnBoard"] = 0.2 },
            typeof(BolusCalculationEntity)),
        ["TempBasal"] = (
            new() { ["eventType"] = "Temp Basal", ["duration"] = 30, ["absolute"] = 1.25, ["rate"] = 1.25 },
            typeof(TempBasalEntity)),
    };

    [Theory]
    [MemberData(nameof(Records))]
    public async Task UploadedWithOnlyDevice_ServesDeviceAndNoEnteredBy(string record, string version)
    {
        var served = await UploadAndReadAsync(record, version, new() { ["device"] = "Pixel" });

        Served(served, "device").Should().Be("Pixel");
        Served(served, "enteredBy").Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Records))]
    public async Task UploadedWithBoth_ServesBoth(string record, string version)
    {
        var served = await UploadAndReadAsync(record, version, new() { ["enteredBy"] = "openaps://AAPS", ["device"] = "Pixel" });

        Served(served, "enteredBy").Should().Be("openaps://AAPS");
        Served(served, "device").Should().Be("Pixel");
    }

    [Theory]
    [MemberData(nameof(Records))]
    public async Task UploadedWithOnlyEnteredBy_ServesEnteredByAndNoDevice(string record, string version)
    {
        var served = await UploadAndReadAsync(record, version, new() { ["enteredBy"] = "openaps://AAPS" });

        Served(served, "enteredBy").Should().Be("openaps://AAPS");
        Served(served, "device").Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Records))]
    public async Task UploadedWithNeither_ServesNeither(string record, string version)
    {
        var served = await UploadAndReadAsync(record, version, []);

        Served(served, "enteredBy").Should().BeNull();
        Served(served, "device").Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Records))]
    public async Task UploadedWithIsReadOnlyAndApp_ServesBoth(string record, string version)
    {
        var served = await UploadAndReadAsync(record, version, new() { ["isReadOnly"] = true, ["app"] = "AAPS" });

        ServedFlag(served, "isReadOnly").Should().BeTrue();
        Served(served, "app").Should().Be("AAPS");
    }

    [Theory]
    [MemberData(nameof(Records))]
    public async Task UploadedWithIsReadOnlyFalse_ServesFalse(string record, string version)
    {
        var served = await UploadAndReadAsync(record, version, new() { ["isReadOnly"] = false });

        ServedFlag(served, "isReadOnly").Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Records))]
    public async Task UploadedWithNeitherIsReadOnlyNorApp_ServesNeither(string record, string version)
    {
        var served = await UploadAndReadAsync(record, version, []);

        ServedFlag(served, "isReadOnly").Should().BeNull();
        Served(served, "app").Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Records))]
    public async Task RowStoredWithoutKeptUploaderFields_ServesItsDeviceAsItDidBefore(string record, string version)
    {
        var served = await UploadAndReadAsync(
            record, version, new() { ["enteredBy"] = "openaps://AAPS", ["device"] = "Pixel" }, dropKeptFields: true);

        if (record == "TempBasal")
        {
            Served(served, "device").Should().Be("openaps://AAPS");
            Served(served, "enteredBy").Should().BeNull();
        }
        else
        {
            Served(served, "enteredBy").Should().Be("openaps://AAPS");
            Served(served, "device").Should().BeNull();
        }
    }

    /// <summary>The fields an uploader finds its own record by when it reads it back, as Loop, Trio, AAPS and xDrip send them.</summary>
    private static readonly Dictionary<string, object?> OwnIds = new()
    {
        ["syncIdentifier"] = "sync-1",
        ["pumpId"] = 4102L,
        ["pumpType"] = "OMNIPOD_DASH",
        ["pumpSerial"] = "serial-1",
        ["endId"] = 4103L,
        ["NSCLIENT_ID"] = "client-1",
        ["uuid"] = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f",
    };

    [Theory]
    [MemberData(nameof(Records))]
    public async Task UploadedWithTheIdsItsUploaderKnowsItBy_ServesEach(string record, string version)
    {
        var served = await UploadAndReadAsync(record, version, OwnIds);

        ServesOwnIds(served);
    }

    /// <summary>A record sent back by its id carries the ids its uploader knows it by, so they reach Nightscout too.</summary>
    public static TheoryData<string> Kinds() => [.. Payloads.Keys];

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task PutWithTheIdsItsUploaderKnowsItBy_KeepsEach(string record)
    {
        var uploaded = await UploadAndReadAsync(record, "v1", OwnIds);
        var edited = JsonSerializer.Deserialize<Dictionary<string, object?>>(uploaded.GetRawText())!;
        edited["notes"] = "edited";

        var put = await PutJsonAsync("/api/v1/treatments", edited);
        await put.ShouldSucceedAsync();

        var list = await Client.GetAsync($"/api/v1/treatments?find[date]={Date}&count=10");
        var served = JsonDocument.Parse(await list.ShouldSucceedAsync()).RootElement.EnumerateArray()
            .Single(t => t.GetProperty("_id").GetString() == uploaded.GetProperty("_id").GetString());
        Served(served, "notes").Should().Be("edited");
        ServesOwnIds(served);
    }

    private static void ServesOwnIds(JsonElement served)
    {
        foreach (var (field, value) in OwnIds)
        {
            served.TryGetProperty(field, out var kept).Should().BeTrue(field);
            kept.GetRawText().Should().Be(JsonSerializer.Serialize(value), field);
        }
    }

    public static TheoryData<string> DeviceEventTypes()
    {
        var data = new TheoryData<string>();
        foreach (var eventType in TreatmentTypeMaps.DeviceEventTypeMap.Keys)
            data.Add(eventType);
        return data;
    }

    [Theory]
    [MemberData(nameof(DeviceEventTypes))]
    public async Task ADeviceEventIsServedOnV1UnderTheEventTypeItWasUploadedAs(string eventType)
    {
        var post = await PostJsonAsync("/api/v1/treatments", new Dictionary<string, object?> { ["eventType"] = eventType, ["date"] = Date });
        await post.ShouldSucceedAsync();

        var list = await Client.GetAsync($"/api/v1/treatments?find[date]={Date}&count=10");
        var body = await list.ShouldSucceedAsync();
        JsonDocument.Parse(body).RootElement.EnumerateArray()
            .Select(t => t.GetProperty("eventType").GetString())
            .Should().ContainSingle().Which.Should().Be(eventType);
    }

    [Fact]
    public async Task TempBasalWrittenByAV4Client_ServesItsAppAsEnteredByAndItsDeviceAsDevice()
    {
        var post = await PostJsonAsync("/api/v4/insulin/temp-basals", new Dictionary<string, object?>
        {
            ["timestamp"] = DateTimeOffset.FromUnixTimeMilliseconds(Date),
            ["rate"] = 1.25,
            ["durationMinutes"] = 30,
            ["device"] = "pump-1",
            ["app"] = "MyApp",
        });
        var postBody = await post.ShouldSucceedAsync();
        var id = JsonDocument.Parse(postBody).RootElement.GetProperty("id").GetString();

        var get = await Client.GetAsync($"/api/v3/treatments/{id}");
        var body = await get.ShouldSucceedAsync();
        var served = JsonDocument.Parse(body).RootElement.GetProperty("result");

        Served(served, "enteredBy").Should().Be("MyApp");
        Served(served, "device").Should().Be("pump-1");
    }

    private async Task<JsonElement> UploadAndReadAsync(
        string record, string version, Dictionary<string, object?> uploaderFields, bool dropKeptFields = false)
    {
        var (template, entity) = Payloads[record];
        var payload = new Dictionary<string, object?>(template) { ["date"] = Date };
        foreach (var (key, value) in uploaderFields)
            payload[key] = value;

        string? identifier = null;
        if (version == "v3")
            (_, identifier) = await PostV3Async("treatments", payload);
        else
        {
            var post = await PostJsonAsync("/api/v1/treatments", payload);
            await post.ShouldSucceedAsync();
        }

        if (dropKeptFields)
            await DropAdditionalPropertiesAsync(entity);

        if (version == "v3")
        {
            var get = await Client.GetAsync($"/api/v3/treatments/{identifier}");
            var body = await get.ShouldSucceedAsync();
            return JsonDocument.Parse(body).RootElement.GetProperty("result").Clone();
        }

        var list = await Client.GetAsync($"/api/v1/treatments?find[date]={Date}&count=10");
        var listBody = await list.ShouldSucceedAsync();
        return JsonDocument.Parse(listBody).RootElement.EnumerateArray()
            .Single(t => t.GetProperty("eventType").GetString() == (string)payload["eventType"]!)
            .Clone();
    }

    private async Task DropAdditionalPropertiesAsync(Type entity)
    {
        using var scope = Factory.Services.CreateScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>()
            .CreateForTenantAsync(GoldenTenantId);

        var type = db.Model.FindEntityType(entity)!;
        var table = type.GetTableName();
        var column = type.FindProperty("AdditionalPropertiesJson")!.GetColumnName();
        await db.Database.ExecuteSqlRawAsync($"UPDATE \"{table}\" SET \"{column}\" = NULL");
    }

    private static bool? ServedFlag(JsonElement treatment, string field) =>
        treatment.TryGetProperty(field, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    private static string? Served(JsonElement treatment, string field) =>
        treatment.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
