using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using V4Models = Nocturne.Core.Models.V4;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A v3 PATCH of a treatment, and a classic socket <c>dbUpdate</c> or <c>dbUpdateUnset</c> of one,
/// change the fields they name and nothing else, as a MongoDB <c>$set</c> and <c>$unset</c> do: state
/// the wire form does not carry, and a value it derives, stay as stored.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class TreatmentPatchKeepsStateIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static DateTimeOffset UniqueSlot() =>
        new DateTimeOffset(2019, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(Random.Shared.Next(0, 150_000) * 20);

    private static string At(DateTimeOffset slot) => slot.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    private Task<IReadOnlyList<Treatment>> StoredAroundAsync(DateTimeOffset slot) => WithTenantScopeAsync(sp =>
        sp.GetRequiredService<ITreatmentService>().GetTreatmentsByRangeAsync(
            slot.AddMinutes(-1).ToUnixTimeMilliseconds(), slot.AddHours(2).ToUnixTimeMilliseconds()));

    private async Task PatchAsync(Treatment stored, string patch)
    {
        var response = await AuthenticatedClient.PatchAsync(
            $"/api/v3/treatments/{stored.Id}", JsonContent.Create(JsonDocument.Parse(patch).RootElement));
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private async Task<Treatment> ReadAsync(Treatment stored) =>
        (await StoredAroundAsync(DateTimeOffset.FromUnixTimeMilliseconds(stored.Mills))).Single(t => t.Id == stored.Id);

    [Fact]
    public async Task APatchOfAPreBolusCarbHalf_KeepsItsLinkToTheMealAndEveryOtherField()
    {
        var slot = UniqueSlot();
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new[]
        {
            new { eventType = "Meal Bolus", created_at = At(slot), insulin = 2.0, carbs = 30.0, preBolus = 15.0 },
        })).IsSuccessStatusCode.Should().BeTrue();
        var carbHalf = (await StoredAroundAsync(slot)).Single(t => t.PreBolusMealId is not null);
        var before = carbHalf.ShallowCopy();

        await PatchAsync(carbHalf, """{"notes":"patched"}""");

        var after = await ReadAsync(carbHalf);
        after.Should().BeEquivalentTo(before, options => options
            .Excluding(t => t.Notes).Excluding(t => t.SrvModified));
        after.Notes.Should().Be("patched");
    }

    [Theory]
    [InlineData("dbUpdate", """{"notes":"socket"}""", "socket")]
    [InlineData("dbUpdateUnset", """{"notes":1}""", null)]
    public async Task ASocketUpdateOfAPreBolusCarbHalf_KeepsItsLinkToTheMealAndEveryOtherField(
        string socketEvent, string data, string? notes)
    {
        var slot = UniqueSlot();
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new[]
        {
            new { eventType = "Meal Bolus", created_at = At(slot), insulin = 2.0, carbs = 30.0, preBolus = 15.0, notes = "before" },
        })).IsSuccessStatusCode.Should().BeTrue();
        var carbHalf = (await StoredAroundAsync(slot)).Single(t => t.PreBolusMealId is not null);
        var before = carbHalf.ShallowCopy();

        var response = await AuthenticatedClient.PostAsJsonAsync("/api/v4/legacy-socket", new
        {
            @event = socketEvent,
            message = JsonDocument.Parse($$"""{"collection":"treatments","_id":"{{carbHalf.Id}}","data":{{data}}}""").RootElement,
            authorized = true,
        });

        (await response.Content.ReadAsStringAsync()).Should().Be("""{"result":"success"}""");
        var after = await ReadAsync(carbHalf);
        after.Should().BeEquivalentTo(before, options => options
            .Excluding(t => t.Notes).Excluding(t => t.SrvModified));
        after.Notes.Should().Be(notes);
    }

    [Theory]
    [InlineData(1, null, 1)]
    [InlineData(45, null, 45)]
    [InlineData(1, 5, 300)]
    public async Task AV1PutOfATempBasalShorterThanAMinute_KeepsItsLengthUnlessItEditsTheMinutes(
        int seconds, int? editedMinutes, int expectedSeconds)
    {
        var start = UniqueSlot();
        await WithTenantScopeAsync(sp => sp.GetRequiredService<ITempBasalRepository>().BulkCreateAsync(
            [new V4Models.TempBasal
            {
                StartTimestamp = start.UtcDateTime,
                EndTimestamp = start.AddSeconds(seconds).UtcDateTime,
                Rate = 1.2,
                Origin = V4Models.TempBasalOrigin.Manual,
            }],
            WriteOrigin.Backfill, CancellationToken.None));
        var served = JsonNode.Parse(await AuthenticatedClient.GetStringAsync(
            $"/api/v1/treatments.json?find[created_at][$gte]={At(start.AddSeconds(-1))}&find[created_at][$lte]={At(start.AddSeconds(1))}"))!
            .AsArray().Single()!.DeepClone().AsObject();
        ((long)served["durationInMilliseconds"]!).Should().Be(seconds * 1000);
        if (editedMinutes is { } minutes)
            served["duration"] = minutes;

        (await AuthenticatedClient.PutAsJsonAsync("/api/v1/treatments", served)).IsSuccessStatusCode.Should().BeTrue();

        var stored = await WithTenantScopeAsync(async sp => (await sp.GetRequiredService<ITempBasalRepository>().GetAsync(
            from: start.AddSeconds(-1).UtcDateTime, to: start.AddSeconds(1).UtcDateTime, device: null, source: null,
            limit: 10, offset: 0, descending: true, ct: default)).Single());
        (stored.EndTimestamp - stored.StartTimestamp).Should().Be(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Theory]
    [InlineData("patch")]
    [InlineData("dbUpdate")]
    public async Task AnEditOfATempBasalWithAFractionalSpan_ServesAWholeDurationAndLeavesTheEndWhereItWas(string path)
    {
        var start = UniqueSlot();
        var end = start.AddMilliseconds(297_750);
        var legacyId = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"fractional-{start:O}")))[..24];
        await WithTenantScopeAsync(sp => sp.GetRequiredService<ITempBasalRepository>().BulkCreateAsync(
            [new V4Models.TempBasal
            {
                LegacyId = legacyId,
                StartTimestamp = start.UtcDateTime,
                EndTimestamp = end.UtcDateTime,
                Rate = 1.2,
                Origin = V4Models.TempBasalOrigin.Manual,
            }],
            WriteOrigin.Backfill, CancellationToken.None));
        var tempBasal = (await StoredAroundAsync(start)).Single(t => t.EventType == "Temp Basal");
        tempBasal.DurationOnWire.Should().Be(5);

        if (path == "patch")
            await PatchAsync(tempBasal, """{"notes":"patched"}""");
        else
            (await (await AuthenticatedClient.PostAsJsonAsync("/api/v4/legacy-socket", new
            {
                @event = path,
                message = JsonDocument.Parse($$$"""{"collection":"treatments","_id":"{{{tempBasal.Id}}}","data":{"notes":"socket"}}""").RootElement,
                authorized = true,
            })).Content.ReadAsStringAsync()).Should().Be("""{"result":"success"}""");

        var after = await ReadAsync(tempBasal);
        (after.DurationIsUploaded, after.DurationOnWire).Should().Be((false, 5.0));
        var stored = await WithTenantScopeAsync(async sp => (await sp.GetRequiredService<ITempBasalRepository>().GetAsync(
            from: start.AddSeconds(-1).UtcDateTime, to: start.AddSeconds(1).UtcDateTime, device: null, source: null,
            limit: 10, offset: 0, descending: true, ct: default)).Single());
        stored.EndTimestamp.Should().BeCloseTo(end.UtcDateTime, TimeSpan.FromMilliseconds(1));
    }

    [Theory]
    [InlineData("patch", "Temporary Override", StateSpanCategory.Override, ",\"targetTop\":150,\"targetBottom\":120")]
    [InlineData("dbUpdate", "Temporary Override", StateSpanCategory.Override, ",\"targetTop\":150,\"targetBottom\":120")]
    [InlineData("patch", "Exercise", StateSpanCategory.Exercise, "")]
    [InlineData("dbUpdate", "Exercise", StateSpanCategory.Exercise, "")]
    [InlineData("patch", "Temporary Target", StateSpanCategory.TemporaryTarget, ",\"targetTop\":150,\"targetBottom\":120,\"units\":\"mg/dl\"")]
    [InlineData("dbUpdate", "Temporary Target", StateSpanCategory.TemporaryTarget, ",\"targetTop\":150,\"targetBottom\":120,\"units\":\"mg/dl\"")]
    public async Task AnEditOfASpanWhoseLengthWasNotUploaded_DoesNotMarkItsDurationUploaded(
        string path, string eventType, StateSpanCategory category, string extra)
    {
        var start = UniqueSlot();
        var created = await AuthenticatedClient.PostAsync("/api/v1/treatments", new StringContent(
            $$"""[{"eventType":"{{eventType}}","created_at":"{{At(start)}}","duration":30{{extra}}}]""",
            System.Text.Encoding.UTF8, "application/json"));
        created.IsSuccessStatusCode.Should().BeTrue(await created.Content.ReadAsStringAsync());
        await WithTenantScopeAsync(async sp =>
        {
            var spans = sp.GetRequiredService<IStateSpanRepository>();
            var span = (await spans.GetStateSpansAsync(
                category: category, from: start.AddMinutes(-1).UtcDateTime, to: start.AddMinutes(1).UtcDateTime)).Single();
            span.Metadata!.Remove(StateSpanMetadataExtensions.UploadedDurationKey);
            span.EndTimestamp = start.AddMilliseconds(297_750).UtcDateTime;
            return await spans.UpdateStateSpanAsync(span.Id!, span, WriteOrigin.Live);
        });
        var span = (await StoredAroundAsync(start)).Single(t => t.EventType == eventType);
        span.DurationIsUploaded.Should().BeFalse();
        var derivedBefore = span.Duration;

        if (path == "patch")
            await PatchAsync(span, """{"notes":"patched"}""");
        else
            (await (await AuthenticatedClient.PostAsJsonAsync("/api/v4/legacy-socket", new
            {
                @event = path,
                message = JsonDocument.Parse($$$"""{"collection":"treatments","_id":"{{{span.Id}}}","data":{"notes":"socket"}}""").RootElement,
                authorized = true,
            })).Content.ReadAsStringAsync()).Should().Be("""{"result":"success"}""");

        var after = await ReadAsync(span);
        (after.DurationIsUploaded, after.Duration).Should().Be((false, derivedBefore));
    }

    [Theory]
    [InlineData("patch")]
    [InlineData("dbUpdate")]
    public async Task AnEditOfAProfileSwitchWithAFractionalLengthAndNoDuration_ServesAWholeDurationAndKeepsItsLength(string path)
    {
        var start = UniqueSlot();
        var created = await AuthenticatedClient.PostAsJsonAsync("/api/v3/treatments", new
        {
            eventType = "Profile Switch",
            date = start.ToUnixTimeMilliseconds(),
            utcOffset = 0,
            app = "AAPS",
            isValid = true,
            profile = "Rhys (110%,1h)",
            originalProfileName = "Rhys",
            originalDuration = 297_750,
            durationInMilliseconds = 297_750,
            timeshift = 0,
            percentage = 110,
            profileJson = """{"defaultProfile":"Rhys","store":{"Rhys":{"dia":5,"timezone":"UTC","units":"mg/dl","basal":[{"time":"00:00","value":1.0,"timeAsSeconds":0}],"sens":[{"time":"00:00","value":40,"timeAsSeconds":0}],"carbratio":[{"time":"00:00","value":10,"timeAsSeconds":0}],"target_low":[{"time":"00:00","value":100,"timeAsSeconds":0}],"target_high":[{"time":"00:00","value":100,"timeAsSeconds":0}]}}}""",
        });
        created.IsSuccessStatusCode.Should().BeTrue(await created.Content.ReadAsStringAsync());
        var profileSwitch = (await StoredAroundAsync(start)).Single(t => t.EventType == "Profile Switch");
        profileSwitch.DurationIsUploaded.Should().BeFalse();
        profileSwitch.DurationOnWire.Should().Be(5);
        var activationBefore = await ActivationAsync(start);
        activationBefore.RequestedDurationMs.Should().Be(297_750);

        if (path == "patch")
            await PatchAsync(profileSwitch, """{"notes":"patched"}""");
        else
            (await (await AuthenticatedClient.PostAsJsonAsync("/api/v4/legacy-socket", new
            {
                @event = path,
                message = JsonDocument.Parse($$$"""{"collection":"treatments","_id":"{{{profileSwitch.Id}}}","data":{"notes":"socket"}}""").RootElement,
                authorized = true,
            })).Content.ReadAsStringAsync()).Should().Be("""{"result":"success"}""");

        var after = await ReadAsync(profileSwitch);
        (after.DurationIsUploaded, after.DurationOnWire, after.DurationInMilliseconds).Should().Be((false, 5.0, 297_750L));
        var activationAfter = await ActivationAsync(start);
        (activationAfter.RequestedDurationMs, activationAfter.EndTimestamp)
            .Should().Be((activationBefore.RequestedDurationMs, activationBefore.EndTimestamp));
    }

    private Task<V4Models.ProfileActivation> ActivationAsync(DateTimeOffset start) => WithTenantScopeAsync(async sp =>
        (await sp.GetRequiredService<IProfileActivationRepository>().GetOverlappingAsync(
            start.AddSeconds(-1).UtcDateTime, start.AddSeconds(1).UtcDateTime, limit: 10)).Single());
}
