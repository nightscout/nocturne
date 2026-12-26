using System.Net;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Health;
using Nocturne.API.Services.Migration;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Logging;
using static Nocturne.API.Tests.Migration.MigrationJobHarness;

namespace Nocturne.API.Tests.Migration;

/// <summary>
/// A page the decomposer only partly stored must not be counted as fully migrated. The person who
/// deleted a stretch of readings and then re-imported it has to be told those readings stayed away.
/// </summary>
public class MigrationSkippedRecordsTests
{
    private static RoutedNightscout ThreeDocuments(string collection) => new(path =>
        path == $"/api/v1/{collection}.json"
            ? Json(HttpStatusCode.OK,
                """[{"date":1770000000000,"created_at":"2026-02-02T02:40:00Z"},{"date":1770000060000,"created_at":"2026-02-02T02:41:00Z"},{"date":1770000120000,"created_at":"2026-02-02T02:42:00Z"}]""")
            : Json(HttpStatusCode.NotFound));

    private static DecompositionResult Stored(int records, int skippedDeleted = 0, int skippedUnsupported = 0)
    {
        var result = new DecompositionResult { SkippedDeleted = skippedDeleted, SkippedUnsupported = skippedUnsupported };
        for (var i = 0; i < records; i++)
            result.CreatedRecords.Add(new SensorGlucose());
        return result;
    }

    /// <summary>
    /// An entry becomes exactly one record, so one the user deleted is a document nothing was stored
    /// for, and it must not count as migrated.
    /// </summary>
    [Fact]
    public async Task Entries_count_only_what_was_stored_as_migrated()
    {
        await using var provider = MigrationJobHarness.BuildProvider(
            ThreeDocuments("entries"),
            entryOutcome: _ => Stored(records: 1, skippedDeleted: 1, skippedUnsupported: 1));

        var status = await MigrationJobHarness.RunAsync(provider, "entries");

        var entries = status.CollectionProgress["entries"];
        entries.DocumentsMigrated.Should().Be(1, "of three entries one was deleted and one is not stored by Nocturne");
        entries.RecordsStored.Should().Be(1);
        entries.DocumentsSkippedDeleted.Should().Be(1);
        entries.RecordsSkippedDeleted.Should().Be(1);
        entries.DocumentsSkippedUnsupported.Should().Be(1);
        entries.ProgressPercentage.Should().Be(100, "every document was dealt with");
        status.State.Should().Be(MigrationJobState.Completed);
    }

    [Fact]
    public async Task An_entry_refused_alone_counts_as_failed_and_not_as_migrated()
    {
        await using var provider = MigrationJobHarness.BuildProvider(
            ThreeDocuments("entries"),
            entryOutcome: _ =>
            {
                var result = Stored(records: 2);
                result.RefusedAlone = 1;
                return result;
            });

        var status = await MigrationJobHarness.RunAsync(provider, "entries");

        var entries = status.CollectionProgress["entries"];
        (entries.DocumentsMigrated, entries.DocumentsFailed, entries.DocumentsSkippedUnsupported).Should().Be((2, 1, 0));
    }

    /// <summary>
    /// A treatment can become several records, so a deleted record cannot be pinned to a document.
    /// The stored and skipped records are reported instead of claiming more documents than landed.
    /// </summary>
    [Fact]
    public async Task Treatments_report_stored_and_skipped_records_beside_the_documents()
    {
        await using var provider = MigrationJobHarness.BuildProvider(
            ThreeDocuments("treatments"),
            treatmentOutcome: _ => Stored(records: 4, skippedDeleted: 2));

        var status = await MigrationJobHarness.RunAsync(provider, "treatments");

        var treatments = status.CollectionProgress["treatments"];
        treatments.RecordsStored.Should().Be(4);
        treatments.RecordsSkippedDeleted.Should().Be(2);
        treatments.DocumentsSkippedDeleted.Should().Be(0);
        treatments.DocumentsMigrated.Should().Be(3);
        treatments.ProgressPercentage.Should().Be(100);
    }

    [Fact]
    public async Task A_dose_with_no_insulin_and_no_carbs_is_counted_apart_from_an_unsupported_kind()
    {
        await using var provider = MigrationJobHarness.BuildProvider(
            ThreeDocuments("treatments"),
            treatmentOutcome: _ => new DecompositionResult { SkippedEmptyDoses = 2 });

        var status = await MigrationJobHarness.RunAsync(provider, "treatments");

        var treatments = status.CollectionProgress["treatments"];
        treatments.DocumentsSkippedEmptyDose.Should().Be(2);
        treatments.DocumentsSkippedUnsupported.Should().Be(0);
        treatments.DocumentsMigrated.Should().Be(1);
        treatments.ProgressPercentage.Should().Be(100, "every document was dealt with");
    }

