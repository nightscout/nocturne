using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V3;
using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V3;

/// <summary>
/// A v3 profile search filters and orders by the fields it names. One that names only the date or the id assembles
/// the documents of its page alone.
/// </summary>
[Trait("Category", "Unit")]
public class V3ProfileSearchTests
{
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    private static long Day(double day) => Start.AddDays(day).ToUnixTimeMilliseconds();

    /// <summary>The start order is a, b, c, d. "b" has no date, and "a" is an old profile imported last.</summary>
    private static readonly Profile[] Stored =
    [
        Stub("a", start: 0, date: Day(0), defaultProfile: "Beta", createdDay: 50, modified: 400, dia: 5),
        Stub("b", start: 1, date: null, defaultProfile: "alpha", createdDay: 11, modified: 300, dia: 10),
        Stub("c", start: 2, date: Day(9), defaultProfile: "Gamma", createdDay: 12, modified: 200, dia: 9),
        Stub("d", start: 3, date: Day(3), defaultProfile: "Beta", createdDay: 13, modified: 100, dia: 5),
    ];

    private readonly Mock<IProfileProjectionService> _profiles = new();

    public V3ProfileSearchTests()
    {
        _profiles
            .Setup(s => s.GetProfilesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int count, int skip, bool descending, CancellationToken _) =>
                (descending ? Stored.Reverse() : Stored).Skip(skip).Take(count).ToList());
        _profiles
            .Setup(s => s.GetProfileDatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. Stored.Select(p => new ProfileDocumentDate(p.Id!, p.Date ?? p.Mills, p.Mills))]);
        _profiles
            .Setup(s => s.GetProfilesByIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> ids, CancellationToken _) =>
                Stored.Where(p => ids.Contains(p.Id!)).ToDictionary(p => p.Id!));
    }

    [Theory]
    [InlineData("", "abcd")]
    [InlineData("sort=date", "abdc")]
    [InlineData("sort$desc=date", "cdba")]
    [InlineData("sort$desc=date&limit=1", "c")]
    [InlineData("sort=date&skip=1&limit=2", "bd")]
    [InlineData("sort=startDate", "abcd")]
    [InlineData("sort$desc=startDate", "dcba")]
    [InlineData("sort=created_at", "bcda")]
    [InlineData("sort=srvModified", "dcba")]
    [InlineData("sort=defaultProfile", "adcb")]
    [InlineData("sort$desc=defaultProfile", "bcda")]
    [InlineData("sort=store.Default.dia", "adcb")]
    [InlineData("sort=utcOffset", "bcda")]
    [InlineData("sort$desc=utcOffset", "adcb")]
    [InlineData("sort=noSuchField", "abcd")]
    [InlineData("sort$desc=noSuchField", "dcba")]
    [InlineData("sort$desc=identifier", "dcba")]
    [InlineData("defaultProfile$eq=Beta", "ad")]
    [InlineData("defaultProfile$eq=Beta&skip=1&limit=1", "d")]
    [InlineData("defaultProfile$eq=Beta&sort$desc=date", "da")]
    [InlineData("defaultProfile$eq=beta", "")]
    [InlineData("defaultProfile$ne=Gamma&sort=date", "abd")]
    [InlineData("srvModified$gte=200", "abc")]
    [InlineData("srvModified$gte=200&sort=srvModified&limit=2", "cb")]
    [InlineData("filter={\"defaultProfile\":\"Gamma\"}", "c")]
    public async Task ASearchIsFilteredOrderedAndPaged(string query, string expected) =>
        string.Concat((await SearchAsync(query)).Select(id => (char)('a' + id[^1] - '1'))).Should().Be(expected);

    [Theory]
    [InlineData("date$lte={2}&sort$desc=date&limit=1", "b")]
    [InlineData("date$lte={3}&sort$desc=date&limit=1", "d")]
    [InlineData("date$gt={2}", "cd")]
    [InlineData("date$gte={1}&date$lt={9}", "bd")]
    [InlineData("date$lt={0}", "")]
    public async Task ADateFilterReadsAProfileWithoutADateByItsStart(string query, string expected)
    {
        for (var day = 0; day <= 9; day++)
            query = query.Replace($"{{{day}}}", Day(day).ToString());

        await ASearchIsFilteredOrderedAndPaged(query, expected);

        OnlyThePageWasAssembled(expected.Length);
    }

    [Theory]
    [InlineData("sort$desc=date&limit=1", 1)]
    [InlineData("identifier$in=5f8d0c1e8a7b4c3d9e5f0002|5f8d0c1e8a7b4c3d9e5f0003&sort=date", 2)]
    public async Task ASearchThatNamesOnlyDatesAndIdsAssemblesItsPageAlone(string query, int assembled)
    {
        (await SearchAsync(query)).Should().HaveCount(assembled);

        OnlyThePageWasAssembled(assembled);
    }

    [Fact]
    public async Task AnUndatedProfileIsServedWithoutADate()
    {
        var served = (await ResultAsync("sort=defaultProfile")).Single(p => p.GetProperty("identifier").GetString()!.EndsWith('2'));

        served.TryGetProperty("date", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData(Scope.TherapyRead, "")]
    [InlineData(Scope.TherapyReadWrite, "a")]
    public async Task ASearchComparesOnlyWhatItsAnswerShows(string scope, string expected)
    {
        Profile[] uploaded = [Stub("a", 0, null, "Beta", 1, 1, 5), Stub("b", 1, null, "Beta", 1, 1, 5)];
        uploaded[0].LoopSettings = new LoopProfileSettings { DeviceToken = "phone" };
        Serves(uploaded);

        string.Concat((await SearchAsync("loopSettings.deviceToken$eq=phone", scope)).Select(id => (char)('a' + id[^1] - '1')))
            .Should().Be(expected);
    }

    [Fact]
    public async Task ASearchEndsWithItsCaller()
    {
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();

        await FluentActions.Awaiting(() => Controller("defaultProfile$eq=Beta").GetProfiles(caller.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    private void Serves(IReadOnlyList<Profile> profiles) =>
        _profiles
            .Setup(s => s.GetProfilesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(profiles);

    private void OnlyThePageWasAssembled(int documents)
    {
        _profiles.Verify(
            s => s.GetProfilesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _profiles.Verify(
            s => s.GetProfilesByIdAsync(It.Is<IReadOnlyCollection<string>>(ids => ids.Count == documents), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private async Task<string[]> SearchAsync(string query, string scope = Scope.TherapyReadWrite) =>
        [.. (await ResultAsync(query, scope)).Select(profile => profile.GetProperty("identifier").GetString()!)];

    private ProfileController Controller(string query, string scope = Scope.TherapyReadWrite)
    {
        var context = new DefaultHttpContext { Request = { QueryString = new QueryString("?" + query) } };
        context.SetGrantedScopes(Scope.Normalize([scope]));
        return new ProfileController(
            _profiles.Object, Mock.Of<IProfileWriteService>(), Mock.Of<IDocumentProcessingService>(),
            NullLogger<ProfileController>.Instance, Mock.Of<ICollectionLastModifiedReader>())
        {
            ControllerContext = new() { HttpContext = context },
        };
    }

    private async Task<JsonElement[]> ResultAsync(string query, string scope = Scope.TherapyReadWrite)
    {
        var result = await Controller(query, scope).GetProfiles();

        var body = JsonSerializer.SerializeToElement(result.Should().BeOfType<OkObjectResult>().Which.Value, JsonSerializerOptions.Web);
        return [.. body.GetProperty("result").EnumerateArray()];
    }

    private static Profile Stub(
        string name, int start, long? date, string defaultProfile, int createdDay, long modified, double dia) => new()
        {
            Id = $"5f8d0c1e8a7b4c3d9e5f000{name[0] - 'a' + 1}",
            // Texts whose characters are not in the order of the instants they name
            StartDate = Start.AddDays(start).ToOffset(TimeSpan.FromHours(start == 0 ? 14 : -12)).ToString("yyyy-MM-ddTHH:mm:sszzz"),
            Mills = Day(start),
            Date = date,
            DefaultProfile = defaultProfile,
            CreatedAt = Start.AddDays(createdDay).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            SrvModified = modified,
            UtcOffset = name == "a" ? 0 : null,
            Store = new() { ["Default"] = new ProfileData { Dia = dia } },
        };
}
