using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models;
using Xunit;
using static Nocturne.Connectors.Glooko.Tests.Services.GlookoAccount;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>A sync logs, for each field whose clock is open, how many of its times fit which reading.</summary>
public class GlookoClockCheckSyncTests
{
    /// <summary>12:00 on the wall in Brisbane, uploaded two minutes later when it is local time.</summary>
    private const string Local = "\"timestamp\":\"2026-07-20T12:00:00.000Z\",\"createdAt\":\"2026-07-20T02:02:00.000Z\"";

    private const string Food = $$"""{"foods":[{"guid":"f1",{{Local}},"carbs":60,"name":"Rice"}],"lastPage":true}""";

    private static readonly string FitsLocal = "1 fit local time, 0 fit UTC, 0 fit both, 0 fit neither, 0 have no upload time";
    private static readonly string FitsUtc = "0 fit local time, 1 fit UTC, 0 fit both, 0 fit neither, 0 have no upload time";

    private static GlookoAccount Account(bool ssv2, bool v3, Dictionary<string, string> answers) => new()
    {
        Config = { UseSsv2Sync = ssv2, UseV3Api = v3 },
        History = { From("Australia/Brisbane", DateTime.MinValue) },
        Answers = answers,
    };

    private static IEnumerable<string> Clocks(GlookoAccount account) =>
        account.Log.Logger.Messages.Where(message => message.Contains("Clock of the Glooko"))
            .Select(message => message[(message.IndexOf("Clock of the Glooko ", StringComparison.Ordinal) + 20)..]);

    [Fact]
    public async Task An_SSV2_sync_logs_every_open_field_it_read()
    {
        static string Page(string property, string record) =>
            $$"""{"{{property}}":[{{{record}}}],"lastPage":true,"lastUpdatedAt":"2026-07-21T04:00:00.000Z","lastGuid":"last"}""";
        var account = Account(ssv2: true, v3: false, new Dictionary<string, string>
        {
            ["/api/v2/foods"] = Food,
            ["/api/v2/notes"] = Page("notes", $"{Local},\"value\":\"x\""),
            ["/api/v2/exercises"] = Page("exercises", $"{Local},\"duration\":1800"),
            ["/api/v2/weights"] = Page("weights", $"{Local},\"value\":86700"),
            ["/api/v2/validic/weights"] = Page("weights", $"{Local},\"weight\":68.5"),
            ["/api/v2/validic/routines"] = Page("routines", $"{Local},\"steps\":10"),
            ["/api/v2/validic/biometric_measurements"] = Page("biometricMeasurements", $"{Local},\"restingHeartrate\":58"),
            ["/api/v2/pumps/settings"] = Page(
                "settings", "\"pump_timestamp\":\"2026-07-20T12:00:00.000Z\",\"updated_at\":\"2026-07-20T12:02:00.000Z\""),
        });

        (await account.SyncAsync()).Success.Should().BeTrue();

        Clocks(account).Should().BeEquivalentTo(
        [
            .. new[] { "food", "note", "exercise", "weight", "third-party weight", "steps", "heart rate" }
                .Select(field => $"{field} timestamp: {FitsLocal}"),
            $"pump settings pump_timestamp: {FitsUtc}",
        ]);
    }

    [Fact]
    public async Task A_V2_sync_logs_the_foods()
    {
        var account = Account(ssv2: false, v3: false, new Dictionary<string, string> { ["/api/v2/foods"] = Food });

        (await account.SyncAsync()).Success.Should().BeTrue();

        Clocks(account).Should().Equal($"food timestamp: {FitsLocal}");
    }

    [Theory]
    [InlineData("\"createdAt\":\"2026-07-20T02:02:00.000Z\"", "\"updatedAt\":\"2026-07-21T00:00:00.000Z\"")]
    [InlineData("\"updatedAt\":\"2026-07-21T00:00:00.000Z\"", "\"createdAt\":\"2026-07-20T02:02:00.000Z\"")]
    public async Task A_V3_sync_logs_the_meals_by_the_stamps_of_the_entry_and_the_meal_and_the_foods(string entry, string meal)
    {
        var account = Account(ssv2: false, v3: true, new Dictionary<string, string>
        {
            [Graph] = """{"series":{}}""",
            [Histories] = $$$"""
                {"histories":[{"type":"meals",{{{entry}}},"item":{"guid":"m1","timestamp":"2026-07-20T12:00:00.000Z",{{{meal}}},
                 "carbs":60,"foods":[{"guid":"f1","name":"Rice","carbs":60}]}},
                 {"type":"exercises",{{{entry}}},"item":{"timestamp":"2026-07-20T12:00:00.000Z"}}]}
                """,
            ["/api/v2/foods"] = Food,
        });

        await account.SyncAsync(SyncDataType.CarbIntake, SyncDataType.Food);

        Clocks(account).Should().Equal($"food timestamp: {FitsLocal}", $"history meal timestamp: {FitsLocal}");
    }

    [Fact]
    public async Task A_stamp_that_is_no_text_costs_no_record()
    {
        var account = Account(ssv2: false, v3: false, new Dictionary<string, string>
        {
            ["/api/v2/foods"] = Food.Replace("\"2026-07-20T02:02:00.000Z\"", "1784512920,\"updatedAt\":{\"x\":1}"),
        });

        (await account.SyncAsync()).Success.Should().BeTrue();

        account.Of<Nocturne.Core.Models.V4.CarbIntake>().Should().ContainSingle();
        Clocks(account).Should().ContainSingle().Which.Should().EndWith("1 have no upload time");
    }

    [Fact]
    public async Task A_sync_that_signs_in_again_counts_a_record_once()
    {
        var account = Account(ssv2: false, v3: false, new Dictionary<string, string> { ["/api/v2/foods"] = Food });
        account.SessionEndsAt = Nocturne.Connectors.Glooko.Configurations.GlookoConstants.V3DeviceSettingsPath;

        await account.SyncAsync();

        Clocks(account).Should().Equal($"food timestamp: {FitsLocal}");
    }
}
