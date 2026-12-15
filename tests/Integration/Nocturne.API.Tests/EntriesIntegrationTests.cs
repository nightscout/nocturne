using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// Integration tests for Entry CRUD operations against the API running in-process on real PostgreSQL.
/// Tests the complete request/response cycle for v1 entries endpoints against
/// the full distributed application stack.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
[Parity]
public class EntriesIntegrationTests : ApiIntegrationTestBase
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public EntriesIntegrationTests(
        ApiIntegrationTestFixture fixture,
        ITestOutputHelper output
    )
        : base(fixture, output) { }

    private static Entry CreateTestEntry(
        double sgv = 120,
        string direction = "Flat",
        long? mills = null
    )
    {
        var now = DateTimeOffset.UtcNow;
        return new Entry
        {
            Sgv = sgv,
            Type = "sgv",
            Mills = mills ?? now.ToUnixTimeMilliseconds(),
            DateString = (mills.HasValue
                ? DateTimeOffset.FromUnixTimeMilliseconds(mills.Value)
                : now
            ).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            Direction = direction,
            Device = "test-device",
        };
    }

    #region POST /api/v1/entries

    [Fact]
    public async Task PostEntry_Single_ShouldCreateAndReturnEntry()
    {
        // Arrange
        using var client = CreateAuthenticatedClient();
        var entry = CreateTestEntry(sgv: 140);

        // Act
        var response = await client.PostAsJsonAsync("/api/v1/entries", new[] { entry });

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        Log($"POST single entry response: {content}");

        content.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task PostEntries_Array_ShouldCreateMultipleEntries()
    {
        // Arrange
        using var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var entries = new[]
        {
            CreateTestEntry(sgv: 100, mills: now - 300000),
            CreateTestEntry(sgv: 110, mills: now - 200000),
            CreateTestEntry(sgv: 120, mills: now - 100000),
        };

        // Act
        var response = await client.PostAsJsonAsync("/api/v1/entries", entries);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        // Verify all entries were created by fetching them back
        var getResponse = await client.GetAsync("/api/v1/entries?count=10");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var fetched = await getResponse.Content.ReadFromJsonAsync<Entry[]>(JsonOptions);
        fetched.Should().NotBeNull();
        fetched!.Length.Should().BeGreaterThanOrEqualTo(3);

        Log($"Created {entries.Length} entries, fetched {fetched.Length} back");
    }

    #endregion

    #region GET /api/v1/entries

    [Fact]
    public async Task GetEntries_ShouldReturnEntriesWithPagination()
    {
        // Arrange
        using var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var entries = new[]
        {
            CreateTestEntry(sgv: 100, mills: now - 300000),
            CreateTestEntry(sgv: 110, mills: now - 200000),
            CreateTestEntry(sgv: 120, mills: now - 100000),
            CreateTestEntry(sgv: 130, mills: now),
        };

        await client.PostAsJsonAsync("/api/v1/entries", entries);

        // Act - request with count=2
        var response = await client.GetAsync("/api/v1/entries?count=2");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var fetched = await response.Content.ReadFromJsonAsync<Entry[]>(JsonOptions);
        fetched.Should().NotBeNull();
        fetched!.Length.Should().Be(2);
    }

    /// <summary>
    /// Nightscout's v1 entries list sorts and limits by <c>count</c> and has no offset
    /// (<c>lib/server/entries.js</c> <c>list</c>), so <c>skip</c> pages over nothing; v3 search has one.
    /// </summary>
    [Fact]
    public async Task GetEntries_IgnoresSkip_AsNightscoutDoes()
    {
        using var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var entries = new[]
        {
            CreateTestEntry(sgv: 100, mills: now - 300000),
            CreateTestEntry(sgv: 110, mills: now - 200000),
            CreateTestEntry(sgv: 120, mills: now - 100000),
            CreateTestEntry(sgv: 130, mills: now),
        };
        (await client.PostAsJsonAsync("/api/v1/entries", entries)).EnsureSuccessStatusCode();

        var firstPage = await client.GetFromJsonAsync<Entry[]>("/api/v1/entries?count=2&skip=0", JsonOptions);
        var skipped = await client.GetFromJsonAsync<Entry[]>("/api/v1/entries?count=2&skip=2", JsonOptions);

        firstPage!.Select(e => e.Sgv).Should().Equal(130, 120);
        skipped!.Select(e => e.Sgv).Should().Equal(130, 120);
    }

    [Fact]
    public async Task GetEntries_EmptyDatabase_ShouldReturnEmptyArray()
    {
        // Act
        var response = await AuthenticatedClient.GetAsync("/api/v1/entries?count=10");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var fetched = await response.Content.ReadFromJsonAsync<Entry[]>(JsonOptions);
        fetched.Should().NotBeNull();
        fetched!.Should().BeEmpty();
    }

    #endregion

    #region GET /api/v1/entries/current

    [Fact]
    public async Task GetCurrentEntry_ShouldReturnMostRecentEntry()
    {
        // Arrange
        using var client = CreateAuthenticatedClient();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var entries = new[]
        {
            CreateTestEntry(sgv: 100, mills: now - 300000),
            CreateTestEntry(sgv: 150, mills: now - 100000),
            CreateTestEntry(sgv: 200, mills: now),
        };

        await client.PostAsJsonAsync("/api/v1/entries", entries);

        // Act
        var response = await client.GetAsync("/api/v1/entries/current");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        Log($"GET current entry response: {content}");

        var result = await response.Content.ReadFromJsonAsync<Entry[]>(JsonOptions);
        result.Should().NotBeNull();
        result!.Should().NotBeEmpty();

        // The most recent entry should have sgv=200
        result.First().Sgv.Should().Be(200);
    }

    [Fact]
    public async Task GetCurrentEntry_EmptyDatabase_ShouldReturnSuccessfully()
    {
        // Act
        var response = await AuthenticatedClient.GetAsync("/api/v1/entries/current");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    #endregion

    #region GET /api/v1/entries/{id}

    [Fact]
    public async Task GetEntryById_ShouldReturnSpecificEntry()
    {
        // Arrange
        using var client = CreateAuthenticatedClient();
        var entry = CreateTestEntry(sgv: 175);

        var createResponse = await client.PostAsJsonAsync("/api/v1/entries", new[] { entry });
        createResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        // Get all entries to find the created entry's ID
        var listResponse = await client.GetAsync("/api/v1/entries?count=1");
        var entries = await listResponse.Content.ReadFromJsonAsync<Entry[]>(JsonOptions);
        entries.Should().NotBeNull();
        entries!.Should().NotBeEmpty();

        var entryId = entries.First().Id;
        entryId.Should().NotBeNullOrEmpty();

        // Act
        var response = await client.GetAsync($"/api/v1/entries/{entryId}");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var fetched = await response.Content.ReadFromJsonAsync<Entry[]>(JsonOptions);
        fetched.Should().NotBeNull();
        fetched!.Should().NotBeEmpty();
        fetched.First().Sgv.Should().Be(175);
        fetched.First().Id.Should().Be(entryId);
    }

    #endregion

    #region PUT /api/v1/entries/{id}

    [Fact]
    public async Task PutEntry_ShouldUpdateExistingEntry()
    {
        // Arrange
        using var client = CreateAuthenticatedClient();
        var entry = CreateTestEntry(sgv: 100, direction: "Flat");

        await client.PostAsJsonAsync("/api/v1/entries", new[] { entry });

        var listResponse = await client.GetAsync("/api/v1/entries?count=1");
        var entries = await listResponse.Content.ReadFromJsonAsync<Entry[]>(JsonOptions);
        entries.Should().NotBeNull();
        entries!.Should().NotBeEmpty();

        var created = entries.First();
        created.Sgv = 180;
        created.Direction = "SingleUp";

        // Act
        var response = await client.PutAsJsonAsync($"/api/v1/entries/{created.Id}", created);

        // Assert
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NoContent);

        // Verify the update persisted
        var getResponse = await client.GetAsync($"/api/v1/entries/{created.Id}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var updated = await getResponse.Content.ReadFromJsonAsync<Entry[]>(JsonOptions);
        updated.Should().NotBeNull();
        updated!.Should().NotBeEmpty();
        updated.First().Sgv.Should().Be(180);
        updated.First().Direction.Should().Be("SingleUp");

        Log($"Updated entry {created.Id}: sgv 100->180, direction Flat->SingleUp");
    }

    #endregion

    [Theory]
    [InlineData("sgv")]
    [InlineData("mbg")]
    public async Task DeleteEntries_MatchesEitherTrioClientIdOrDateString(string type)
    {
        var client = CreateAuthenticatedClient();
        var start = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeMilliseconds();
        var id = Guid.NewGuid().ToString().ToUpperInvariant();
        var neighbor = Guid.NewGuid().ToString();

        Dictionary<string, object> Reading(long date, string clientId) => new()
        {
            ["id"] = clientId, ["date"] = date, ["dateString"] = IsoTimestamp.FromUnixMilliseconds(date),
            ["type"] = type, [type] = 110, ["device"] = "Trio",
        };

        var readings = new[] { Reading(start, id), Reading(start + 1, Guid.NewGuid().ToString()), Reading(start + 2, neighbor) };
        (await client.PostAsJsonAsync("/api/v1/entries.json", readings)).IsSuccessStatusCode.Should().BeTrue();

        var filter = $"find[$or][0][id][$eq]={id}&find[$or][1][dateString][$eq]={IsoTimestamp.FromUnixMilliseconds(start + 1)}";
        async Task<int> DeleteAsync(string find)
        {
            var response = await client.DeleteAsync($"/api/v1/entries.json?{find}");
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("deletedCount").GetInt32();
        }

        (await DeleteAsync($"{filter}&find[device]=other")).Should().Be(0);
        (await DeleteAsync(filter)).Should().Be(2);
        (await DeleteAsync(filter)).Should().Be(0);

        var remaining = await client.GetFromJsonAsync<JsonElement>(
            $"/api/v1/entries.json?find[date][$gte]={start}&find[date][$lte]={start + 2}");
        remaining.EnumerateArray().Single().GetProperty("id").GetString().Should().Be(neighbor);
    }

    #region DELETE /api/v1/entries/{id}

    [Fact]
    public async Task DeleteEntry_ShouldRemoveEntry()
    {
        // Arrange
        using var client = CreateAuthenticatedClient();
        var entry = CreateTestEntry(sgv: 160);

        await client.PostAsJsonAsync("/api/v1/entries", new[] { entry });

        var listResponse = await client.GetAsync("/api/v1/entries?count=1");
        var entries = await listResponse.Content.ReadFromJsonAsync<Entry[]>(JsonOptions);
        entries.Should().NotBeNull();
        entries!.Should().NotBeEmpty();

        var entryId = entries.First().Id;

        // Act
        var response = await client.DeleteAsync($"/api/v1/entries/{entryId}");

        // Assert
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NoContent);

        // Verify the entry is gone
        var getResponse = await client.GetAsync("/api/v1/entries?count=10");
        var remaining = await getResponse.Content.ReadFromJsonAsync<Entry[]>(JsonOptions);
        remaining.Should().NotBeNull();
        remaining!.Select(e => e.Id).Should().NotContain(entryId);

        Log($"Deleted entry {entryId} and verified removal");
    }

    #endregion
}
