using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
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

    /// <summary>
    /// A stored temp basal reads with its duration set, so the store keeps it as uploaded after any
    /// edit; that is not the round trip's doing, and the derived duration is covered where the
    /// treatment holds one.
    /// </summary>
    /// <summary>A socket write goes through the v1 document processing, which gives a treatment with no offset one of 0.</summary>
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
            .Excluding(t => t.Notes).Excluding(t => t.SrvModified).Excluding(t => t.UtcOffset));
        after.Notes.Should().Be(notes);
    }

    [Fact]
    public async Task APatchOfATempBasalWithADerivedDuration_LeavesTheDurationDerived()
    {
        var slot = UniqueSlot();
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new[]
        {
            new { eventType = "Temp Basal", created_at = At(slot), insulin = 1.0, rate = 2.0 },
        })).IsSuccessStatusCode.Should().BeTrue();
        var tempBasal = (await StoredAroundAsync(slot)).Single(t => t.EventType == "Temp Basal");
        var before = tempBasal.ShallowCopy();

        await PatchAsync(tempBasal, """{"notes":"patched"}""");

        var after = await ReadAsync(tempBasal);
        after.Should().BeEquivalentTo(before, options => options
            .Excluding(t => t.Notes).Excluding(t => t.SrvModified).Excluding(t => t.DurationIsUploaded));
        after.HasSetDuration.Should().Be(before.HasSetDuration);
    }
}
