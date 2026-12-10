using System.Net;
using Nocturne.API.Services.Migration;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;
using static Nocturne.API.Tests.Migration.MigrationJobHarness;

namespace Nocturne.API.Tests.Migration;

[Trait("Category", "Unit")]
public class MigrationImportSourceTests
{
    private static RoutedNightscout Serving(string collection, string body) => new(path =>
        path == $"/api/v1/{collection}.json" ? Json(HttpStatusCode.OK, body) : Json(HttpStatusCode.NotFound));

    [Fact]
    public async Task Entries_without_a_source_are_stamped_and_one_naming_a_source_keeps_it()
    {
        var pages = new List<Entry>();
        await using var provider = BuildProvider(
            Serving("entries", """
                [{"type":"sgv","sgv":100,"date":1770000000000,"created_at":"2026-02-02T02:40:00Z"},
                 {"type":"sgv","sgv":110,"date":1770000060000,"created_at":"2026-02-02T02:41:00Z","data_source":"dexcom-connector"},
                 {"type":"sgv","sgv":120,"date":1770000120000,"created_at":"2026-02-02T02:42:00Z","data_source":""}]
                """),
            entryOutcome: page =>
            {
                pages.AddRange(page);
                return new DecompositionResult();
            });

        await RunAsync(provider, "entries");

        pages.Select(e => e.DataSource).Should().BeEquivalentTo(
            [DataSources.NightscoutApiImport, DataSources.DexcomConnector, DataSources.NightscoutApiImport]);
    }

    [Fact]
    public async Task Treatments_without_a_source_are_stamped_and_one_naming_a_source_keeps_it()
    {
        var pages = new List<Treatment>();
        await using var provider = BuildProvider(
            Serving("treatments", """
                [{"eventType":"Correction Bolus","insulin":1.5,"created_at":"2026-02-02T02:40:00Z"},
                 {"eventType":"Correction Bolus","insulin":2,"created_at":"2026-02-02T02:41:00Z","data_source":"glooko-connector"},
                 {"eventType":"Correction Bolus","insulin":3,"created_at":"2026-02-02T02:42:00Z","data_source":""}]
                """),
            treatmentOutcome: page =>
            {
                pages.AddRange(page);
                return new DecompositionResult();
            });

        await RunAsync(provider, "treatments");

        pages.Select(t => t.DataSource).Should().BeEquivalentTo(
            [DataSources.NightscoutApiImport, DataSources.GlookoConnector, DataSources.NightscoutApiImport]);
    }

    [Fact]
    public async Task Activities_without_a_source_are_stamped_and_one_naming_a_source_keeps_it()
    {
        var pages = new List<Activity>();
        await using var provider = BuildProvider(
            Serving("activity", """
                [{"name":"Run","created_at":"2026-02-02T02:40:00Z"},
                 {"name":"Walk","created_at":"2026-02-02T02:41:00Z","data_source":"glooko-connector"},
                 {"name":"Ride","created_at":"2026-02-02T02:42:00Z","data_source":""}]
                """),
            activityPages: pages);

        await RunAsync(provider, "activity");

        pages.Select(a => a.DataSource).Should().BeEquivalentTo(
            [DataSources.NightscoutApiImport, DataSources.GlookoConnector, DataSources.NightscoutApiImport]);
    }

    [Fact]
    public async Task Device_statuses_are_imported_under_the_import_source()
    {
        var sources = new List<string?>();
        await using var provider = BuildProvider(
            Serving("devicestatus", """[{"device":"loop://iPhone","created_at":"2026-02-02T02:40:00Z"}]"""),
            deviceStatusSources: sources);

        await RunAsync(provider, "devicestatus");

        sources.Should().Equal(DataSources.NightscoutApiImport);
    }

    [Theory]
    [InlineData(MigrationMode.Api, DataSources.NightscoutApiImport)]
    [InlineData(MigrationMode.MongoDb, DataSources.MongoDbImport)]
    public void Each_mode_has_its_own_import_source(MigrationMode mode, string expected) =>
        MigrationJob.ImportSourceFor(mode).Should().Be(expected);
}
