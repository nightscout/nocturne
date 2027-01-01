using Nocturne.Tests.Shared.Infrastructure;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.GoldenFiles.Infrastructure;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.GoldenFiles.V3;

/// <summary>
/// A temp basal whose <c>rate</c> or <c>duration</c> is there and is not a number is stored with that value unknown on
/// every HTTP route that takes one, never as 0 U/h, and an edit keeps what is stored of it.
/// </summary>
public class TempBasalUnreadableFieldsTests : GoldenFileTestBase
{
    private const long Date = 1768566512196L;
    private const string UnreadableRate = "0,8";
    private const string UnreadableDuration = "30 min";

    public TempBasalUnreadableFieldsTests(GoldenFileWebAppFactory factory) : base(factory) { }

    private static Dictionary<string, object?> Temp(params (string Name, object? Value)[] fields)
    {
        var temp = new Dictionary<string, object?>
        {
            ["app"] = "AAPS",
            ["date"] = Date,
            ["utcOffset"] = 0,
            ["eventType"] = "Temp Basal",
            ["enteredBy"] = "openaps://AndroidAPS",
        };
        foreach (var (name, value) in fields)
            temp[name] = value;
        return temp;
    }

    private async Task<TempBasalEntity> StoredAsync()
    {
        using var scope = Factory.Services.CreateScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>()
            .CreateForTenantAsync(GoldenTenantId);
        return await db.TempBasals.AsNoTracking().SingleAsync();
    }

    private static double? Minutes(TempBasalEntity temp) => (temp.EndTimestamp - temp.Timestamp)?.TotalMinutes;

    private async Task<JsonElement> ServedByV1Async()
    {
        var list = await Client.GetAsync($"/api/v1/treatments?find[date]={Date.ToString(CultureInfo.InvariantCulture)}&count=10");
        return JsonDocument.Parse(await list.ShouldSucceedAsync()).RootElement.EnumerateArray().Single();
    }

    private async Task CreateAsync(string route, object temp)
    {
        var body = route == "/api/v3/treatments/bulk" ? new[] { temp } : temp;
        var answer = await (await PostJsonAsync(route, body)).ShouldSucceedAsync();
        answer.Should().NotContain(UnreadableRate).And.NotContain(UnreadableDuration);
    }

    /// <summary>Stores 0.8 U/h for 30 minutes, then sends <paramref name="edit"/> over it by <paramref name="route"/>.</summary>
    private async Task EditStoredAsync(string route, params (string Name, object? Value)[] edit)
    {
        var stored = Temp(("absolute", 0.8), ("rate", 0.8), ("duration", 30));
        switch (route)
        {
            case "v1 PUT":
                await PostV3Async("treatments", stored);
                var id = (await ServedByV1Async()).GetProperty("_id").GetString();
                await (await PutJsonAsync("/api/v1/treatments", Temp([("_id", id), .. edit]))).ShouldSucceedAsync();
                break;
            case "v1 PUT by id":
                await PostV3Async("treatments", stored);
                var named = (await ServedByV1Async()).GetProperty("_id").GetString();
                await (await PutJsonAsync($"/api/v1/treatments/{named}", Temp(edit))).ShouldSucceedAsync();
                break;
            case "v3 PUT":
                await PostThenWriteV3Async("treatments", stored, HttpMethod.Put, Temp(edit));
                break;
            case "v3 PATCH":
                await PostThenWriteV3Async(
                    "treatments", stored, HttpMethod.Patch, edit.ToDictionary(field => field.Name, field => field.Value));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(route), route, null);
        }
    }

    public static TheoryData<string> Creates() => new() { "/api/v1/treatments", "/api/v3/treatments", "/api/v3/treatments/bulk" };

    public static TheoryData<string> Edits() => new() { "v1 PUT", "v1 PUT by id", "v3 PUT", "v3 PATCH" };

    [Theory]
    [MemberData(nameof(Creates))]
    public async Task ANewTempWithAnUnreadableRate_IsStoredAndServedWithNoRate(string route)
    {
        await CreateAsync(route, Temp(("rate", UnreadableRate), ("duration", 30)));

        var stored = await StoredAsync();
        (stored.Rate, Minutes(stored)).Should().Be((null, 30d));
        var served = await ServedByV1Async();
        served.GetProperty("duration").GetDouble().Should().Be(30);
        foreach (var name in new[] { "rate", "absolute" })
            (served.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null).Should().BeFalse(name);
    }

    [Theory]
    [MemberData(nameof(Creates))]
    public async Task ANewTempWithAnUnreadableDuration_HasNoEndAndNoRate(string route)
    {
        await CreateAsync(route, Temp(("absolute", 0.8), ("rate", 0.8), ("duration", UnreadableDuration)));

        var stored = await StoredAsync();
        (stored.Rate, stored.EndTimestamp).Should().Be((null, (DateTime?)null));
    }

    [Theory]
    [MemberData(nameof(Creates))]
    public async Task ASentRateOfZero_IsZero(string route)
    {
        await CreateAsync(route, Temp(("absolute", 0), ("rate", 0), ("duration", 30)));

        var stored = await StoredAsync();
        (stored.Rate, Minutes(stored)).Should().Be((0d, 30d));
    }

    [Theory]
    [MemberData(nameof(Edits))]
    public async Task AnEditWithAnUnreadableRate_KeepsTheStoredRateAndTakesTheLength(string route)
    {
        await EditStoredAsync(route, ("rate", UnreadableRate), ("duration", 45));

        var stored = await StoredAsync();
        (stored.Rate, Minutes(stored)).Should().Be((0.8, 45d));
    }

    [Theory]
    [MemberData(nameof(Edits))]
    public async Task AnEditWithAnUnreadableDuration_KeepsTheStoredLengthAndTakesTheRate(string route)
    {
        await EditStoredAsync(route, ("absolute", 1.2), ("rate", 1.2), ("duration", UnreadableDuration));

        var stored = await StoredAsync();
        (stored.Rate, Minutes(stored)).Should().Be((1.2, 30d));
    }

    [Theory]
    [InlineData("PATCH", 1.2)]
    [InlineData("PUT", 0d)]
    public async Task AnEditWithARateAndNoLength_LeavesATempOfUnknownLengthOpenAndUnknown(string method, double absolute)
    {
        object edit = method == "PATCH" ? new { absolute } : Temp(("absolute", absolute));

        await PostThenWriteV3Async(
            "treatments", Temp(("absolute", 0.8), ("duration", UnreadableDuration)), new HttpMethod(method), edit);

        var stored = await StoredAsync();
        (stored.Rate, stored.EndTimestamp).Should().Be((null, (DateTime?)null));
    }

    [Fact]
    public async Task ANotesOnlyPatch_LeavesATempOfUnknownLengthOpenAndUnknown()
    {
        await PostThenWriteV3Async(
            "treatments",
            Temp(("absolute", 0.8), ("duration", UnreadableDuration)),
            HttpMethod.Patch,
            new { notes = "edited" });

        var stored = await StoredAsync();
        (stored.Rate, stored.EndTimestamp).Should().Be((null, (DateTime?)null));
    }
}
