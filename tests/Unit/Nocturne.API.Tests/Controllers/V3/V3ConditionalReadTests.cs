using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Controllers.V3;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models.Queries;

namespace Nocturne.API.Tests.Controllers.V3;

/// <summary>
/// Which v3 reads answer <c>If-Modified-Since</c>: food and settings by id do, every other read by id sends no
/// <c>Last-Modified</c>, and a search always sends what it finds.
/// </summary>
[Trait("Category", "Unit")]
public class V3ConditionalReadTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 5, 400, TimeSpan.Zero);
    private static readonly long Changed = Now.AddMinutes(-1).ToUnixTimeMilliseconds();

    private static T At<T>(T controller, DateTimeOffset? ifModifiedSince, TimeProvider? time = null) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                RequestServices = new ServiceCollection().AddSingleton(time ?? new FakeTimeProvider(Now)).BuildServiceProvider(),
            },
        };
        if (ifModifiedSince is { } since)
            controller.Request.Headers.IfModifiedSince = since.ToString("R", CultureInfo.InvariantCulture);
        return controller;
    }

    private static FoodController Foods(long? srvModified, DateTimeOffset? since, string name = "Apple", TimeProvider? time = null)
    {
        var foods = new Mock<IFoodRepository>();
        foods.Setup(f => f.GetFoodByIdAsync("f1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Food { Id = "f1", Name = name, SrvModified = srvModified });
        return At(new FoodController(
            foods.Object, Mock.Of<IFoodService>(), Mock.Of<IDocumentProcessingService>(), NullLogger<FoodController>.Instance), since, time);
    }

    private static SettingsController SettingsOf(long? srvModified, DateTimeOffset? since)
    {
        var settings = new Mock<ISettingsRepository>();
        settings.Setup(s => s.GetSettingsByIdAsync("s1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Settings { Id = "s1", Key = "s1", SrvModified = srvModified });
        return At(new SettingsController(
            settings.Object, Mock.Of<IDocumentProcessingService>(), NullLogger<SettingsController>.Instance), since);
    }

    private static async Task<(int? Status, string LastModified, string CacheControl)> ReadAsync(
        string collection, long? srvModified, DateTimeOffset? since)
    {
        ControllerBase controller;
        IActionResult result;
        if (collection == "food")
            (controller, result) = Foods(srvModified, since) is var f ? (f, await f.GetFoodById("f1")) : default;
        else
            (controller, result) = SettingsOf(srvModified, since) is var s ? (s, await s.GetSettingsById("s1")) : default;
        return (
            result is ObjectResult ok ? ok.StatusCode : ((StatusCodeResult)result).StatusCode,
            controller.Response.Headers.LastModified.ToString(),
            controller.Response.Headers.CacheControl.ToString());
    }

    [Theory]
    [InlineData("food", 0, 304)]
    [InlineData("food", -1, 200)]
    [InlineData("settings", 0, 304)]
    [InlineData("settings", -1, 200)]
    public async Task Food_and_settings_by_id_answer_the_header(string collection, int secondsAfterTheChange, int status)
    {
        var (answered, lastModified, cacheControl) = await ReadAsync(collection, Changed, Now.AddMinutes(-1).AddSeconds(secondsAfterTheChange));

        answered.Should().Be(status);
        lastModified.Should().Be("Tue, 01 Dec 2026 11:59:05 GMT");
        cacheControl.Should().Be("private, no-cache");
    }

    [Theory]
    [InlineData("food")]
    [InlineData("settings")]
    public async Task Food_and_settings_by_id_send_no_last_modified_just_after_the_change_or_without_one(string collection)
    {
        foreach (var srvModified in new long?[] { Now.ToUnixTimeMilliseconds(), Now.AddMilliseconds(-2400).ToUnixTimeMilliseconds(), null })
        {
            var (answered, lastModified, cacheControl) = await ReadAsync(collection, srvModified, Now);

            answered.Should().Be(200);
            lastModified.Should().BeEmpty();
            cacheControl.Should().Be("private, no-cache");
        }
    }

    [Fact]
    public async Task A_poller_is_sent_a_write_stamped_in_the_second_it_read_and_committed_after_its_read()
    {
        var second = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(second);
        DateTimeOffset? echoed = null;
        var held = "";

        // Reads as a client does: it echoes the Last-Modified it was last sent, and keeps what it holds on a 304.
        async Task<int?> PollAsync(int atMs, string stored, int stampedMs)
        {
            clock.SetUtcNow(second.AddMilliseconds(atMs));
            var controller = Foods(second.AddMilliseconds(stampedMs).ToUnixTimeMilliseconds(), echoed, stored, clock);
            var result = await controller.GetFoodById("f1");
            if (result is not ObjectResult ok)
                return ((StatusCodeResult)result).StatusCode;

            held = stored;
            var sent = controller.Response.Headers.LastModified.ToString();
            echoed = sent.Length > 0 ? DateTimeOffset.Parse(sent, CultureInfo.InvariantCulture) : null;
            return ok.StatusCode;
        }

        await PollAsync(1010, "first", stampedMs: 100);
        await PollAsync(2900, "first", stampedMs: 100);
        held.Should().Be("first");

        await PollAsync(2950, "second", stampedMs: 970);
        held.Should().Be("second", "it carries the same whole second as the write the client held");

        (await PollAsync(3000, "second", stampedMs: 970)).Should().Be(200);
        (await PollAsync(4000, "second", stampedMs: 970)).Should().Be(304);
    }

    public static TheoryData<string, string> SearchesAskedForChangesOnly()
    {
        var cases = new TheoryData<string, string>();
        foreach (var collection in new[] { "entries", "treatments", "devicestatus", "food", "settings", "profile" })
        foreach (var query in new[] { "?if-modified-since=2100-01-01T00:00:00Z", $"?if-none-match=W/\"{Changed}\"", $"?If-None-Match={Changed}" })
            cases.Add(collection, query);
        return cases;
    }

    [Theory]
    [MemberData(nameof(SearchesAskedForChangesOnly))]
    public async Task A_search_ignores_every_condition_and_sends_the_data(string collection, string query)
    {
        var documents = Mock.Of<IDocumentProcessingService>();
        var entries = new Mock<IEntryService>();
        entries.Setup(e => e.QueryEntriesAsync(It.Is<EntryQuery>(q => q.Find == null), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Entry { Id = "d1", Mills = Changed, SrvModified = Changed }]);
        var treatments = new Mock<ITreatmentService>();
        treatments.Setup(t => t.QueryTreatmentsAsync(It.Is<TreatmentQuery>(q => q.Find == null), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Treatment
            {
                Id = "d1",
                EventType = "Meal Bolus",
                CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(Changed).ToString("O"),
                SrvModified = Changed,
            }]);
        var searched = new List<FindQuery>();
        var statuses = new Mock<IDeviceStatusService>();
        statuses.Setup(d => d.GetDeviceStatusesAsync(
                Capture.In(searched), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<ReadSortField>()))
            .ReturnsAsync([new DeviceStatus { Id = "d1", SrvModified = Changed }]);
        var foods = new Mock<IFoodRepository>();
        foods.Setup(f => f.GetFoodWithAdvancedFilterAsync(
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Food { Id = "d1", SrvModified = Changed }]);
        var settings = new Mock<ISettingsRepository>();
        settings.Setup(s => s.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Settings { Id = "d1", Key = "d1", SrvModified = Changed }]);

        T Asked<T>(T controller) where T : ControllerBase
        {
            At(controller, Now.AddYears(1)).Request.QueryString = new QueryString(query);
            controller.Request.Headers.IfNoneMatch = $"W/\"{Changed}\"";
            return controller;
        }

        IActionResult result = collection switch
        {
            "entries" => await Asked(new EntriesController(documents, entries.Object, NullLogger<EntriesController>.Instance)).GetEntries(),
            "treatments" => await Asked(new TreatmentsController(documents, treatments.Object, NullLogger<TreatmentsController>.Instance)).GetTreatments(),
            "devicestatus" => await Asked(new DeviceStatusController(statuses.Object, documents, NullLogger<DeviceStatusController>.Instance)).GetDeviceStatus(),
            "food" => await Asked(new FoodController(foods.Object, Mock.Of<IFoodService>(), documents, NullLogger<FoodController>.Instance)).GetFood(),
            "settings" => await Asked(new SettingsController(settings.Object, documents, NullLogger<SettingsController>.Instance)).GetSettings(),
            _ => await Asked(ProfileSearch(new ProfileChange(null))).GetProfiles(),
        };

        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<V3Envelope<object>>()
            .Which.Result.Should().BeAssignableTo<IEnumerable<object>>().Which.Should().ContainSingle();
        foreach (var find in searched)
            find.Should().BeEquivalentTo(FindQuery.ParseDeviceStatus(null).WithFieldRenamed("identifier", "_id").OnlyValid());
    }

    [Fact]
    public async Task Every_other_document_by_id_is_sent_whole_with_no_last_modified()
    {
        var documents = Mock.Of<IDocumentProcessingService>();
        var entries = new Mock<IEntryService>();
        entries.Setup(e => e.GetEntryByIdAsync("d1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Entry { Id = "d1", Mills = Changed, SrvModified = Changed });
        var treatments = new Mock<ITreatmentService>();
        treatments.Setup(t => t.GetTreatmentByIdAsync("d1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Treatment { Id = "d1", EventType = "Meal Bolus", SrvModified = Changed });
        var statuses = new Mock<IDeviceStatusService>();
        statuses.Setup(d => d.GetDeviceStatusByIdAsync("d1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeviceStatus { Id = "d1", SrvModified = Changed });
        var profiles = new Mock<IProfileProjectionService>();
        profiles.Setup(p => p.GetProfileByIdAsync("d1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Profile { Id = "d1", SrvModified = Changed });

        var entry = At(new EntriesController(documents, entries.Object, NullLogger<EntriesController>.Instance), Now);
        var treatment = At(new TreatmentsController(documents, treatments.Object, NullLogger<TreatmentsController>.Instance), Now);
        var status = At(new DeviceStatusController(statuses.Object, documents, NullLogger<DeviceStatusController>.Instance), Now);
        var profile = At(new ProfileController(
            profiles.Object, Mock.Of<IProfileWriteService>(), documents, NullLogger<ProfileController>.Instance,
            Mock.Of<ICollectionLastModifiedReader>()), Now);

        foreach (var (controller, result) in new (ControllerBase, IActionResult?)[]
        {
            (entry, (await entry.GetEntry("d1")).Result),
            (treatment, (await treatment.GetTreatment("d1")).Result),
            (status, await status.GetDeviceStatusById("d1")),
            (profile, await profile.GetProfileById("d1")),
        })
        {
            result.Should().BeOfType<OkObjectResult>(controller.GetType().Name);
            controller.Response.Headers.LastModified.Should().BeEmpty(controller.GetType().Name);
        }
    }

    private static ProfileController ProfileSearch(ProfileChange change)
    {
        var profiles = new Mock<IProfileProjectionService>();
        profiles.Setup(s => s.GetProfilesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Profile { Id = "p1", SrvModified = Changed }]);
        profiles.Setup(s => s.CountProfilesAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(1);
        var collections = new Mock<ICollectionLastModifiedReader>();
        collections.Setup(c => c.ProfileChangeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(change);
        return At(new ProfileController(
            profiles.Object, Mock.Of<IProfileWriteService>(), Mock.Of<IDocumentProcessingService>(),
            NullLogger<ProfileController>.Instance, collections.Object), null);
    }

    [Theory]
    [InlineData(20, 20)]
    [InlineData(-20, 0)]
    public async Task A_profile_search_sends_the_newer_of_its_documents_and_the_collection_as_its_cursor(int changeSeconds, int cursorSeconds)
    {
        var controller = ProfileSearch(new ProfileChange(DateTimeOffset.FromUnixTimeMilliseconds(Changed).AddSeconds(changeSeconds).UtcDateTime));

        await controller.GetProfiles();

        controller.Response.Headers.ETag.ToString().Should().Be($"W/\"{Changed + (cursorSeconds * 1000)}\"");
    }

    [Fact]
    public async Task A_share_searching_profiles_is_sent_no_last_modified()
    {
        var controller = ProfileSearch(new ProfileChange(null, Unreadable: true));

        (await controller.GetProfiles()).Should().BeOfType<OkObjectResult>();

        controller.Response.Headers.LastModified.Should().BeEmpty();
        controller.Response.Headers.ETag.Should().NotBeEmpty("AAPS fails on a search with none");
    }

    [Fact]
    public async Task A_member_searching_profiles_is_sent_last_modified()
    {
        var controller = ProfileSearch(new ProfileChange(null));

        (await controller.GetProfiles()).Should().BeOfType<OkObjectResult>();

        controller.Response.Headers.LastModified.ToString().Should().Be("Tue, 01 Dec 2026 11:59:05 GMT");
    }
}
