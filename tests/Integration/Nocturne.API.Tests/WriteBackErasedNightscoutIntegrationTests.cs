using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Integration;

/// <summary>A treatment Nocturne had sent to Nightscout, which a person deletes for good.</summary>
public abstract partial class WriteBackPulledRecordsNightscoutIntegrationTests<TNightscout>
{
    private async Task EraseTheOneStoredAsync()
    {
        var id = (string)(await OneServedAsync())["_id"]!;
        await DeleteAsync($"/api/v3/treatments/{id}?permanent=true");
        (await StoredAsync(Treatments)).Should().BeEmpty();
    }

    /// <summary>Nightscout holds each under an id that turns into its key only by the row, which is gone.</summary>
    [Theory]
    [InlineData("pump-history-42", false)]
    [InlineData("pump-history-42", true)]
    [InlineData("0d4e7c1a-93b2-4f6e-8a57-1c2d3e4f5a6b", false)]
    [InlineData("0d4e7c1a-93b2-4f6e-8a57-1c2d3e4f5a6b", true)]
    [InlineData("65a1b2c3d4e5f60718293a4b", true)]
    public async Task ATreatmentErasedHere_DoesNotComeBack_WhenItsDocumentIsReadLater(string key, bool splitMeal)
    {
        await SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v3/treatments", And(Without(Uploaded(2, splitMeal ? 30 : null), "_id"), d =>
        {
            d["identifier"] = key;
            if (splitMeal)
                d["preBolus"] = 15;
        }));
        var held = await TreatmentsUpstreamAsync();
        held.Should().HaveCount(splitMeal ? 2 : 1);

        await EraseTheOneStoredAsync();
        await PullAsync(Treatments, held);

        (await StoredAsync(Treatments)).Should().BeEmpty();
    }

    [Fact]
    public async Task ADoseWrittenThroughV4_AndErasedHere_DoesNotComeBack_WhenItsDocumentIsReadLater()
    {
        await CreateV4Async(Boluses, BolusOf(2));
        var held = await TreatmentsUpstreamAsync();
        held.Should().ContainSingle();

        await EraseTheOneStoredAsync();
        await PullAsync(Treatments, held);

        (await StoredAsync(Treatments)).Should().BeEmpty();
    }
}