    /// <summary>
    /// A treatment that lost its insulin counts as a dose not taken whatever else of it was stored, once however often
    /// the source serves it, and one of which nothing was stored is a skipped document too.
    /// </summary>
    [Fact]
    public async Task Doses_whose_insulin_was_not_taken_are_counted_beside_the_documents()
    {
        const string at = "\"created_at\":\"2026-02-02T02:40:00Z\"";
        await using var provider = MigrationJobHarness.BuildProvider(
            Serving("/api/v1/treatments.json", $$"""
                [
                  {"_id":"a1","eventType":"Meal Bolus","carbs":30,"amount":2,{{at}}},
                  {"_id":"a2","eventType":"Correction Bolus","carbs":0,"amount":2,{{at}}},
                  {"_id":"a3","eventType":"Bolus Wizard","amount":2,{{at}}},
                  {"_id":"a4","eventType":"Unlisted Kind","amount":2,{{at}}},
                  {"_id":"a5","eventType":"Meal Bolus","carbs":30,"insulin":"2,5",{{at}}},
                  {"_id":"a6","eventType":"Correction Bolus","insulin":"2,5",{{at}}},
                  {"_id":"a7","eventType":"Correction Bolus","insulin":2,{{at}}},
                  {"_id":"a6","eventType":"Correction Bolus","insulin":"2,5",{{at}}},
                  {"_id":"a8","eventType":"Carb Correction","carbs":"20 g",{{at}}},
                  {"_id":"a9","eventType":"Temp Basal","rate":"0,8","duration":30,{{at}}}
                ]
                """),
            treatmentOutcome: _ => new DecompositionResult { SkippedUnreadDoses = 3 });

        var status = await MigrationJobHarness.RunAsync(provider, "treatments");

        var treatments = status.CollectionProgress["treatments"];
        treatments.DosesNotTaken.Should().Be(8);
        treatments.DocumentsSkippedUnreadDose.Should().Be(3);
        treatments.DocumentsMigrated.Should().Be(6, "one of the ten is a repeat and three were skipped");
        treatments.ProgressPercentage.Should().Be(100, "every document was dealt with");
    }

    [Fact]
    public async Task Activities_with_no_time_are_counted_apart_and_not_as_migrated()
    {
        await using var provider = MigrationJobHarness.BuildProvider(
            ThreeDocuments("activity"),
            activityOutcome: _ =>
            {
                var result = new ActivityDecomposition { SkippedUndated = 1 };
                result.CreatedRecords.Add(new Activity());
                result.CreatedRecords.Add(new Activity());
                return result;
            });

        var log = new ListLogger();
        var status = await MigrationJobHarness.RunAsync(provider, onCreated: null, ["activity"], log);

        log.Messages.Should().ContainSingle(m => m.Contains("1 with no time"));
        var activity = status.CollectionProgress["activity"];
        activity.DocumentsSkippedUndated.Should().Be(1);
        activity.DocumentsMigrated.Should().Be(2);
        activity.DocumentsSkippedUnsupported.Should().Be(0);
        activity.RecordsStored.Should().Be(2);
        activity.ProgressPercentage.Should().Be(100, "a skipped document needs no further work");
    }

    /// <summary>An edit nothing was written for is met as an edit again by the next pull.</summary>
    [Fact]
    public async Task An_upstream_edit_with_no_time_is_not_recorded_as_applied()
    {
        await using var provider = MigrationJobHarness.BuildProvider(Serving("/api/v1/activity.json",
            """[{"_id":"dated","type":"Exercise","created_at":"2026-02-02T02:40:00Z"},{"_id":"undated","type":"Exercise"}]"""));
        var decomposer = Mock.Get(provider.GetRequiredService<IActivityDecomposer>());
        decomposer
            .Setup(d => d.PointAtStoredAsync(It.IsAny<IReadOnlyList<Activity>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<Activity> page, CancellationToken _) =>
                page.ToDictionary(a => a, _ => PulledCopy.UpstreamEdit));
        List<string?> applied = [];
        decomposer
            .Setup(d => d.RecordAppliedAsync(It.IsAny<IReadOnlyList<Activity>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<Activity> edits, CancellationToken _) => applied.AddRange(edits.Select(a => a.Id)))
            .Returns(Task.CompletedTask);

        await MigrationJobHarness.RunAsync(provider, "activity");

        applied.Should().Equal("dated");
    }

    [Fact]
    public async Task A_page_stored_in_full_reports_nothing_skipped()
    {
        await using var provider = MigrationJobHarness.BuildProvider(
            ThreeDocuments("entries"), entryOutcome: _ => Stored(records: 3));

        var status = await MigrationJobHarness.RunAsync(provider, "entries");

        var entries = status.CollectionProgress["entries"];
        entries.DocumentsMigrated.Should().Be(3);
        entries.RecordsStored.Should().Be(3);
        entries.DocumentsSkippedUnsupported.Should().Be(0);
        entries.RecordsSkippedDeleted.Should().Be(0);
    }
}
