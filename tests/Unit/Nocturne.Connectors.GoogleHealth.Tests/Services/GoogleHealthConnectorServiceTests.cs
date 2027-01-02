using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.GoogleHealth.Configurations;
using Nocturne.Connectors.GoogleHealth.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Health;
using Nocturne.Infrastructure.Outbound;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.GoogleHealth.Tests.Services;

public class GoogleHealthConnectorServiceTests
{
    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("\"legacy\"")]
    [InlineData("true")]
    [InlineData("1.5")]
    [InlineData("9223372036854775807")]
    [InlineData("2147483647")]
    [InlineData("0")]
    [InlineData("-3")]
    public async Task Unreadable_retry_window_sizes_do_not_stop_the_import(string chunkDays)
    {
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath == "/token"
            ? Json($$"""{"access_token":"access","expires_in":3600,"scope":"{{GoogleHealthClient.MetricsScope}}"}""")
            : Json("{\"dataPoints\":[]}"));
        fixture.State.Vendor[GoogleHealthState.BackfillChunkDays] = JsonNode.Parse(chunkDays)!;
        var result = await fixture.Service.SyncDataAsync(new SyncRequest(), fixture.Configuration(), default);
        Assert.True(result.Success);
        Assert.True(fixture.State.Resume.ContainsKey(GoogleHealthState.LastSyncedTo));
        Assert.True(fixture.State.Resume.ContainsKey(GoogleHealthState.BackfillCursor));
    }

    [Fact]
    public async Task Page_progress_is_coalesced_but_phase_transitions_include_the_final_count()
    {
        var clock = new FakeTimeProvider(Now);
        var pages = 0;
        var fixture = new Fixture(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/token")
                return Json($$"""{"access_token":"access","expires_in":3600,"scope":"{{GoogleHealthClient.MetricsScope}}"}""");
            clock.Advance(TimeSpan.FromMilliseconds(250));
            pages++;
            return Json(pages < 10 ? $$"""{"dataPoints":[],"nextPageToken":"{{pages}}"}""" : "{\"dataPoints\":[]}");
        }, clock);
        var from = Now.UtcDateTime.AddDays(-1);
        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { From = from, To = from.AddHours(1) }, fixture.Configuration(), default);

        Assert.True(result.Success);
        Assert.Equal(10, pages);
        fixture.Coordinator.Verify(value => value.ReportAsync(It.IsAny<Guid>(), GoogleHealthSyncPhase.Reading,
            "weight", 0, 1, It.Is<int?>(count => count > 0)), Times.Once);
        fixture.Coordinator.Verify(value => value.ReportAsync(It.IsAny<Guid>(), GoogleHealthSyncPhase.Reading,
            "weight", 0, 1, 8), Times.Once);
        fixture.Coordinator.Verify(value => value.ReportAsync(It.IsAny<Guid>(), GoogleHealthSyncPhase.Integrating,
            "weight", 0, 1, 10), Times.Once);
    }

    [Fact]
    public async Task First_live_import_uses_one_clock_snapshot_at_utc_midnight()
    {
        var now = new DateTimeOffset(2026, 9, 30, 23, 59, 58, TimeSpan.Zero);
        var clock = new MidnightTimeProvider(now);
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath == "/token"
            ? Json($$"""{"access_token":"access","expires_in":3600,"scope":"{{GoogleHealthClient.MetricsScope}}"}""")
            : Json("{\"dataPoints\":[]}"), clock);
        fixture.State.Resume[GoogleHealthState.LookedBackAt] = now.UtcDateTime;
        var config = fixture.Configuration();
        config.ImportFrom = now.UtcDateTime.Date.ToString("O");

        var result = await fixture.Service.SyncDataAsync(new SyncRequest(), config, default);

        Assert.True(result.Success);
        Assert.Equal(2, clock.Reads);
        var importRead = now.AddSeconds(1);
        fixture.Writer.Verify(writer => writer.BeginReconciliationAsync(
            It.IsAny<IReadOnlyCollection<string>>(),
            new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero), importRead,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    private sealed class MidnightTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        public int Reads { get; private set; }
        public override DateTimeOffset GetUtcNow() => initial.AddSeconds(Reads++);
    }

    /// <summary>A sub-second instant mid-month, so a test's day and month arithmetic and the live
    /// window's minute rounding read the same clock as the service.</summary>
    private static readonly DateTimeOffset Now = new(2026, 10, 21, 4, 24, 59, 999, TimeSpan.Zero);

    [Theory]
    [InlineData("weight")]
    [InlineData("sleep")]
    public async Task A_malformed_later_page_abandons_reconciliation_and_preserves_the_cursor(string type)
    {
        var calls = 0;
        var sample = Now.AddMinutes(-10);
        var valid = type == "weight"
            ? """{"name":"retained","weight":{"sampleTime":{"physicalTime":"TIME"},"weightGrams":72500}}""".Replace("TIME", sample.ToString("O"))
            : """{"name":"retained","sleep":{"interval":{"startTime":"START","endTime":"END"}}}"""
                .Replace("START", sample.AddHours(-8).ToString("O")).Replace("END", sample.ToString("O"));
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath == "/token"
            ? Json($$"""{"access_token":"access","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.ScopeFor(type)}}"}""")
            : Json(++calls == 1 ? "{\"dataPoints\":[" + valid + "],\"nextPageToken\":\"next\"}"
                : "{\"dataPoints\":[" + valid + ",{\"name\":\"malformed\"}]}"), new FakeTimeProvider(Now));
        var config = fixture.Configuration();
        config.SyncBodyWeight = type == "weight";
        config.SyncSleep = type == "sleep";
        fixture.SetSession("refresh", GoogleHealthClient.ScopeFor(type));
        var result = await fixture.Service.SyncDataAsync(new SyncRequest { From = sample.AddHours(-23).UtcDateTime, To = sample.AddHours(1).UtcDateTime }, config, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("invalid_google_data", result.Message);
        Assert.Equal(ConnectorSyncReason.GoogleHealthInvalidGoogleData, result.Reason);
        fixture.Writer.Verify(writer => writer.CompleteReconciliationAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        fixture.Writer.Verify(writer => writer.AbandonReconciliationAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Null(fixture.LastSavedConfiguration);
        Assert.Equal([GoogleHealthState.LookedBackAt], fixture.State.Resume.Keys);
    }

    [Fact]
    public async Task A_session_from_a_former_client_is_revoked_and_cleared_without_reading()
    {
        var requests = new List<string>();
        var fixture = new Fixture(request =>
        {
            requests.Add(request.RequestUri!.AbsolutePath + " " + request.Content?.ReadAsStringAsync().GetAwaiter().GetResult());
            return Json("{}");
        });
        fixture.SetSession("refresh", GoogleHealthClient.MetricsScope);
        var config = fixture.Configuration();
        config.SessionClientId = "former.apps.googleusercontent.com";

        var result = await fixture.Service.SyncDataAsync(new SyncRequest(), config, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("client_changed", result.Message);
        Assert.Equal(ConnectorSyncReason.GoogleHealthClientChanged, result.Reason);
        Assert.Equal(["/revoke token=refresh"], requests);
        Assert.False(fixture.Secrets.ContainsKey("refreshToken"));
    }

    [Fact]
    public async Task Disabled_connector_skips_polling_without_a_refresh_token()
    {
        var fixture = new Fixture(_ => throw new InvalidOperationException("Google must not be called"));
        var config = fixture.Configuration();
        config.Enabled = false;
        config.RefreshToken = null;
        fixture.SetSession(null, "");

        var result = await fixture.Service.SyncDataAsync(new SyncRequest(), config, CancellationToken.None);

        Assert.True(result.Success);
        fixture.Writer.Verify(value => value.BeginReconciliationAsync(
            It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTimeOffset>(),
            It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Never);
        fixture.Writer.Verify(value => value.WriteAsync(
            It.IsAny<IReadOnlyCollection<GoogleHealthReading>>(),
            It.IsAny<IReadOnlyCollection<Nocturne.Core.Models.SleepSession>>(),
            It.IsAny<int>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Google_revoked_refresh_token_disables_further_polls_and_preserves_import_settings()
    {
        var calls = 0;
        var fixture = new Fixture(_ =>
        {
            ++calls;
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":"invalid_grant"}""", Encoding.UTF8, "application/json")
            };
        });
        fixture.SetSession("revoked-refresh", GoogleHealthClient.MetricsScope);
        fixture.StoredConfiguration = """{"enabled":true,"importFrom":"2026-01-01T00:00:00Z","historyDays":14,"sentinel":"kept"}""";
        var config = fixture.Configuration();
        var result = await fixture.Service.SyncDataAsync(new SyncRequest(), config, default);
        Assert.Equal("reconnect_required", result.Message);
        Assert.Equal(ConnectorSyncReason.GoogleHealthReconnectRequired, result.Reason);
        Assert.False(fixture.Secrets.ContainsKey("refreshToken"));
        using var saved = JsonDocument.Parse(fixture.StoredConfiguration);
        Assert.Equal("2026-01-01T00:00:00Z", saved.RootElement.GetProperty("importFrom").GetString());
        Assert.Equal(14, saved.RootElement.GetProperty("historyDays").GetInt32());
        Assert.Equal("kept", saved.RootElement.GetProperty("sentinel").GetString());
        Assert.True((await fixture.Service.SyncDataAsync(new SyncRequest(), config, default)).Success);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Sync_fetches_selected_data_and_publishes_to_native_health_services()
    {
        var sampleTime = Now.AddMinutes(-10);
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"rotated","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            var path when path.Contains("/weight/") => PointInWindow(
                request, sampleTime,
                """{"weight":{"sampleTime":{"physicalTime":"TIME"},"weightGrams":72500}}"""),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        }, new FakeTimeProvider(Now));
        var config = fixture.Configuration();
        config.HistoryDays = 30;

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest(), config, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(1, result.ItemsSynced[SyncDataType.BodyWeight]);
        fixture.Writer.Verify(value => value.WriteAsync(
            It.Is<IReadOnlyCollection<GoogleHealthReading>>(items =>
                items.Count == 1 && items.Single().Value == 72.5m),
            It.Is<IReadOnlyCollection<Nocturne.Core.Models.SleepSession>>(items => items.Count == 0),
            2,
            It.IsAny<WriteOrigin>(),
            It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal("rotated", fixture.Secrets["refreshToken"]);
    }

    [Fact]
    public async Task Sync_imports_meals_and_fluid_intake_under_the_nutrition_scope()
    {
        var eaten = Now.AddMinutes(-10);
        var scopes = $"{GoogleHealthClient.MetricsScope} {GoogleHealthClient.NutritionScope}";
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","expires_in":3600,"scope":"{{scopes}}"}"""),
            var path when path.Contains("/nutrition-log/") => PointInWindow(
                request, eaten,
                """{"name":"users/me/dataTypes/nutrition-log/dataPoints/a","nutritionLog":{"interval":{"startTime":"TIME","startUtcOffset":"0s","endTime":"TIME"},"foodDisplayName":"Oatmeal","mealType":"BREAKFAST","totalCarbohydrate":{"grams":27}}}"""),
            var path when path.Contains("/hydration-log/") => PointInWindow(
                request, eaten,
                """{"name":"users/me/dataTypes/hydration-log/dataPoints/b","hydrationLog":{"interval":{"startTime":"TIME","startUtcOffset":"0s","endTime":"TIME"},"amountConsumed":{"milliliters":250}}}"""),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        }, new FakeTimeProvider(Now));
        fixture.SetSession("refresh", scopes);
        var config = fixture.Configuration();
        config.SyncBodyWeight = false;
        config.SyncFood = true;
        config.SyncHydration = true;
        config.NutritionAsCarbs = true;
        config.NutritionToLoops = true;

        var result = await fixture.Service.SyncDataAsync(new SyncRequest(), config, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(1, result.ItemsSynced[SyncDataType.Food]);
        Assert.Equal(1, result.ItemsSynced[SyncDataType.Hydration]);
        fixture.Writer.Verify(value => value.WriteNutritionAsync(
            It.Is<IReadOnlyCollection<GoogleHealthNutritionLog>>(logs =>
                logs.Count == 1 && logs.Single().FoodName == "Oatmeal" && logs.Single().CarbsGrams == 27m),
            true, true, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
        fixture.Writer.Verify(value => value.WriteAsync(
            It.Is<IReadOnlyCollection<GoogleHealthReading>>(items =>
                items.Count == 1 && items.Single().DataType == "hydration-log" && items.Single().Value == 250m),
            It.IsAny<IReadOnlyCollection<Nocturne.Core.Models.SleepSession>>(),
            It.IsAny<int>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>A save in another process turns meals to the loop off while this sync runs.</summary>
    [Fact]
    public async Task Sync_writes_each_page_of_meals_in_the_form_saved_then_and_ends_by_enforcing_it()
    {
        var eaten = Now.AddMinutes(-10);
        var scopes = $"{GoogleHealthClient.MetricsScope} {GoogleHealthClient.NutritionScope}";
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","expires_in":3600,"scope":"{{scopes}}"}"""),
            var path when path.Contains("/nutrition-log/") => PointInWindow(
                request, eaten,
                """{"name":"users/me/dataTypes/nutrition-log/dataPoints/a","nutritionLog":{"interval":{"startTime":"TIME","startUtcOffset":"0s","endTime":"TIME"},"foodDisplayName":"Oatmeal","mealType":"BREAKFAST","totalCarbohydrate":{"grams":27}}}"""),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        }, new FakeTimeProvider(Now));
        fixture.SetSession("refresh", scopes);
        var config = fixture.Configuration();
        config.SyncBodyWeight = false;
        config.SyncFood = true;
        config.NutritionAsCarbs = true;
        config.NutritionToLoops = true;
        fixture.Writer.Setup(value => value.BeginReconciliationAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTimeOffset>(),
                It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Callback(() => config.NutritionToLoops = false)
            .ReturnsAsync(() => Guid.NewGuid());

        var result = await fixture.Service.SyncDataAsync(new SyncRequest(), config, CancellationToken.None);

        Assert.True(result.Success);
        fixture.Writer.Verify(value => value.WriteNutritionAsync(
            It.IsAny<IReadOnlyCollection<GoogleHealthNutritionLog>>(), true, true,
            It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
        fixture.Writer.Verify(value => value.WriteNutritionAsync(
            It.Is<IReadOnlyCollection<GoogleHealthNutritionLog>>(logs => logs.Count == 1), true, false,
            WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
        fixture.Writer.Verify(value => value.EnforceNutritionFormAsync(true, true, It.IsAny<CancellationToken>()), Times.Never);
        fixture.Writer.Verify(value => value.EnforceNutritionFormAsync(true, false, It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    [Fact]
    public async Task A_live_sync_reads_food_and_fluid_logs_again_from_the_previous_local_day()
    {
        var scopes = $"{GoogleHealthClient.MetricsScope} {GoogleHealthClient.NutritionScope}";
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","expires_in":3600,"scope":"{{scopes}}"}"""),
            _ => Json("{\"dataPoints\":[]}")
        }, new FakeTimeProvider(Now));
        fixture.SetSession("refresh", scopes);
        fixture.State.Resume[GoogleHealthState.LastSyncedTo] = Now.AddMinutes(-15).UtcDateTime;
        var config = fixture.Configuration();
        config.SyncFood = true;
        config.SyncHydration = true;

        var result = await fixture.Service.SyncDataAsync(new SyncRequest(), config, CancellationToken.None);

        Assert.True(result.Success);
        var twoDaysBack = new DateTimeOffset(2026, 10, 19, 0, 0, 0, TimeSpan.Zero);
        var liveFrom = new DateTimeOffset(2026, 10, 21, 4, 4, 0, TimeSpan.Zero);
        foreach (var log in new[] { "nutrition-log", "hydration-log" })
            fixture.Writer.Verify(writer => writer.BeginReconciliationAsync(
                It.Is<IReadOnlyCollection<string>>(types => types.Single() == log), twoDaysBack, Now, It.IsAny<CancellationToken>()), Times.Once);
        fixture.Writer.Verify(writer => writer.BeginReconciliationAsync(
            It.Is<IReadOnlyCollection<string>>(types => types.Single() == "weight"), liveFrom, Now, It.IsAny<CancellationToken>()), Times.Once);
    }

    private static string Night(string name, string end, string stage) =>
        $$$"""{"name":"users/me/dataTypes/sleep/dataPoints/{{{name}}}","sleep":{"interval":{"startTime":"2026-10-20T23:00:00Z","endTime":"{{{end}}}"},"stages":[{"startTime":"2026-10-20T23:00:00Z","endTime":"{{{end}}}","type":"{{{stage}}}"}]}}""";

    /// <summary>
    /// A tracker uploads a night after a sync has passed its end. A later sync stores it, and the syncs after that read it
    /// again and write it only when Google changed it, or when a range a person asked for may have withdrawn it.
    /// </summary>
    [Fact]
    public async Task A_night_uploaded_after_a_sync_passed_its_end_is_written_once()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 21, 7, 30, 0, TimeSpan.Zero));
        const string end = "2026-10-21T07:00:00Z";
        string? night = null;
        var fixture = new Fixture(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/token")
                return Json($$"""{"access_token":"access","expires_in":3600,"scope":"{{GoogleHealthClient.SleepScope}}"}""");
            var (from, to) = FilterWindow(request);
            return Json($$"""{"dataPoints":[{{(night is not null && from <= ParseFilterTime(end) && ParseFilterTime(end) < to ? night : "")}}]}""");
        }, clock);
        fixture.SetSession("refresh", GoogleHealthClient.SleepScope);
        fixture.State.Resume[GoogleHealthState.LastSyncedTo] = clock.GetUtcNow().UtcDateTime.AddMinutes(-15);
        var config = fixture.Configuration();
        config.SyncBodyWeight = false;
        config.SyncSleep = true;
        var written = new List<SleepStageType>();
        fixture.Writer.Setup(writer => writer.WriteAsync(
                It.IsAny<IReadOnlyCollection<GoogleHealthReading>>(), It.IsAny<IReadOnlyCollection<Nocturne.Core.Models.SleepSession>>(),
                It.IsAny<int>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyCollection<GoogleHealthReading>, IReadOnlyCollection<Nocturne.Core.Models.SleepSession>, int, WriteOrigin, CancellationToken>(
                (_, nights, _, _, _) => written.AddRange(nights.Select(stored => stored.Stages!.Single().Stage)))
            .Returns(Task.CompletedTask);

        async Task SyncAsync(SyncRequest? request = null)
        {
            Assert.True((await fixture.Service.SyncDataAsync(request ?? new SyncRequest(), config, CancellationToken.None)).Success);
            clock.Advance(TimeSpan.FromMinutes(15));
        }

        await SyncAsync();
        Assert.Empty(written);

        night = Night("n1", end, "DEEP");
        await SyncAsync();
        await SyncAsync();
        Assert.Equal([SleepStageType.Deep], written);

        night = Night("n1", end, "REM");
        await SyncAsync();
        await SyncAsync();
        Assert.Equal([SleepStageType.Deep, SleepStageType.Rem], written);

        night = null;
        await SyncAsync(new SyncRequest { From = Utc("2026-10-21T00:00:00Z"), To = Utc("2026-10-21T08:00:00Z") });
        night = Night("n1", end, "REM");
        await SyncAsync();
        Assert.Equal([SleepStageType.Deep, SleepStageType.Rem, SleepStageType.Rem], written);
    }

    /// <summary>
    /// Heart rates, steps and weights uploaded late are read again once an hour. The sync that does it reads no day twice:
    /// its history month ends where the live read began.
    /// </summary>
    [Fact]
    public async Task The_measured_types_of_the_last_days_are_read_again_once_an_hour()
    {
        var clock = new FakeTimeProvider(Now);
        var windows = new List<(DateTimeOffset From, DateTimeOffset To)>();
        var fixture = new Fixture(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/token")
                return Json($$"""{"access_token":"access","expires_in":3600,"scope":"{{GoogleHealthClient.MetricsScope}}"}""");
            windows.Add(FilterWindow(request));
            return Json("{\"dataPoints\":[]}");
        }, clock);
        fixture.State.Resume.Remove(GoogleHealthState.LookedBackAt);
        fixture.State.Resume[GoogleHealthState.LastSyncedTo] = Now.AddMinutes(-15).UtcDateTime;
        fixture.State.Resume[GoogleHealthState.BackfillCursor] = Utc("2026-10-21T00:00:00Z");
        fixture.State.Resume[GoogleHealthState.BackfillFloor] = Utc("2026-10-01T00:00:00Z");
        var config = fixture.Configuration();
        var twoDaysBack = new DateTimeOffset(2026, 10, 19, 0, 0, 0, TimeSpan.Zero);

        await fixture.Service.SyncDataAsync(new SyncRequest(), config, CancellationToken.None);
        Assert.Equal(2, windows.Count);
        Assert.Equal(twoDaysBack, windows[0].From);
        Assert.Equal((new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero), twoDaysBack), windows[1]);

        windows.Clear();
        for (var run = 0; run < 4; run++)
        {
            clock.Advance(TimeSpan.FromMinutes(15));
            await fixture.Service.SyncDataAsync(new SyncRequest(), config, CancellationToken.None);
        }

        Assert.Equal(4, windows.Count);
        Assert.All(windows.Take(3), window => Assert.True(window.From > Now.AddMinutes(-10), $"{window} looks back"));
        Assert.Equal(twoDaysBack, windows[3].From);
    }

    /// <summary>A look back reads thousands of points that are stored already. Only the new ones are announced to open clients.</summary>
    [Fact]
    public async Task A_look_back_announces_only_the_points_since_the_last_sync()
    {
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath == "/token"
            ? Json($$"""{"access_token":"access","expires_in":3600,"scope":"{{GoogleHealthClient.MetricsScope}}"}""")
            : Json("""
                {"dataPoints":[
                    {"name":"a","heartRate":{"sampleTime":{"physicalTime":"2026-10-20T10:00:05Z"},"beatsPerMinute":"60"}},
                    {"name":"b","heartRate":{"sampleTime":{"physicalTime":"LATEST"},"beatsPerMinute":"70"}}
                ]}
                """.Replace("LATEST", Now.AddMinutes(-5).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture))),
            new FakeTimeProvider(Now));
        fixture.State.Resume.Remove(GoogleHealthState.LookedBackAt);
        fixture.State.Resume[GoogleHealthState.LastSyncedTo] = Now.AddMinutes(-15).UtcDateTime;
        fixture.State.Resume[GoogleHealthState.BackfillCursor] = Utc("2026-10-01T00:00:00Z");
        fixture.State.Resume[GoogleHealthState.BackfillFloor] = Utc("2026-10-01T00:00:00Z");
        var config = fixture.Configuration();
        config.SyncBodyWeight = false;
        config.SyncHeartRate = true;
        var written = new List<(decimal Value, WriteOrigin Origin)>();
        fixture.Writer.Setup(writer => writer.WriteAsync(
                It.IsAny<IReadOnlyCollection<GoogleHealthReading>>(), It.IsAny<IReadOnlyCollection<Nocturne.Core.Models.SleepSession>>(),
                It.IsAny<int>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyCollection<GoogleHealthReading>, IReadOnlyCollection<Nocturne.Core.Models.SleepSession>, int, WriteOrigin, CancellationToken>(
                (readings, _, _, origin, _) => written.AddRange(readings.Select(reading => (reading.Value, origin))))
            .Returns(Task.CompletedTask);

        Assert.True((await fixture.Service.SyncDataAsync(new SyncRequest(), config, CancellationToken.None)).Success);

        Assert.Equal([(60m, WriteOrigin.Backfill), (70m, WriteOrigin.Live)], written);
    }

    /// <summary>A look-back that Google does not answer is not made again by the next sync, which reads what is new.</summary>
    [Fact]
    public async Task A_look_back_that_fails_does_not_fail_the_next_sync()
    {
        var clock = new FakeTimeProvider(Now);
        var fixture = new Fixture(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/token")
                return Json($$"""{"access_token":"access","expires_in":3600,"scope":"{{GoogleHealthClient.MetricsScope}}"}""");
            return FilterWindow(request).From < Now.AddDays(-1)
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : Json("{\"dataPoints\":[]}");
        }, clock);
        fixture.State.Resume.Remove(GoogleHealthState.LookedBackAt);
        fixture.State.Resume[GoogleHealthState.LastSyncedTo] = Now.AddMinutes(-15).UtcDateTime;
        fixture.State.Resume[GoogleHealthState.BackfillCursor] = Utc("2026-10-01T00:00:00Z");
        fixture.State.Resume[GoogleHealthState.BackfillFloor] = Utc("2026-10-01T00:00:00Z");
        var config = fixture.Configuration();

        Assert.False((await fixture.Service.SyncDataAsync(new SyncRequest(), config, CancellationToken.None)).Success);
        clock.Advance(TimeSpan.FromMinutes(15));
        Assert.True((await fixture.Service.SyncDataAsync(new SyncRequest(), config, CancellationToken.None)).Success);
    }

    private static readonly TimeSpan CivilMargin = TimeSpan.FromHours(14);

    private const string NutritionPoint =
        """{"name":"users/me/dataTypes/nutrition-log/dataPoints/NAME","nutritionLog":{"interval":{"startTime":"TIME","startUtcOffset":"0s","endTime":"TIME"},"foodDisplayName":"Oatmeal","mealType":"BREAKFAST","totalCarbohydrate":{"grams":27}}}""";

    /// <summary>A managed sync at <paramref name="now"/> whose nutrition requests are recorded and answered with one log per instant of <paramref name="logs"/> inside the request's window.</summary>
    private static async Task<(SyncResult Result, List<(DateTimeOffset From, DateTimeOffset To)> Requests, Fixture Fixture)> NutritionSyncAsync(
        DateTimeOffset now, DateTimeOffset? backfillCursor, int historyDays, params DateTimeOffset[] logs)
    {
        var scopes = $"{GoogleHealthClient.MetricsScope} {GoogleHealthClient.NutritionScope}";
        var requests = new List<(DateTimeOffset From, DateTimeOffset To)>();
        var fixture = new Fixture(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/token")
                return Json($$"""{"access_token":"access","expires_in":3600,"scope":"{{scopes}}"}""");
            if (!request.RequestUri.AbsolutePath.Contains("/nutrition-log/"))
                return Json("{\"dataPoints\":[]}");
            var (from, to) = FilterWindow(request);
            requests.Add((from + CivilMargin, to - CivilMargin));
            var inWindow = logs.Where(at => from <= at && at < to)
                .Select(at => NutritionPoint.Replace("TIME", at.ToString("O")).Replace("NAME", at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
            return Json("{\"dataPoints\":[" + string.Join(',', inWindow) + "]}");
        }, new FakeTimeProvider(now));
        fixture.SetSession("refresh", scopes);
        if (backfillCursor is { } cursor)
        {
            fixture.State.Resume[GoogleHealthState.BackfillCursor] = cursor.UtcDateTime;
            fixture.State.Resume[GoogleHealthState.BackfillFloor] = cursor.UtcDateTime.AddDays(-historyDays);
        }
        var config = fixture.Configuration();
        config.SyncBodyWeight = false;
        config.SyncFood = true;
        config.SyncHydration = false;
        config.HistoryDays = historyDays;

        return (await fixture.Service.SyncDataAsync(new SyncRequest(), config, CancellationToken.None), requests, fixture);
    }

    [Fact]
    public async Task A_first_managed_sync_just_after_midnight_reads_yesterdays_late_log_once_and_counts_it_once()
    {
        var now = new DateTimeOffset(2026, 10, 21, 0, 5, 0, TimeSpan.Zero);

        var (result, requests, _) = await NutritionSyncAsync(now, null, 30, new DateTimeOffset(2026, 10, 20, 23, 55, 0, TimeSpan.Zero));

        Assert.True(result.Success);
        Assert.Equal(1, result.ItemsSynced[SyncDataType.Food]);
        var liveLogsFrom = new DateTimeOffset(2026, 10, 19, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(
            [(liveLogsFrom, now), (new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero), liveLogsFrom)],
            requests);
    }

    [Fact]
    public async Task A_log_in_the_backfill_month_before_the_live_log_window_is_still_read_and_counted_once()
    {
        var now = new DateTimeOffset(2026, 10, 21, 0, 5, 0, TimeSpan.Zero);

        var (result, _, _) = await NutritionSyncAsync(now, null, 30,
            new DateTimeOffset(2026, 10, 10, 12, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 10, 18, 23, 59, 0, TimeSpan.Zero));

        Assert.Equal(2, result.ItemsSynced[SyncDataType.Food]);
    }

    [Fact]
    public async Task A_backfill_month_ending_where_the_live_logs_start_drops_no_day_and_reads_none_twice()
    {
        var now = new DateTimeOffset(2026, 10, 21, 0, 5, 0, TimeSpan.Zero);
        var liveLogsFrom = new DateTimeOffset(2026, 10, 19, 0, 0, 0, TimeSpan.Zero);

        var (result, requests, _) = await NutritionSyncAsync(now, liveLogsFrom, 30,
            new DateTimeOffset(2026, 10, 18, 23, 55, 0, TimeSpan.Zero), liveLogsFrom, new DateTimeOffset(2026, 10, 19, 0, 5, 0, TimeSpan.Zero));

        Assert.Equal(3, result.ItemsSynced[SyncDataType.Food]);
        Assert.Equal(
            [(liveLogsFrom, now), (new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero), liveLogsFrom)],
            requests);
    }

    [Fact]
    public async Task A_backfill_month_inside_the_live_log_window_requests_no_logs()
    {
        var now = new DateTimeOffset(2026, 10, 21, 0, 5, 0, TimeSpan.Zero);

        var (result, requests, fixture) = await NutritionSyncAsync(now, new DateTimeOffset(2026, 10, 21, 0, 0, 0, TimeSpan.Zero), 2,
            new DateTimeOffset(2026, 10, 20, 12, 0, 0, TimeSpan.Zero));

        Assert.Equal(1, result.ItemsSynced[SyncDataType.Food]);
        Assert.Equal([(new DateTimeOffset(2026, 10, 19, 0, 0, 0, TimeSpan.Zero), now)], requests);
        fixture.Coordinator.Verify(value => value.ReportAsync(
            It.IsAny<Guid>(), GoogleHealthSyncPhase.Reading, "nutrition-log", 1, 1, 0), Times.Once);
        fixture.Coordinator.Verify(value => value.ReportAsync(
            It.IsAny<Guid>(), GoogleHealthSyncPhase.Reading, "nutrition-log", 1, 1, null), Times.Once);
    }

    [Fact]
    public async Task A_split_backfill_month_keeps_every_log_window_clear_of_the_live_logs()
    {
        var now = new DateTimeOffset(2026, 10, 21, 0, 5, 0, TimeSpan.Zero);
        var liveLogsFrom = new DateTimeOffset(2026, 10, 19, 0, 0, 0, TimeSpan.Zero);
        var scopes = $"{GoogleHealthClient.MetricsScope} {GoogleHealthClient.NutritionScope}";
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath == "/token"
            ? Json($$"""{"access_token":"access","expires_in":3600,"scope":"{{scopes}}"}""")
            : Json("{\"dataPoints\":[]}"), new FakeTimeProvider(now));
        fixture.SetSession("refresh", scopes);
        var windows = new List<(DateTimeOffset From, DateTimeOffset To)>();
        fixture.Writer.Setup(value => value.BeginReconciliationAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTimeOffset>(),
                It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Returns<IReadOnlyCollection<string>, DateTimeOffset, DateTimeOffset, CancellationToken>(
                (_, from, to, _) =>
                {
                    windows.Add((from, to));
                    return from < liveLogsFrom && to - from > TimeSpan.FromDays(1)
                        ? Task.FromException<Guid>(new GoogleHealthException(
                            "history_too_large", stage: "native_reconciliation_stage", dataType: "nutrition-log"))
                        : Task.FromResult(Guid.NewGuid());
                });
        var config = fixture.Configuration();
        config.SyncBodyWeight = false;
        config.SyncFood = true;
        config.SyncHydration = false;
        config.HistoryDays = 30;

        var result = await fixture.Service.SyncDataAsync(new SyncRequest(), config, CancellationToken.None);

        Assert.True(result.Success);
        var backfill = windows.Where(window => window.From < liveLogsFrom).ToList();
        Assert.Contains(backfill, window => window.To - window.From > TimeSpan.FromDays(1));
        Assert.True(backfill.Count >= 4);
        Assert.All(backfill, window => Assert.True(window.To <= liveLogsFrom, $"{window} reaches into the live logs"));
        Assert.Single(windows, window => window.From == liveLogsFrom);
    }

    [Fact]
    public async Task Successful_sync_persists_its_own_resume_watermark()
    {
        var sampleTime = Now.AddMinutes(-10);
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"rotated","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            var path when path.Contains("/weight/") => PointInWindow(
                request, sampleTime,
                """{"weight":{"sampleTime":{"physicalTime":"TIME"},"weightGrams":72500}}"""),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        }, new FakeTimeProvider(Now));
        var config = fixture.Configuration();
        config.HistoryDays = 30;

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest(), config, CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(fixture.State.Resume.ContainsKey(GoogleHealthState.LastSyncedTo));
        Assert.Equal(0, fixture.ConfigurationSaves);

        var repeated = await fixture.Service.SyncDataAsync(
            new SyncRequest(), config, CancellationToken.None);

        Assert.True(repeated.Success);
    }

    [Theory]
    [InlineData("2026-09-10T10:00:00Z")]
    [InlineData("2026-09-10T12:00:00+02:00")]
    [InlineData("2026-09-10T10:00:00")]
    [InlineData("2026-09-10T10:00:37.123Z")]
    [InlineData("2026-09-10T12:00:37.123+02:00")]
    public async Task Scheduled_sync_resumes_from_a_persisted_watermark_in_utc(string watermark)
    {
        var requestedFrom = new List<DateTimeOffset>();
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            var path when path.Contains("/weight/") => CaptureRange(request, requestedFrom.Add),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        }, new FakeTimeProvider(Now));
        fixture.StoredConfiguration = JsonSerializer.Serialize(new { importFrom = (string?)null });
        fixture.State.Resume[GoogleHealthState.LastSyncedTo] = Utc(watermark);

        var result = await fixture.Service.SyncDataAsync(fixture.Configuration(), CancellationToken.None);

        Assert.True(result.Success);
        // The seven days of history lie within the live read, so they are not asked for a second time.
        Assert.Equal([new DateTimeOffset(2026, 9, 10, 9, 55, 0, TimeSpan.Zero)], requestedFrom);
    }

    [Theory]
    [MemberData(nameof(NoLowerBound.Shapes), MemberType = typeof(NoLowerBound))]
    public async Task A_window_without_a_lower_bound_reads_from_the_earliest_supported_date(string shape)
    {
        var requestedFrom = new List<DateTimeOffset>();
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            var path when path.Contains("/weight/") => CaptureRange(request, requestedFrom.Add),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        }, new FakeTimeProvider(Now));
        fixture.StoredConfiguration = JsonSerializer.Serialize(new { importFrom = (string?)null });

        var result = await fixture.Service.SyncDataAsync(
            NoLowerBound.Request(shape, Now.UtcDateTime), fixture.Configuration(), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(new DateTimeOffset(GoogleHealthState.EarliestSupportedDate), requestedFrom.Min());
    }

    [Fact]
    public async Task After_a_purge_that_keeps_imports_out_the_next_sync_continues_from_the_kept_position()
    {
        var requestedFrom = new List<DateTimeOffset>();
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            var path when path.Contains("/weight/") => CaptureRange(request, requestedFrom.Add),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        }, new FakeTimeProvider(Now));
        var config = fixture.Configuration();
        config.ImportFrom = "2000-01-01T00:00:00.0000000+00:00";
        var lastSyncedTo = new DateTime(2026, 10, 21, 3, 55, 0, DateTimeKind.Utc);
        var cursor = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        fixture.State.Resume[GoogleHealthState.LastSyncedTo] = lastSyncedTo;
        fixture.State.Resume[GoogleHealthState.BackfillCursor] = cursor;
        fixture.State.Resume[GoogleHealthState.BackfillFloor] = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        fixture.State.Vendor[GoogleHealthState.BackfillChunkDays] = 4;

        await fixture.State.ClearAsync(
            DataSources.GoogleHealthConnector,
            ConnectorRegistrationAttribute.DeclaredOn(typeof(GoogleHealthConnectorConfiguration)).KeptOutPurgeClears);
        var result = await fixture.Service.SyncDataAsync(config, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(lastSyncedTo.AddMinutes(-5), requestedFrom[0].UtcDateTime);
        Assert.Equal(cursor.AddDays(-4), requestedFrom[1].UtcDateTime);
        Assert.Equal(2, requestedFrom.Count);
    }

    [Theory]
    [InlineData("2026-09-10T10:00:00Z")]
    [InlineData("2026-09-10T12:00:00+02:00")]
    [InlineData("2026-09-10T10:00:00")]
    public async Task Older_manual_backfill_does_not_move_the_watermark_backwards(string watermark)
    {
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            var path when path.Contains("/weight/") => Json("{\"dataPoints\":[]}"),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        });
        fixture.StoredConfiguration = JsonSerializer.Serialize(new { importFrom = (string?)null });
        fixture.State.Resume[GoogleHealthState.LastSyncedTo] = Utc(watermark);
        var result = await fixture.Service.SyncDataAsync(new SyncRequest
        {
            From = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc),
            To = new DateTime(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc)
        }, fixture.Configuration(), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(Utc(watermark), fixture.State.Resume[GoogleHealthState.LastSyncedTo]);
        Assert.Null(fixture.LastSavedConfiguration);
    }

    /// <summary>
    /// A range moves the resume point only when nothing between the point and the range is left unread, and
    /// never past now. With no point stored, the live sync starts at midnight UTC, so a range that starts
    /// later leaves the hours before it unread, and one that ends earlier does not pull the live sync back.
    /// </summary>
    [Theory]
    [InlineData("2026-10-01T04:00:00Z", "2026-10-19T04:00:00Z", "2026-10-20T04:00:00Z", "2026-10-01T04:00:00Z")]
    [InlineData("2026-10-01T04:00:00Z", "2026-10-01T04:00:00Z", "2026-10-20T04:00:00Z", "2026-10-20T04:00:00Z")]
    [InlineData("2026-10-01T04:00:00Z", "2026-09-30T04:00:00Z", "2026-10-20T04:00:00Z", "2026-10-20T04:00:00Z")]
    [InlineData("2026-10-01T04:00:00Z", "2026-10-01T04:00:01Z", "2026-10-20T04:00:00Z", "2026-10-01T04:00:00Z")]
    [InlineData("2026-10-01T04:00:00Z", "2026-09-30T04:00:00Z", "2026-10-31T04:00:00Z", "2026-10-21T04:24:59.999Z")]
    [InlineData("2026-10-31T04:00:00Z", "2026-10-20T04:00:00Z", "2026-10-21T04:00:00Z", "2026-10-21T04:00:00Z")]
    [InlineData("2026-10-31T04:00:00Z", "2015-07-01T00:00:00Z", "2015-07-02T00:00:00Z", "2026-10-31T04:00:00Z")]
    [InlineData(null, "2015-07-01T00:00:00Z", "2015-07-02T00:00:00Z", null)]
    [InlineData(null, "2026-10-21T00:00:00Z", "2026-10-31T04:00:00Z", "2026-10-21T04:24:59.999Z")]
    [InlineData(null, "2026-10-21T00:00:01Z", "2026-10-21T04:00:00Z", null)]
    public async Task A_range_moves_the_watermark_only_over_what_was_read(
        string? stored, string from, string to, string? expected)
    {
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            _ => Json("{\"dataPoints\":[]}"),
        }, new FakeTimeProvider(Now));
        if (stored is not null)
            fixture.State.Resume[GoogleHealthState.LastSyncedTo] = Utc(stored);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { From = Utc(from), To = Utc(to) }, fixture.Configuration(), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(
            expected is null ? (DateTime?)null : Utc(expected),
            fixture.State.Resume.TryGetValue(GoogleHealthState.LastSyncedTo, out var at) ? at : null);
    }

    /// <summary>A point past now, as a range that ended in the future stored it, is read as absent and replaced.</summary>
    [Theory]
    [InlineData("2026-10-31T04:00:00Z", "2026-10-21T00:00:00Z", "2026-10-21T04:24:59.999Z")]
    [InlineData("2026-10-21T04:30:30Z", "2026-10-21T00:00:00Z", "2026-10-21T04:24:59.999Z")]
    [InlineData("2026-10-21T04:27:30Z", "2026-10-21T04:22:00Z", "2026-10-21T04:27:30Z")]
    public async Task A_live_sync_ignores_a_watermark_that_is_past_now(string stored, string liveFrom, string storedAfter)
    {
        var requestedFrom = new List<DateTimeOffset>();
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            _ => CaptureRange(request, requestedFrom.Add),
        }, new FakeTimeProvider(Now));
        fixture.State.Resume[GoogleHealthState.LastSyncedTo] = Utc(stored);

        var result = await fixture.Service.SyncDataAsync(fixture.Configuration(), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(Utc(liveFrom), requestedFrom[0].UtcDateTime);
        Assert.Equal(Utc(storedAfter), fixture.State.Resume[GoogleHealthState.LastSyncedTo]);
        Assert.Equal(
            stored != storedAfter,
            fixture.Log.Entries.Any(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("is in the future")));
    }

    [Fact]
    public async Task Partial_consent_reads_the_granted_types_and_advances_their_progress()
    {
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            var path when path.Contains("/weight/") => Json("{\"dataPoints\":[]}"),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        });
        var config = fixture.Configuration();
        config.SyncSteps = true;
        config.ImportFrom = "2026-09-01T00:00:00.0000000+00:00";

        var result = await fixture.Service.SyncDataAsync(new SyncRequest(), config, CancellationToken.None);

        Assert.True(result.Success);
        Assert.StartsWith("partial_consent", result.Message);
        Assert.Equal(ConnectorSyncReason.GoogleHealthPartialConsent, result.Reason);
        Assert.Equal(["steps"], GoogleHealthFailedTypes.Read(
            fixture.State.Vendor[GoogleHealthState.FailedTypes], ConnectorSyncReason.GoogleHealthPartialConsent));
        Assert.True(fixture.State.Resume.ContainsKey(GoogleHealthState.LastSyncedTo));
        Assert.True(fixture.State.Resume.ContainsKey(GoogleHealthState.BackfillCursor));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Requested_data_types_do_not_advance_shared_progress(bool bounded)
    {
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}} {{GoogleHealthClient.ActivityScope}}"}"""),
            var path when path.Contains("/weight/") => Json("{\"dataPoints\":[]}"),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        });
        var config = fixture.Configuration();
        config.SyncSteps = true;

        var originalState = fixture.StoredConfiguration;
        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest
            {
                DataTypes = [SyncDataType.BodyWeight],
                From = bounded ? new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc) : null,
                To = bounded ? new DateTime(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc) : null,
            },
            config,
            CancellationToken.None);

        Assert.True(result.Success);
        fixture.Writer.Verify(value => value.WriteAsync(
            It.IsAny<IReadOnlyCollection<GoogleHealthReading>>(),
            It.IsAny<IReadOnlyCollection<Nocturne.Core.Models.SleepSession>>(),
            It.IsAny<int>(),
            It.IsAny<WriteOrigin>(),
            It.IsAny<CancellationToken>()), Times.Exactly(bounded ? 1 : 2));
        Assert.Equal(originalState, fixture.StoredConfiguration);
        Assert.Equal([GoogleHealthState.LookedBackAt], fixture.State.Resume.Keys);
        Assert.Empty(fixture.State.Vendor);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_live_read_is_written_live_and_a_history_month_or_explicit_range_as_a_backfill(bool bounded)
    {
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}} {{GoogleHealthClient.ActivityScope}}"}"""),
            var path when path.Contains("/weight/") => Json("{\"dataPoints\":[]}"),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        });
        var origins = new List<WriteOrigin>();
        fixture.Writer
            .Setup(value => value.WriteAsync(
                It.IsAny<IReadOnlyCollection<GoogleHealthReading>>(),
                It.IsAny<IReadOnlyCollection<Nocturne.Core.Models.SleepSession>>(),
                It.IsAny<int>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyCollection<GoogleHealthReading> _, IReadOnlyCollection<Nocturne.Core.Models.SleepSession> _, int _, WriteOrigin origin, CancellationToken _) =>
                origins.Add(origin))
            .Returns(Task.CompletedTask);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest
            {
                DataTypes = [SyncDataType.BodyWeight],
                From = bounded ? new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc) : null,
                To = bounded ? new DateTime(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc) : null,
            },
            fixture.Configuration(),
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(bounded ? [WriteOrigin.Backfill] : [WriteOrigin.Live, WriteOrigin.Backfill], origins);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_ended_repairs_use_the_requested_from_through_now(bool sinceOverload)
    {
        var now = new DateTimeOffset(2026, 10, 3, 12, 0, 0, TimeSpan.Zero);
        var from = now.AddMonths(-2);
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath == "/token"
            ? Json($$"""{"access_token":"access","expires_in":3600,"scope":"{{GoogleHealthClient.MetricsScope}}"}""")
            : Json("{\"dataPoints\":[]}"), new MidnightTimeProvider(now));
        var config = fixture.Configuration();
        var result = sinceOverload
            ? await fixture.Service.SyncDataAsync(config, default, from.UtcDateTime)
            : await fixture.Service.SyncDataAsync(new SyncRequest { From = from.UtcDateTime }, config, default);

        // The clock moves a second per read, and the scheduled entry point reads it once more than
        // the requested one before the window is resolved.
        Assert.True(result.Success);
        fixture.Writer.Verify(writer => writer.BeginReconciliationAsync(
            It.IsAny<IReadOnlyCollection<string>>(), from,
            It.Is<DateTimeOffset>(to => to >= now && to <= now.AddSeconds(2)), It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(fixture.ImportFromWasConsumed);
        Assert.False(fixture.State.Resume.ContainsKey(GoogleHealthState.BackfillCursor));
    }

    /// <summary>
    /// The worker drives the managed backfill with an open request, which the base runs as the
    /// scheduled sync: today is refreshed, then one calendar month is backfilled, and the next
    /// request steps one month further back.
    /// </summary>
    [Fact]
    public async Task An_open_request_takes_the_scheduled_backfill_step()
    {
        var requestedFrom = new List<DateTimeOffset>();
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            var path when path.Contains("/weight/") => CaptureRange(request, requestedFrom.Add),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        }, new FakeTimeProvider(Now));
        var config = fixture.Configuration();
        config.ImportFrom = "2000-01-01T00:00:00.0000000+00:00";
        config.HistoryDays = 7;

        var result = await fixture.Service.SyncDataAsync(new SyncRequest(), config, CancellationToken.None);

        Assert.True(result.Success);
        var today = Now.UtcDateTime.Date;
        Assert.Equal(today, requestedFrom[0].UtcDateTime.Date);
        var firstMonth = new DateTime(today.AddDays(-1).Year, today.AddDays(-1).Month, 1);
        Assert.Equal(firstMonth, requestedFrom[1].UtcDateTime.Date);

        var repeated = await fixture.Service.SyncDataAsync(new SyncRequest(), config, CancellationToken.None);

        Assert.True(repeated.Success);
        Assert.Equal(firstMonth.AddMonths(-1), requestedFrom[3].UtcDateTime.Date);
    }

    [Fact]
    public async Task Scheduled_sync_refreshes_today_then_backfills_one_calendar_month()
    {
        var requestedFrom = new List<DateTimeOffset>();
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            var path when path.Contains("/weight/") => CaptureRange(request, requestedFrom.Add),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        }, new FakeTimeProvider(Now));
        var config = fixture.Configuration();
        config.ImportFrom = "2000-01-01T00:00:00.0000000+00:00";
        config.HistoryDays = 7;

        var result = await fixture.Service.SyncDataAsync(config, CancellationToken.None);

        Assert.True(result.Success);
        var today = Now.UtcDateTime.Date;
        Assert.Equal(today, requestedFrom[0].UtcDateTime.Date);
        var firstMonth = new DateTime(today.AddDays(-1).Year, today.AddDays(-1).Month, 1);
        Assert.Equal(firstMonth, requestedFrom[1].UtcDateTime.Date);

        var repeated = await fixture.Service.SyncDataAsync(config, CancellationToken.None);

        Assert.True(repeated.Success);
        Assert.InRange(requestedFrom[2], Now.AddMinutes(-6), Now);
        Assert.Equal(firstMonth.AddMonths(-1), requestedFrom[3].UtcDateTime.Date);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Failed_initial_import_does_not_claim_backfill_progress(bool failHistorical, bool noHistory)
    {
        var reads = 0;
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath == "/token"
            ? Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"scope":"{{GoogleHealthClient.MetricsScope}}"}""")
            : ++reads == (failHistorical ? 2 : 1)
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : Json("""{"dataPoints":[]}"""), new FakeTimeProvider(Now));
        var config = fixture.Configuration();
        if (noHistory) config.ImportFrom = Now.UtcDateTime.Date.ToString("O");

        var result = await fixture.Service.SyncDataAsync(new SyncRequest(), config, default);

        Assert.False(result.Success);
        Assert.False(fixture.State.Resume.ContainsKey(GoogleHealthState.BackfillCursor));
        Assert.False(fixture.State.Resume.ContainsKey(GoogleHealthState.BackfillFloor));
    }

    /// <summary>
    /// A read Nocturne did not send ends the import with its reason. It is not a Google failure, so
    /// a refused historical read stores no smaller window for a retry.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_refused_read_is_sent_once_and_the_run_reports_the_refusal(int refusedRead)
    {
        const string refusal = "Nocturne did not send a request. The 'Authorization' header of the request has a character that Nocturne cannot send.";
        var reads = 0;
        var fixture = new Fixture(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/token")
                return Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"scope":"{{GoogleHealthClient.MetricsScope}}"}""");
            if (++reads == refusedRead)
                throw new OutboundRefusedException(refusal, isFinal: true);
            return Json("""{"dataPoints":[]}""");
        }, new FakeTimeProvider(Now));

        var result = await fixture.Service.SyncDataAsync(new SyncRequest(), fixture.Configuration(), default);

        Assert.Equal(refusedRead, reads);
        Assert.False(result.Success);
        Assert.Contains(refusal, result.Errors);
        Assert.False(fixture.State.Vendor.ContainsKey(GoogleHealthState.BackfillChunkDays));
    }

    [Fact]
    public async Task A_refused_historical_read_keeps_the_counts_of_the_live_window()
    {
        const string refusal = "Refusing to reach 'health.googleapis.com': the address is link-local, which no connector target should be.";
        var reads = 0;
        var fixture = new Fixture(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/token")
                return Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"scope":"{{GoogleHealthClient.MetricsScope}}"}""");
            if (++reads == 2)
                throw new OutboundRefusedException(refusal, isFinal: true);
            return Json("""{"dataPoints":[{"weight":{"sampleTime":{"physicalTime":"TIME"},"weightGrams":72500}}]}"""
                .Replace("TIME", Now.AddMinutes(-1).ToString("O")));
        }, new FakeTimeProvider(Now));

        var result = await fixture.Service.SyncDataAsync(new SyncRequest(), fixture.Configuration(), default);

        Assert.Equal(2, reads);
        Assert.False(result.Success);
        Assert.Equal(refusal, result.Message);
        Assert.Equal([refusal], result.Errors);
        Assert.Equal(1, result.ItemsSynced[SyncDataType.BodyWeight]);
    }

    /// <summary>
    /// The connection can break before the first page of the month or after one was written; both are a
    /// failure of Google's side, not of the import, and the month is tried again in shorter steps.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_connection_lost_in_a_historical_read_names_google_and_shortens_the_window(bool afterAPage)
    {
        var requests = 0;
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath == "/token"
            ? Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}""")
            : ++requests switch
            {
                1 => Json("{\"dataPoints\":[]}"),
                2 when afterAPage => Json(
                    """{"dataPoints":[{"name":"weight-1","weight":{"sampleTime":{"physicalTime":"2026-10-15T10:00:00Z"},"weightGrams":70000}}],"nextPageToken":"2"}"""),
                _ => throw new HttpRequestException(HttpRequestError.ConnectionError),
            }, new FakeTimeProvider(Now));
        var config = fixture.Configuration();
        config.HistoryDays = 7;

        var result = await fixture.Service.SyncDataAsync(config, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(ConnectorSyncReason.GoogleHealthGoogleUnavailable, result.Reason);
        Assert.Equal("google_unavailable:weight", result.Message);
        Assert.Equal(4, fixture.State.Vendor[GoogleHealthState.BackfillChunkDays].GetValue<int>());
        Assert.False(fixture.State.Resume.ContainsKey(GoogleHealthState.BackfillCursor));
        fixture.Writer.Verify(value => value.AbandonReconciliationAsync(
            It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Failed_historical_window_is_halved_for_the_next_attempt()
    {
        var weightRequests = 0;
        var retryRanges = new List<DateTimeOffset>();
        var failHistoricalWindow = true;
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            var path when path.Contains("/weight/") && failHistoricalWindow && ++weightRequests == 2 =>
                new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            var path when path.Contains("/weight/") => CaptureRange(request, retryRanges.Add),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        }, new FakeTimeProvider(Now));
        var config = fixture.Configuration();
        config.HistoryDays = 7;

        var today = Now.UtcDateTime.Date;
        var monthStart = new DateTime(today.AddDays(-1).Year, today.AddDays(-1).Month, 1);
        var windowFrom = today.AddDays(-7) > monthStart ? today.AddDays(-7) : monthStart;
        var retryDays = Math.Max(1, (int)Math.Ceiling((today - windowFrom).TotalDays / 2));

        var failed = await fixture.Service.SyncDataAsync(config, CancellationToken.None);

        Assert.False(failed.Success);
        Assert.Equal(retryDays, fixture.State.Vendor[GoogleHealthState.BackfillChunkDays].GetValue<int>());
        Assert.True(fixture.State.Resume.ContainsKey(GoogleHealthState.LastSyncedTo));
        Assert.False(fixture.State.Resume.ContainsKey(GoogleHealthState.BackfillCursor));

        failHistoricalWindow = false;
        retryRanges.Clear();
        var retried = await fixture.Service.SyncDataAsync(config, CancellationToken.None);

        Assert.True(retried.Success);
        Assert.InRange(retryRanges[0], Now.AddMinutes(-6), Now);
        Assert.Equal(today.AddDays(-retryDays), retryRanges[1].UtcDateTime.Date);
    }

    [Fact]
    public async Task A_retry_window_save_that_outlasts_thirty_seconds_is_cancelled_and_not_stored()
    {
        var weightRequests = 0;
        var clock = new FakeTimeProvider(Now);
        Fixture? fixture = null;
        var saveStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            var path when path.Contains("/weight/") && ++weightRequests == 2 => FailAndStall(),
            var path when path.Contains("/weight/") => Json("""{"dataPoints":[]}"""),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        }, clock);
        HttpResponseMessage FailAndStall()
        {
            fixture!.State.WriteHook = async token =>
            {
                fixture.State.WriteHook = null;
                saveStarted.TrySetResult(token);
                await Task.Delay(Timeout.Infinite, token);
            };
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }
        var config = fixture.Configuration();
        config.HistoryDays = 7;

        var sync = fixture.Service.SyncDataAsync(config, CancellationToken.None);
        var cleanupToken = await saveStarted.Task.WaitAsync(Eventually.DefaultPatience);
        Assert.False(cleanupToken.IsCancellationRequested);
        clock.Advance(TimeSpan.FromSeconds(30));
        var result = await sync.WaitAsync(Eventually.DefaultPatience);

        Assert.True(cleanupToken.IsCancellationRequested);
        Assert.False(result.Success);
        Assert.False(fixture.State.Vendor.ContainsKey(GoogleHealthState.BackfillChunkDays));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_store_that_cannot_keep_the_failed_types_leaves_the_sync_failing_for_its_own_reason(bool stalls)
    {
        var clock = new FakeTimeProvider(Now);
        Fixture? fixture = null;
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture = new Fixture(request => request.RequestUri!.AbsolutePath == "/token"
            ? Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}""")
            : FailAndBreakTheStore(), clock);
        HttpResponseMessage FailAndBreakTheStore()
        {
            fixture!.State.WriteHook = async token =>
            {
                writing.TrySetResult();
                if (!stalls)
                    throw new InvalidCastException("defect");
                await Task.Delay(Timeout.Infinite, token);
            };
            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        }

        var sync = fixture.Service.SyncDataAsync(fixture.Configuration(), CancellationToken.None);
        await writing.Task.WaitAsync(Eventually.DefaultPatience);
        clock.Advance(TimeSpan.FromSeconds(30));
        var result = await sync.WaitAsync(Eventually.DefaultPatience);

        Assert.False(result.Success);
        Assert.Equal(ConnectorSyncReason.GoogleHealthPermissionDenied, result.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failure_keeps_the_data_type_it_names_and_drops_the_one_before(bool namesNone)
    {
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath != "/token"
            ? new HttpResponseMessage(HttpStatusCode.Forbidden)
            : namesNone
                ? new HttpResponseMessage(HttpStatusCode.BadRequest)
                : Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}"""));
        fixture.State.Vendor[GoogleHealthState.FailedTypes] =
            GoogleHealthFailedTypes.Of(ConnectorSyncReason.GoogleHealthPermissionDenied, ["steps"])!;

        var result = await fixture.Service.SyncDataAsync(fixture.Configuration(), CancellationToken.None);

        Assert.False(result.Success);
        if (namesNone)
            Assert.False(fixture.State.Vendor.ContainsKey(GoogleHealthState.FailedTypes));
        else
            Assert.Equal(["weight"], GoogleHealthFailedTypes.Read(
                fixture.State.Vendor[GoogleHealthState.FailedTypes], result.Reason));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_retry_window_save_that_the_store_refuses_leaves_the_sync_failing_for_its_own_reason(bool defect)
    {
        var weightRequests = 0;
        Fixture? fixture = null;
        fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            var path when path.Contains("/weight/") && ++weightRequests == 2 => FailAndRefuseWrites(),
            var path when path.Contains("/weight/") => Json("""{"dataPoints":[]}"""),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        }, new FakeTimeProvider(Now));
        HttpResponseMessage FailAndRefuseWrites()
        {
            fixture!.State.WriteHook = _ => defect
                ? throw new InvalidCastException("defect")
                : throw new ConnectorStoreUnavailableException("connection refused", new InvalidOperationException());
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }
        var config = fixture.Configuration();
        config.HistoryDays = 7;

        var result = await fixture.Service.SyncDataAsync(config, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(defect ? "internal_sync" : "google_unavailable:weight", result.Errors.Single());
        Assert.False(fixture.State.Vendor.ContainsKey(GoogleHealthState.BackfillChunkDays));
    }

    [Fact]
    public async Task A_reconciliation_cleanup_that_outlasts_thirty_seconds_is_cancelled()
    {
        var clock = new FakeTimeProvider(Now);
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            var path when path.Contains("/weight/") => Json(
                """{"dataPoints":[{"name":"weight-1","weight":{"sampleTime":{"physicalTime":"2026-09-01T10:00:00Z"},"weightGrams":70000}}]}"""),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        }, clock);
        fixture.Writer
            .Setup(value => value.WriteAsync(
                It.IsAny<IReadOnlyCollection<GoogleHealthReading>>(),
                It.IsAny<IReadOnlyCollection<Nocturne.Core.Models.SleepSession>>(),
                It.IsAny<int>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database unavailable"));
        var abandonStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Writer
            .Setup(value => value.AbandonReconciliationAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid _, CancellationToken token) =>
            {
                abandonStarted.TrySetResult(token);
                await Task.Delay(Timeout.Infinite, token);
            });

        var from = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        var sync = fixture.Service.SyncDataAsync(
            new SyncRequest { From = from, To = from.AddDays(1) }, fixture.Configuration(), CancellationToken.None);
        var cleanupToken = await abandonStarted.Task.WaitAsync(Eventually.DefaultPatience);
        Assert.False(cleanupToken.IsCancellationRequested);
        clock.Advance(TimeSpan.FromSeconds(30));
        var result = await sync.WaitAsync(Eventually.DefaultPatience);

        Assert.True(cleanupToken.IsCancellationRequested);
        Assert.False(result.Success);
        Assert.Equal("internal_sync_native_write:weight", result.Message);
        Assert.Equal(ConnectorSyncReason.GoogleHealthInternalSyncNativeWrite, result.Reason);
    }

    private static Fixture FixtureWhoseWriteFails(Exception? cleanupFailure, Exception? writeFailure = null)
    {
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            var path when path.Contains("/weight/") => Json(
                """{"dataPoints":[{"name":"weight-1","weight":{"sampleTime":{"physicalTime":"2026-09-01T10:00:00Z"},"weightGrams":70000}}]}"""),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        });
        fixture.Writer
            .Setup(value => value.WriteAsync(
                It.IsAny<IReadOnlyCollection<GoogleHealthReading>>(),
                It.IsAny<IReadOnlyCollection<Nocturne.Core.Models.SleepSession>>(),
                It.IsAny<int>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(writeFailure ?? new InvalidOperationException("the write failed"));
        if (cleanupFailure is not null)
            fixture.Writer
                .Setup(value => value.AbandonReconciliationAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(cleanupFailure);
        return fixture;
    }

    private static Task<SyncResult> SyncOneDay(Fixture fixture)
    {
        var from = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        return fixture.Service.SyncDataAsync(
            new SyncRequest { From = from, To = from.AddDays(1) }, fixture.Configuration(), CancellationToken.None);
    }

    [Fact]
    public async Task A_reconciliation_cleanup_that_the_store_refuses_is_logged_and_the_sync_fails_for_its_own_reason()
    {
        var down = new ConnectorStoreUnavailableException("connection refused", new InvalidOperationException());
        var fixture = FixtureWhoseWriteFails(down);

        var result = await SyncOneDay(fixture);

        Assert.False(result.Success);
        Assert.Equal("internal_sync_native_write:weight", result.Message);
        var logged = Assert.Single(fixture.Log.Entries, entry => entry.Message.StartsWith("Could not discard", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, logged.Level);
        Assert.Same(down, logged.Exception);
    }

    private sealed class StoreProbeException(string message) : Exception(message);

    [Fact]
    public async Task A_store_failure_in_a_write_reports_the_type_of_the_failure_the_store_raised()
    {
        var down = new ConnectorStoreUnavailableException("connection refused", new StoreProbeException("save failed"));
        var fixture = FixtureWhoseWriteFails(cleanupFailure: null, writeFailure: down);

        var result = await SyncOneDay(fixture);

        Assert.False(result.Success);
        Assert.Equal("internal_sync_native_write:weight", result.Message);
        var failure = Assert.Single(fixture.Log.Entries, entry => entry.Level == LogLevel.Error);
        Assert.EndsWith("provider reason StoreProbeException", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cancellation_in_the_reconciliation_cleanup_that_its_token_did_not_raise_is_a_defect()
    {
        var fixture = FixtureWhoseWriteFails(new OperationCanceledException("not the cleanup's expiry"));

        var result = await SyncOneDay(fixture);

        Assert.False(result.Success);
        Assert.Equal("internal_sync", result.Errors.Single());
        var unexpected = Assert.Single(fixture.Log.Entries, entry => entry.Level == LogLevel.Error);
        Assert.IsType<OperationCanceledException>(unexpected.Exception);
        Assert.DoesNotContain(fixture.Log.Entries, entry => entry.Message.StartsWith("Could not discard", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_defect_in_the_reconciliation_cleanup_fails_the_sync_in_place_of_the_failure_that_sent_it_there()
    {
        var fixture = FixtureWhoseWriteFails(new NullReferenceException("a defect in the cleanup"));

        var result = await SyncOneDay(fixture);

        Assert.False(result.Success);
        Assert.Equal("internal_sync", result.Errors.Single());
        var unexpected = Assert.Single(fixture.Log.Entries, entry => entry.Level == LogLevel.Error);
        Assert.IsType<NullReferenceException>(unexpected.Exception);
        Assert.DoesNotContain(fixture.Log.Entries, entry => entry.Message.StartsWith("Could not discard", StringComparison.Ordinal));
        var original = Assert.Single(fixture.Log.Entries, entry => entry.Message.Contains("discarding reconciliation run", StringComparison.Ordinal));
        Assert.Equal("the write failed", original.Exception!.Message);
    }

    [Fact]
    public async Task Sync_writes_each_page_before_reconciling_the_completed_type()
    {
        var calls = 0;
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            var path when path.Contains("/weight/") => Json(++calls == 1
                ? """{"dataPoints":[{"name":"first","weight":{"sampleTime":{"physicalTime":"2026-09-01T10:00:00Z"},"weightGrams":70000}}],"nextPageToken":"next"}"""
                : """{"dataPoints":[{"name":"second","weight":{"sampleTime":{"physicalTime":"2026-09-01T11:00:00Z"},"weightGrams":71000}}]}"""),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        });
        var config = fixture.Configuration();
        config.HistoryDays = 30;
        var from = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { From = from, To = from.AddDays(1) }, config, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(2, result.ItemsSynced[SyncDataType.BodyWeight]);
        Assert.Equal([
            "BeginReconciliationAsync", "StageReconciliationIdsAsync", "WriteAsync",
            "StageReconciliationIdsAsync", "WriteAsync", "CompleteReconciliationAsync"
        ],
            fixture.Writer.Invocations.Select(invocation => invocation.Method.Name));
    }

    [Fact]
    public async Task Sync_does_not_reconcile_when_a_later_page_fails()
    {
        var calls = 0;
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            var path when path.Contains("/weight/") => ++calls == 1
                ? Json("""{"dataPoints":[{"name":"first","weight":{"sampleTime":{"physicalTime":"2026-09-01T10:00:00Z"},"weightGrams":70000}}],"nextPageToken":"next"}""")
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        });
        var config = fixture.Configuration();
        config.HistoryDays = 30;
        var from = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { From = from, To = from.AddDays(1) }, config, CancellationToken.None);

        Assert.False(result.Success);
        fixture.Writer.Verify(value => value.WriteAsync(
            It.Is<IReadOnlyCollection<GoogleHealthReading>>(readings => readings.Count == 1),
            It.IsAny<IReadOnlyCollection<Nocturne.Core.Models.SleepSession>>(),
            It.IsAny<int>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
        fixture.Writer.Verify(value => value.CompleteReconciliationAsync(
            It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        fixture.Writer.Verify(value => value.AbandonReconciliationAsync(
            It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Null(fixture.LastSavedConfiguration);
        Assert.Equal([GoogleHealthState.LookedBackAt], fixture.State.Resume.Keys);
    }

    [Fact]
    public async Task Native_storage_failure_keeps_stage_and_data_type_in_result()
    {
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            var path when path.Contains("/weight/") => Json(
                """{"dataPoints":[{"name":"weight-1","weight":{"sampleTime":{"physicalTime":"2026-09-01T10:00:00Z"},"weightGrams":70000}}]}"""),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        });
        fixture.Writer
            .Setup(value => value.WriteAsync(
                It.IsAny<IReadOnlyCollection<GoogleHealthReading>>(),
                It.IsAny<IReadOnlyCollection<Nocturne.Core.Models.SleepSession>>(),
                It.IsAny<int>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database unavailable"));

        var from = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { From = from, To = from.AddDays(1) },
            fixture.Configuration(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("internal_sync_native_write:weight", result.Message);
        Assert.Contains(result.Errors, value => value == result.Message);
        fixture.Writer.Verify(value => value.AbandonReconciliationAsync(
            It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Manual_backfill_consumes_the_import_start_date_once_backfill_reaches_the_floor()
    {
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            var path when path.Contains("/weight/") => Json("{\"dataPoints\":[]}"),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        });
        var config = fixture.Configuration();
        // A floor three days back is reached by the first partial calendar-month window.
        config.ImportFrom = DateTimeOffset.UtcNow.AddDays(-3).ToString("O");

        Assert.False(fixture.ImportFromWasConsumed);
        for (var attempt = 0; attempt < 5 && !fixture.ImportFromWasConsumed; attempt++)
        {
            var result = await fixture.Service.SyncDataAsync(new SyncRequest(), config, CancellationToken.None);
            Assert.True(result.Success);
        }

        Assert.True(fixture.ImportFromWasConsumed);
    }

    [Theory]
    [InlineData(0, "TTTT")]
    [InlineData(60, "FFTT")]
    public async Task Each_stored_range_is_finished_exactly_when_its_cursor_has_reached_its_floor(int historyDays, string expected)
    {
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath == "/token"
            ? Json($$"""{"access_token":"access","expires_in":3600,"scope":"{{GoogleHealthClient.MetricsScope}}"}""")
            : Json("""{"dataPoints":[]}"""), new FakeTimeProvider(Now));
        var config = fixture.Configuration();
        config.HistoryDays = historyDays;

        var finished = "";
        for (var attempt = 0; attempt < expected.Length; attempt++)
        {
            Assert.True((await fixture.Service.SyncDataAsync(config, CancellationToken.None)).Success);
            var cursor = fixture.State.Resume[GoogleHealthState.BackfillCursor];
            var floor = fixture.State.Resume[GoogleHealthState.BackfillFloor];
            Assert.Equal(cursor <= floor, GoogleHealthState.BackfillComplete(cursor, floor));
            finished += GoogleHealthState.BackfillComplete(cursor, floor) ? "T" : "F";
        }

        Assert.Equal(expected, finished);
        Assert.Equal(Now.UtcDateTime.Date.AddDays(-historyDays), fixture.State.Resume[GoogleHealthState.BackfillFloor]);
    }

    [Fact]
    public async Task A_floor_moved_below_a_finished_range_reopens_the_historical_import()
    {
        var requestedFrom = new List<DateTimeOffset>();
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            var path when path.Contains("/weight/") => CaptureRange(request, requestedFrom.Add),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        }, new FakeTimeProvider(Now));
        var finishedAt = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        var widerFloor = finishedAt.AddDays(-10);
        fixture.State.Resume[GoogleHealthState.LastSyncedTo] = Now.UtcDateTime.AddMinutes(-10);
        fixture.State.Resume[GoogleHealthState.BackfillCursor] = finishedAt;
        fixture.State.Resume[GoogleHealthState.BackfillFloor] = widerFloor;
        Assert.False(GoogleHealthState.BackfillComplete(finishedAt, widerFloor));

        var result = await fixture.Service.SyncDataAsync(fixture.Configuration(), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(2, requestedFrom.Count);
        Assert.Equal(widerFloor, requestedFrom[1].UtcDateTime);
        Assert.Equal(widerFloor, fixture.State.Resume[GoogleHealthState.BackfillCursor]);
        Assert.True(GoogleHealthState.BackfillComplete(
            fixture.State.Resume[GoogleHealthState.BackfillCursor], fixture.State.Resume[GoogleHealthState.BackfillFloor]));
    }

    [Fact]
    public async Task Heart_rate_limit_stops_pagination_before_accumulating_or_writing_more_samples()
    {
        var pagesRead = 0;
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            _ => HeartRatePage()
        });
        HttpResponseMessage HeartRatePage()
        {
            pagesRead++;
            return Json("""
                {"dataPoints":[
                    {"name":"a","heartRate":{"sampleTime":{"physicalTime":"2026-09-01T10:00:05Z"},"beatsPerMinute":"60"}},
                    {"name":"b","heartRate":{"sampleTime":{"physicalTime":"2026-09-01T10:00:45Z"},"beatsPerMinute":"70"}}
                ],"nextPageToken":"more"}
                """);
        }
        fixture.Writer.Setup(value => value.StageReconciliationIdsAsync(
                It.IsAny<Guid>(), "heart-rate", It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new GoogleHealthException("history_too_large",
                stage: "native_reconciliation_stage", dataType: "heart-rate"));
        var config = fixture.Configuration();
        config.SyncBodyWeight = false;
        config.SyncHeartRate = true;
        var from = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { From = from, To = from.AddDays(1) }, config, default);

        Assert.False(result.Success);
        Assert.Equal("history_too_large:heart-rate", result.Message);
        Assert.Equal(ConnectorSyncReason.GoogleHealthHistoryTooLarge, result.Reason);
        Assert.Equal(1, pagesRead);
        fixture.Writer.Verify(value => value.StageReconciliationIdsAsync(
            It.IsAny<Guid>(), "heart-rate",
            It.Is<IReadOnlyCollection<string>>(ids => ids.Count == 1),
            It.IsAny<CancellationToken>()), Times.Once);
        fixture.Writer.Verify(value => value.WriteAsync(
            It.IsAny<IReadOnlyCollection<GoogleHealthReading>>(),
            It.IsAny<IReadOnlyCollection<Nocturne.Core.Models.SleepSession>>(),
            It.IsAny<int>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
        fixture.Writer.Verify(value => value.CompleteReconciliationAsync(
            It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        fixture.Writer.Verify(value => value.AbandonReconciliationAsync(
            It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(fixture.State.Resume.ContainsKey(GoogleHealthState.LastSyncedTo));
    }

    [Fact]
    public async Task Live_overlap_recomputes_the_complete_first_heart_rate_minute()
    {
        var requestedFrom = new List<DateTimeOffset>();
        var fixture = new Fixture(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/token")
                return Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"scope":"{{GoogleHealthClient.MetricsScope}}"}""");
            CaptureRange(request, requestedFrom.Add).Dispose();
            var firstSample = requestedFrom[^1] <= new DateTimeOffset(2026, 9, 1, 10, 0, 5, TimeSpan.Zero)
                ? """{"name":"a","heartRate":{"sampleTime":{"physicalTime":"2026-09-01T10:00:05Z"},"beatsPerMinute":"60"}},"""
                : "";
            return Json("{\"dataPoints\":[" + firstSample + """
                {"name":"b","heartRate":{"sampleTime":{"physicalTime":"2026-09-01T10:00:45Z"},"beatsPerMinute":"70"}}]}
                """);
        });
        fixture.State.Resume[GoogleHealthState.LastSyncedTo] = Utc("2026-09-01T10:05:37.123Z");
        fixture.State.Resume[GoogleHealthState.BackfillCursor] = Utc("2026-09-01T00:00:00Z");
        fixture.State.Resume[GoogleHealthState.BackfillFloor] = Utc("2026-09-01T00:00:00Z");
        var config = fixture.Configuration();
        config.SyncBodyWeight = false;
        config.SyncHeartRate = true;

        var result = await fixture.Service.SyncDataAsync(new SyncRequest(), config, default);

        Assert.True(result.Success);
        Assert.Equal(new DateTimeOffset(2026, 9, 1, 10, 0, 0, TimeSpan.Zero), requestedFrom[0]);
        fixture.Writer.Verify(value => value.WriteAsync(
            It.Is<IReadOnlyCollection<GoogleHealthReading>>(items => items.Count == 1 && items.Single().Value == 65m),
            It.IsAny<IReadOnlyCollection<Nocturne.Core.Models.SleepSession>>(),
            It.IsAny<int>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Heart_rate_samples_are_aggregated_to_one_average_per_utc_minute()
    {
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            var path when path.Contains("/heart-rate/") => Json("""
                {"dataPoints":[
                    {"name":"a","heartRate":{"sampleTime":{"physicalTime":"2026-09-01T10:00:05Z"},"beatsPerMinute":"60"}},
                    {"name":"b","heartRate":{"sampleTime":{"physicalTime":"2026-09-01T10:00:45Z"},"beatsPerMinute":"70"}},
                    {"name":"c","heartRate":{"sampleTime":{"physicalTime":"2026-09-01T10:01:10Z"},"beatsPerMinute":"80"}}
                ]}
                """),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        });
        var config = fixture.Configuration();
        config.SyncBodyWeight = false;
        config.SyncHeartRate = true;
        var from = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        var firstMinute = new DateTimeOffset(2026, 9, 1, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var secondMinute = new DateTimeOffset(2026, 9, 1, 10, 1, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { From = from, To = from.AddDays(1) }, config, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(2, result.ItemsSynced[SyncDataType.HeartRate]);
        fixture.Writer.Verify(value => value.WriteAsync(
            It.Is<IReadOnlyCollection<GoogleHealthReading>>(items =>
                items.Count == 2 &&
                items.Any(item => item.Mills == firstMinute && item.Value == 65m) &&
                items.Any(item => item.Mills == secondMinute && item.Value == 80m)),
            It.IsAny<IReadOnlyCollection<Nocturne.Core.Models.SleepSession>>(),
            2, WriteOrigin.Backfill, It.IsAny<CancellationToken>()), Times.Once);

        // Re-importing the same day updates the same two minute buckets rather than accumulating
        // more rows, because their SyncIdentifier is derived from the minute, not the raw sample.
        var repeated = await fixture.Service.SyncDataAsync(
            new SyncRequest { From = from, To = from.AddDays(1) }, config, CancellationToken.None);

        Assert.True(repeated.Success);
        Assert.Equal(2, repeated.ItemsSynced[SyncDataType.HeartRate]);
    }

    [Fact]
    public async Task Sleep_import_preserves_overnight_stages_and_completes_repeated_runs()
    {
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{GoogleHealthClient.SleepScope}}"}"""),
            var path when path.Contains("/sleep/") => Json("""
                {"dataPoints":[{"name":"night-1","sleep":{
                  "interval":{"startTime":"2026-09-04T22:00:00Z","endTime":"2026-09-05T06:00:00Z"},
                  "stages":[
                    {"startTime":"2026-09-04T22:00:00Z","endTime":"2026-09-05T02:00:00Z","type":"DEEP"},
                    {"startTime":"2026-09-05T02:00:00Z","endTime":"2026-09-05T06:00:00Z","type":"REM"}
                  ]}}]}
                """),
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        });
        var config = fixture.Configuration();
        config.SyncBodyWeight = false;
        config.SyncSleep = true;
        config.GrantedScopes = GoogleHealthClient.SleepScope;
        fixture.SetSession("refresh", GoogleHealthClient.SleepScope);
        var from = new DateTime(2026, 9, 5, 0, 0, 0, DateTimeKind.Utc);
        var request = new SyncRequest { From = from, To = from.AddDays(1) };

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = await fixture.Service.SyncDataAsync(request, config, default);
            Assert.True(result.Success);
            Assert.Equal(1, result.ItemsSynced[SyncDataType.Sleep]);
        }

        fixture.Writer.Verify(value => value.WriteAsync(
            It.Is<IReadOnlyCollection<GoogleHealthReading>>(items => items.Count == 0),
            It.Is<IReadOnlyCollection<Nocturne.Core.Models.SleepSession>>(items =>
                items.Count == 1 && items.Single().StartTime == from.AddHours(-2) &&
                items.Single().EndTime == from.AddHours(6) && items.Single().Stages!.Count == 2),
            2, It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        fixture.Writer.Verify(value => value.StageReconciliationIdsAsync(
            It.IsAny<Guid>(), "sleep",
            It.Is<IReadOnlyCollection<string>>(identifiers => identifiers.Count == 1),
            It.IsAny<CancellationToken>()), Times.Exactly(2));
        fixture.Writer.Verify(value => value.CompleteReconciliationAsync(
            It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Waiting_sync_reloads_rotated_tokens_after_acquiring_the_gate()
    {
        string? requestedRefresh = null;
        var fixture = new Fixture(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/token")
            {
                requestedRefresh = System.Web.HttpUtility.ParseQueryString(
                    request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())["refresh_token"];
                return Json($$"""{"access_token":"access","refresh_token":"rotated-again","expires_in":3600,"scope":"{{GoogleHealthClient.MetricsScope}}"}""");
            }
            return Json("{\"dataPoints\":[]}");
        });
        var staleConfig = fixture.Configuration();
        await fixture.Gate.WaitAsync();
        var pending = fixture.Service.SyncDataAsync(new SyncRequest(), staleConfig, default);
        Assert.False(pending.IsCompleted);
        fixture.SetSession("newest-refresh", GoogleHealthClient.MetricsScope);
        fixture.Gate.Release();

        var result = await pending;

        Assert.True(result.Success);
        Assert.Equal("newest-refresh", requestedRefresh);
        Assert.Equal("rotated-again", fixture.Secrets["refreshToken"]);
    }

    [Fact]
    public async Task Sync_writes_nothing_while_another_holder_has_the_gate()
    {
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath == "/token"
            ? Json($$"""{"access_token":"access","expires_in":3600,"scope":"{{GoogleHealthClient.MetricsScope}}"}""")
            : Json("{\"dataPoints\":[]}"));
        var config = fixture.Configuration();
        var gateReleased = false;
        bool? wroteAfterRelease = null;
        fixture.Writer.Setup(value => value.BeginReconciliationAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTimeOffset>(),
                It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Callback(() => wroteAfterRelease ??= gateReleased)
            .ReturnsAsync(() => Guid.NewGuid());
        await fixture.Gate.WaitAsync();
        var pending = fixture.Service.SyncDataAsync(new SyncRequest(), config, default);
        Assert.False(pending.IsCompleted);
        gateReleased = true;
        fixture.Gate.Release();

        Assert.True((await pending).Success);
        Assert.True(wroteAfterRelease);
    }

    [Fact]
    public async Task Waiting_sync_does_not_restore_a_disconnected_session()
    {
        var fixture = new Fixture(_ => throw new InvalidOperationException("Google must not be called"));
        var config = fixture.Configuration();
        await fixture.Gate.WaitAsync();
        var pending = fixture.Service.SyncDataAsync(new SyncRequest(), config, default);
        fixture.SetSession(null, "");
        fixture.Gate.Release();

        var result = await pending;

        Assert.True(result.Success);
        Assert.False(fixture.Secrets.ContainsKey("refreshToken"));
        var skipped = await fixture.Service.SyncDataAsync(new SyncRequest(), config, default);
        Assert.True(skipped.Success);
    }

    [Fact]
    public async Task Native_reconciliation_limit_splits_windows_and_completes_backfill()
    {
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            _ => Json("""{"dataPoints":[]}""")
        });
        var windows = new List<(DateTimeOffset From, DateTimeOffset To)>();
        fixture.Writer.Setup(value => value.BeginReconciliationAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTimeOffset>(),
                It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Returns<IReadOnlyCollection<string>, DateTimeOffset, DateTimeOffset, CancellationToken>(
                (_, from, to, _) =>
                {
                    windows.Add((from, to));
                    return to - from > TimeSpan.FromDays(1)
                        ? Task.FromException<Guid>(new GoogleHealthException(
                            "history_too_large", stage: "native_reconciliation_stage", dataType: "weight"))
                        : Task.FromResult(Guid.NewGuid());
                });
        var config = fixture.Configuration();
        config.ImportFrom = DateTimeOffset.UtcNow.AddDays(-3).ToString("O");

        var result = await fixture.Service.SyncDataAsync(new SyncRequest(), config, default);

        Assert.True(result.Success);
        for (var attempt = 0; attempt < 3 && !fixture.ImportFromWasConsumed; attempt++)
            Assert.True((await fixture.Service.SyncDataAsync(new SyncRequest(), config, default)).Success);
        Assert.True(fixture.ImportFromWasConsumed);
        Assert.Contains(windows, window => window.To - window.From > TimeSpan.FromDays(1));
        Assert.True(windows.Count(window => window.To - window.From <= TimeSpan.FromDays(1)) >= 4);
    }

    [Fact]
    public async Task An_unreadable_log_stands_until_a_sync_reads_it()
    {
        const string name = "users/me/dataTypes/log/dataPoints/a";
        var volume = "-5";
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath == "/token"
            ? Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"scope":"{{GoogleHealthClient.NutritionScope}}"}""")
            : Json($$$$"""{"dataPoints":[{"name":"{{{{name}}}}","hydrationLog":{"interval":{"startTime":"2025-01-15T13:00:00Z","endTime":"2025-01-15T13:00:00Z"},"amountConsumed":{"milliliters":{{{{volume}}}} }}}]}"""));
        fixture.SetSession("refresh", GoogleHealthClient.NutritionScope);
        var config = fixture.Configuration();
        config.SyncHydration = true;
        var request = new SyncRequest
        {
            From = new DateTime(2025, 1, 15, 12, 0, 0, DateTimeKind.Utc),
            To = new DateTime(2025, 1, 16, 12, 0, 0, DateTimeKind.Utc),
            DataTypes = [SyncDataType.Hydration],
        };

        Assert.True((await fixture.Service.SyncDataAsync(request, config, default)).Success);
        Assert.Equal(
            new DateTime(2025, 1, 15, 13, 0, 0, DateTimeKind.Utc), Assert.Single(fixture.Publisher.Unread.Standing.Values).At);

        volume = "250";
        Assert.True((await fixture.Service.SyncDataAsync(request, config, default)).Success);
        Assert.Empty(fixture.Publisher.Unread.Standing);
    }

    [Fact]
    public async Task An_unreadable_log_is_counted_once_when_the_token_is_rejected_after_it_was_read()
    {
        var scopes = $"{GoogleHealthClient.MetricsScope} {GoogleHealthClient.NutritionScope}";
        var reads = 0;
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath == "/token"
            ? Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"scope":"{{scopes}}"}""")
            : ++reads == 2
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") }
                : Json("""{"dataPoints":[{"name":"users/me/dataTypes/log/dataPoints/a"}]}"""));
        fixture.SetSession("refresh", scopes);
        var config = fixture.Configuration();
        config.SyncFood = true;
        config.SyncHydration = true;

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest
            {
                From = new DateTime(2025, 1, 15, 12, 0, 0, DateTimeKind.Utc),
                To = new DateTime(2025, 1, 16, 12, 0, 0, DateTimeKind.Utc),
                DataTypes = [SyncDataType.Food, SyncDataType.Hydration],
            },
            config, default);

        Assert.True(result.Success);
        Assert.Equal(4, reads);
        Assert.Equal(2, result.ItemsUnreadable);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Explicit_range_completes_the_full_requested_history(bool hasLowerBound)
    {
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"scope":"{{GoogleHealthClient.MetricsScope}}"}"""),
            _ => Json("""{"dataPoints":[]}""")
        });
        var from = new DateTime(2025, 1, 15, 12, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2025, 5, 10, 18, 0, 0, DateTimeKind.Utc);
        var windows = new List<(DateTimeOffset From, DateTimeOffset To)>();
        fixture.Writer.Setup(value => value.BeginReconciliationAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTimeOffset>(),
                It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Returns<IReadOnlyCollection<string>, DateTimeOffset, DateTimeOffset, CancellationToken>(
                (_, start, end, _) =>
                {
                    windows.Add((start, end));
                    return Task.FromResult(Guid.NewGuid());
                });

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { From = hasLowerBound ? from : null, To = to }, fixture.Configuration(), default);

        Assert.True(result.Success);
        var window = Assert.Single(windows);
        Assert.Equal(hasLowerBound ? new DateTimeOffset(from) : new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero), window.From);
        Assert.Equal(new DateTimeOffset(to), window.To);
        Assert.False(fixture.ImportFromWasConsumed);
    }

    /// <summary>
    /// The first month a sync at <see cref="Now"/> imports is the 20 days of October before it. A failure that
    /// a shorter window can get past halves it; a refusal of the access itself does not.
    /// </summary>
    [Theory]
    [InlineData("rate limit", ConnectorSyncReason.GoogleHealthRateLimited, 10)]
    [InlineData("timeout", ConnectorSyncReason.GoogleHealthGoogleUnavailable, 10)]
    [InlineData("storage", ConnectorSyncReason.GoogleHealthInternalSyncNativeWrite, 10)]
    [InlineData("no permission", ConnectorSyncReason.GoogleHealthPermissionDenied, null)]
    public async Task A_month_that_failed_is_retried_shorter_when_that_can_help(string failure, ConnectorSyncReason reason, int? days)
    {
        var reads = 0;
        var fixture = new Fixture(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/token") return MetricsToken();
            if (++reads == 1 || failure == "storage") return Json("{\"dataPoints\":[]}");
            return failure switch
            {
                "timeout" => throw new TaskCanceledException("timed out", new TimeoutException()),
                "rate limit" => new HttpResponseMessage(HttpStatusCode.TooManyRequests),
                _ => new HttpResponseMessage(HttpStatusCode.Forbidden)
            };
        }, new FakeTimeProvider(Now));
        fixture.Writer.Setup(writer => writer.WriteAsync(
                It.IsAny<IReadOnlyCollection<GoogleHealthReading>>(),
                It.IsAny<IReadOnlyCollection<Nocturne.Core.Models.SleepSession>>(),
                It.IsAny<int>(), WriteOrigin.Backfill, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database unavailable"));
        var config = fixture.Configuration();
        config.HistoryDays = 60;

        var result = await fixture.Service.SyncDataAsync(new SyncRequest(), config, default);

        Assert.Equal((false, (ConnectorSyncReason?)reason), (result.Success, result.Reason));
        Assert.Equal(days, fixture.State.Vendor.GetValueOrDefault(GoogleHealthState.BackfillChunkDays)?.GetValue<int>());
        Assert.Equal(Now.UtcDateTime, fixture.State.Resume[GoogleHealthState.LastSyncedTo]);
        Assert.False(fixture.State.Resume.ContainsKey(GoogleHealthState.BackfillCursor));
    }

    [Fact]
    public async Task A_shorter_step_is_kept_to_the_start_of_its_month_and_history_then_goes_by_whole_months_to_the_import_start()
    {
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath == "/token"
            ? MetricsToken()
            : Json("{\"dataPoints\":[]}"), new FakeTimeProvider(Now))
        {
            StoredConfiguration = """{"importFrom":"2026-08-15T00:00:00Z","historyDays":14}"""
        };
        fixture.State.Vendor[GoogleHealthState.BackfillChunkDays] = 12;
        var history = new List<string>();
        fixture.Writer.Setup(writer => writer.BeginReconciliationAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTimeOffset>(),
                It.Is<DateTimeOffset>(to => to != Now), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyCollection<string> _, DateTimeOffset from, DateTimeOffset to, CancellationToken _) =>
                history.Add(FormattableString.Invariant($"{from:MM-dd HH:mm} to {to:MM-dd HH:mm}")))
            .ReturnsAsync(() => Guid.NewGuid());
        var config = fixture.Configuration();
        config.ImportFrom = "2026-08-15T00:00:00Z";

        var steps = new List<(bool Shorter, bool ImportFromUsedUp)>();
        for (var sync = 0; sync < 5; sync++)
        {
            Assert.True((await fixture.Service.SyncDataAsync(new SyncRequest(), config, default)).Success);
            steps.Add((fixture.State.Vendor.ContainsKey(GoogleHealthState.BackfillChunkDays), fixture.ImportFromWasConsumed));
        }

        Assert.Equal([
            "10-09 00:00 to 10-21 00:00", "10-01 00:00 to 10-09 00:00",
            "09-01 00:00 to 10-01 00:00", "08-15 00:00 to 09-01 00:00"], history);
        Assert.Equal([(true, false), (false, false), (false, false), (false, true), (false, true)], steps);
        Assert.Equal(1, fixture.ConfigurationSaves);
        using var saved = JsonDocument.Parse(fixture.StoredConfiguration);
        Assert.Equal(14, saved.RootElement.GetProperty("historyDays").GetInt32());
    }

    [Theory]
    [InlineData("2026-09-01T06:00:00Z", "2026-09-02T12:00:00Z", 2)]
    [InlineData("2026-09-01T06:00:00Z", "2026-09-04T18:00:00Z", 4)]
    public async Task A_window_too_large_to_reconcile_is_split_without_a_gap_or_a_point_counted_twice(string start, string end, int points)
    {
        var (from, to) = (Utc(start), Utc(end));
        var scopes = $"{GoogleHealthClient.MetricsScope} {GoogleHealthClient.ActivityScope}";
        var fixture = new Fixture(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/token")
                return Json($$"""{"access_token":"access","expires_in":3600,"scope":"{{scopes}}"}""");
            var window = FilterWindow(request);
            var body = request.RequestUri.AbsolutePath.Contains("/weight/")
                ? """{"weight":{"sampleTime":{"physicalTime":"TIME"},"weightGrams":70000}}"""
                : """{"steps":{"interval":{"startTime":"TIME","endTime":"2026-09-30T00:00:00Z"},"count":"5"}}""";
            var each = Enumerable.Range(0, points).Select(day => new DateTimeOffset(from.Date.AddDays(day).AddHours(day == 1 && points == 2 ? 5 : 12), TimeSpan.Zero))
                .Where(at => window.From <= at && at < window.To).Select(at => body.Replace("TIME", at.ToString("O")));
            return Json("{\"dataPoints\":[" + string.Join(',', each) + "]}");
        });
        fixture.SetSession("refresh", scopes);
        string? first = null;
        var split = new List<(DateTimeOffset From, DateTimeOffset To)>();
        fixture.Writer.Setup(writer => writer.BeginReconciliationAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTimeOffset>(),
                It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyCollection<string> types, DateTimeOffset lower, DateTimeOffset upper, CancellationToken _) =>
            {
                if (types.Single() == (first ??= types.Single())) return Task.FromResult(Guid.NewGuid());
                if (upper - lower > TimeSpan.FromDays(1))
                    throw new GoogleHealthException("history_too_large", stage: "native_reconciliation_stage", dataType: types.Single());
                split.Add((lower, upper));
                return Task.FromResult(Guid.NewGuid());
            });
        var config = fixture.Configuration();
        config.SyncSteps = true;

        var result = await fixture.Service.SyncDataAsync(new SyncRequest { From = from, To = to }, config, default);

        Assert.True(result.Success);
        Assert.Equal((new DateTimeOffset(from), new DateTimeOffset(to)), (split[0].From, split[^1].To));
        Assert.Equal(split.Skip(1).Select(window => window.From), split.SkipLast(1).Select(window => window.To));
        Assert.Equal((points, points), (result.ItemsSynced[SyncDataType.BodyWeight], result.ItemsSynced[SyncDataType.Steps]));
    }

    [Fact]
    public async Task A_heart_rate_minute_keeps_its_key_when_a_later_read_brings_more_samples_of_it()
    {
        var samples = """{"name":"a","heartRate":{"sampleTime":{"physicalTime":"2026-09-01T10:00:05Z","utcOffset":"7200s"},"beatsPerMinute":"60"}},{"name":"c","heartRate":{"sampleTime":{"physicalTime":"2026-09-01T10:01:00Z"},"beatsPerMinute":"80"}}""";
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath == "/token"
            ? MetricsToken()
            : Json("{\"dataPoints\":[" + samples + "]}"));
        var written = new List<GoogleHealthReading[]>();
        fixture.Writer.Setup(writer => writer.WriteAsync(
                It.IsAny<IReadOnlyCollection<GoogleHealthReading>>(),
                It.IsAny<IReadOnlyCollection<Nocturne.Core.Models.SleepSession>>(),
                It.IsAny<int>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyCollection<GoogleHealthReading> readings, IReadOnlyCollection<Nocturne.Core.Models.SleepSession> _, int _, WriteOrigin _, CancellationToken _) =>
                written.Add([.. readings]))
            .Returns(Task.CompletedTask);
        var staged = CaptureStagedKeys(fixture);
        var config = fixture.Configuration();
        config.SyncBodyWeight = false;
        config.SyncHeartRate = true;
        var request = new SyncRequest { From = Utc("2026-09-01T00:00:00Z"), To = Utc("2026-09-02T00:00:00Z") };

        Assert.True((await fixture.Service.SyncDataAsync(request, config, default)).Success);
        samples = """{"name":"z","heartRate":{"sampleTime":{"physicalTime":"2026-09-01T10:00:01Z","utcOffset":"7200s"},"beatsPerMinute":"73"}},""" + samples;
        Assert.True((await fixture.Service.SyncDataAsync(request, config, default)).Success);

        Assert.Equal([60m, 80m], written[0].Select(reading => reading.Value));
        Assert.Equal([67m, 80m], written[1].Select(reading => reading.Value));
        Assert.Equal([120, null], written[0].Select(reading => reading.UtcOffsetMinutes));
        Assert.All(written[1], reading => Assert.Equal("bpm", reading.Unit));
        var keys = written[0].Select(GoogleHealthClient.Key).ToArray();
        Assert.Equal(2, keys.Distinct().Count());
        Assert.Equal(keys, written[1].Select(GoogleHealthClient.Key));
        Assert.Equal([.. keys, .. keys], staged);
    }

    [Fact]
    public async Task Every_meal_Google_still_lists_is_counted_as_present_even_one_that_cannot_be_read()
    {
        var scopes = GoogleHealthClient.NutritionScope;
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath == "/token"
            ? Json($$"""{"access_token":"access","expires_in":3600,"scope":"{{scopes}}"}""")
            : Json("{\"dataPoints\":[" + NutritionPoint.Replace("TIME", "2026-09-01T10:00:00Z").Replace("NAME", "a") + "," +
                NutritionPoint.Replace("TIME", "not a time").Replace("NAME", "b") + "]}"));
        fixture.SetSession("refresh", scopes);
        var staged = CaptureStagedKeys(fixture);
        var config = fixture.Configuration();
        config.SyncBodyWeight = false;
        config.SyncFood = true;

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { From = Utc("2026-09-01T00:00:00Z"), To = Utc("2026-09-02T00:00:00Z") }, config, default);

        Assert.True(result.Success);
        Assert.Equal((1, 1), (result.ItemsSynced[SyncDataType.Food], result.ItemsUnreadable));
        Assert.Equal(
            new[] { "a", "b" }.Select(name => GoogleHealthClient.NutritionKey(
                new GoogleHealthNutritionLog { OriginalId = "users/me/dataTypes/nutrition-log/dataPoints/" + name })),
            staged);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_rejected_access_token_is_replaced_once_and_a_second_rejection_ends_the_session(int rejections)
    {
        var tokens = 0;
        var used = new List<string?>();
        var fixture = new Fixture(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/token")
                return Json($$"""{"access_token":"access-{{++tokens}}","expires_in":3600,"scope":"{{GoogleHealthClient.MetricsScope}}"}""");
            used.Add(request.Headers.Authorization?.Parameter);
            return used.Count <= rejections ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : Json("{\"dataPoints\":[]}");
        });

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { From = Utc("2026-09-01T00:00:00Z"), To = Utc("2026-09-02T00:00:00Z") }, fixture.Configuration(), default);

        Assert.Equal(["access-1", "access-2"], used);
        Assert.Equal(rejections == 1, result.Success);
        Assert.Equal(rejections == 1 ? null : ConnectorSyncReason.GoogleHealthReconnectRequired, result.Reason);
        Assert.Equal(rejections == 1, fixture.Secrets.ContainsKey("refreshToken"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Nothing_is_read_before_the_person_starts_the_import_or_without_access_to_any_chosen_type(bool previewOnly)
    {
        var scope = previewOnly ? GoogleHealthClient.MetricsScope : GoogleHealthClient.SleepScope;
        var fixture = new Fixture(request => request.RequestUri!.AbsolutePath == "/token"
            ? Json($$"""{"access_token":"access","expires_in":3600,"scope":"{{scope}}"}""")
            : throw new InvalidOperationException($"Unexpected request: {request.RequestUri}"));
        var config = fixture.Configuration();
        config.PreviewOnly = previewOnly;

        var result = await fixture.Service.SyncDataAsync(new SyncRequest(), config, default);

        Assert.Equal((previewOnly, previewOnly ? null : (ConnectorSyncReason?)ConnectorSyncReason.GoogleHealthPermissionDenied),
            (result.Success, result.Reason));
        Assert.Empty(fixture.Writer.Invocations);
        Assert.Equal([GoogleHealthState.LookedBackAt], fixture.State.Resume.Keys);
    }

    [Fact]
    public async Task A_sign_in_that_cannot_reach_Google_is_reported_as_unavailable_and_keeps_the_session()
    {
        var fixture = new Fixture(_ => throw new HttpRequestException("unreachable"));

        var result = await fixture.Service.SyncDataAsync(new SyncRequest(), fixture.Configuration(), default);

        Assert.Equal((false, (ConnectorSyncReason?)ConnectorSyncReason.GoogleHealthGoogleUnavailable), (result.Success, result.Reason));
        Assert.Equal("refresh", fixture.Secrets["refreshToken"]);
    }

    private static HttpResponseMessage MetricsToken() =>
        Json($$"""{"access_token":"access","expires_in":3600,"scope":"{{GoogleHealthClient.MetricsScope}}"}""");

    /// <summary>The keys each reconciliation run of the fixture counts as present, in the order they are staged.</summary>
    private static List<string> CaptureStagedKeys(Fixture fixture)
    {
        var staged = new List<string>();
        fixture.Writer.Setup(writer => writer.StageReconciliationIdsAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .Callback((Guid _, string _, IReadOnlyCollection<string> keys, CancellationToken _) => staged.AddRange(keys))
            .Returns(Task.CompletedTask);
        return staged;
    }

    private sealed class Fixture
    {
        private readonly Guid tenantId = Guid.NewGuid();
        private GoogleHealthConnectorConfiguration? currentConfiguration;
        private Dictionary<string, string> secrets = new(StringComparer.OrdinalIgnoreCase)
        {
            ["refreshToken"] = "refresh",
            ["grantedScopes"] = GoogleHealthClient.MetricsScope,
            ["accountKey"] = "account"
        };

        /// <remarks>The last days were just read again, so a sync reads the measured types from its live position.</remarks>
        public Fixture(Func<HttpRequestMessage, HttpResponseMessage> responder, TimeProvider? timeProvider = null)
        {
            State.Resume[GoogleHealthState.LookedBackAt] = ((timeProvider as FakeTimeProvider) ?? TimeProvider.System).GetUtcNow().UtcDateTime;
            var tenant = SettableTenantAccessor.Resolved(tenantId);
            var configurations = new Mock<IConnectorConfigurationService>();
            configurations.Setup(value => value.GetSecretsAsync(
                    "GoogleHealth", It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new Dictionary<string, string>(secrets, StringComparer.OrdinalIgnoreCase));
            configurations.Setup(value => value.SaveSecretsAsync(
                    "GoogleHealth", It.IsAny<Dictionary<string, string>>(), null,
                    It.IsAny<Nocturne.Core.Contracts.Connectors.ConnectorSecretSaver?>(), It.IsAny<CancellationToken>()))
                .Callback<string, Dictionary<string, string>, string?, Nocturne.Core.Contracts.Connectors.ConnectorSecretSaver?, CancellationToken>((_, values, _, _, _) =>
                    secrets = new Dictionary<string, string>(values, StringComparer.OrdinalIgnoreCase))
                .ReturnsAsync(new Nocturne.Core.Contracts.Connectors.ConnectorSecretsSaveResult());
            configurations.Setup(value => value.SaveRuntimeSecretsAsync(
                    "GoogleHealth", It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
                .Callback<string, IReadOnlyDictionary<string, string>, Dictionary<string, string>, CancellationToken>((_, _, values, _) =>
                    secrets = new Dictionary<string, string>(values, StringComparer.OrdinalIgnoreCase))
                .ReturnsAsync(true);
            configurations.Setup(value => value.GetConfigurationAsync(
                    "GoogleHealth", It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new ConnectorConfigurationResponse
                {
                    ConnectorName = "GoogleHealth",
                    Configuration = JsonDocument.Parse(StoredConfiguration.Contains("importFrom") ? StoredConfiguration : "{\"importFrom\":\"2000-01-01T00:00:00Z\"}")
                });
            configurations.Setup(value => value.SaveConfigurationAsync(
                    "GoogleHealth", It.IsAny<JsonDocument>(), null, It.IsAny<IReadOnlyCollection<UnreadableAddress>?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<CancellationToken>()))
                .Callback<string, JsonDocument, string?, IReadOnlyCollection<UnreadableAddress>?, IReadOnlyCollection<string>?, CancellationToken>((_, document, _, _, _, _) =>
                {
                    ConfigurationSaves++;
                    ImportFromWasConsumed = document.RootElement.GetProperty("importFrom").ValueKind == JsonValueKind.Null;
                    LastSavedConfiguration = document.RootElement.GetRawText();
                    StoredConfiguration = LastSavedConfiguration;
                })
                .ReturnsAsync(() => new StoredConnectorConfiguration(new ConnectorConfigurationResponse(), [], false));
            var coordinator = Coordinator;
            coordinator.Setup(value => value.WatchReadsAsync(tenantId, It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid _, CancellationToken ct) => new TestReadLease(ct));
            coordinator.Setup(value => value.AcquireAsync(tenantId, It.IsAny<CancellationToken>(), null))
                .Returns(async (Guid _, CancellationToken ct, TimeSpan? _) =>
                {
                    await Gate.WaitAsync(ct);
                    return new TestLease(Gate);
                });
            Writer = new Mock<IGoogleHealthReadingWriter>();
            Writer.Setup(value => value.WriteAsync(
                    It.IsAny<IReadOnlyCollection<GoogleHealthReading>>(),
                    It.IsAny<IReadOnlyCollection<Nocturne.Core.Models.SleepSession>>(),
                    It.IsAny<int>(),
                    It.IsAny<WriteOrigin>(),
                    It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            Writer.Setup(value => value.BeginReconciliationAsync(
                    It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<DateTimeOffset>(),
                    It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Guid.NewGuid());
            var handler = new StubHandler(responder);
            var loader = new Mock<IConnectorConfigurationLoader<GoogleHealthConnectorConfiguration>>();
            loader.Setup(value => value.LoadForTenantAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            {
                var loaded = JsonSerializer.Deserialize<GoogleHealthConnectorConfiguration>(
                    JsonSerializer.Serialize(currentConfiguration!))!;
                loaded.RefreshToken = secrets.GetValueOrDefault("refreshToken");
                loaded.GrantedScopes = secrets.GetValueOrDefault("grantedScopes");
                loaded.Enabled = !string.IsNullOrWhiteSpace(loaded.RefreshToken);
                loaded.HoldStoredSecrets(secrets);
                return loaded;
            });
            var oauth = new GoogleHealthAuthTokenProvider(
                new HttpClient(handler, false),
                new ConnectorTokenCache(TimeProvider.System),
                new ConnectorServerResolver<GoogleHealthConnectorConfiguration>(null, null, null),
                tenant,
                TestPlatform.Options(),
                NullLogger<GoogleHealthAuthTokenProvider>.Instance,
                Mock.Of<IRetryDelayStrategy>(), timeProvider: TimeProvider.System);
            Service = new GoogleHealthConnectorService(
                new HttpClient(),
                new ConnectorServerResolver<GoogleHealthConnectorConfiguration>(null, null, null),
                new GoogleHealthClient(new HttpClient(handler, false), timeProvider: TimeProvider.System),
                new GoogleHealthSessionStore(configurations.Object, oauth,
                    Mock.Of<IGoogleHealthGrantHolders>(), tenant, TestPlatform.Options(),
                    NullLogger<GoogleHealthSessionStore>.Instance, TimeProvider.System),
                Writer.Object,
                coordinator.Object,
                configurations.Object,
                tenant,
                loader.Object,
                Log,
                Mock.Of<IRetryDelayStrategy>(),
                publisher: Publisher = new StoringConnectorPublisher(State),
                timeProvider: timeProvider ?? TimeProvider.System);
        }

        public GoogleHealthConnectorService Service { get; }
        public StoringConnectorPublisher Publisher { get; }
        public ListLogger<GoogleHealthConnectorService> Log { get; } = new();
        public HookedStateStore State { get; } = new();
        public SemaphoreSlim Gate { get; } = new(1);
        public Mock<IGoogleHealthSyncCoordinator> Coordinator { get; } = new();
        public Mock<IGoogleHealthReadingWriter> Writer { get; }
        public IReadOnlyDictionary<string, string> Secrets => secrets;
        public int ConfigurationSaves { get; private set; }
        public bool ImportFromWasConsumed { get; private set; }
        public string? LastSavedConfiguration { get; private set; }
        public string StoredConfiguration { get; set; } = "{\"importFrom\":\"2000-01-01T00:00:00.0000000+00:00\"}";

        public void SetSession(string? refreshToken, string scopes)
        {
            if (refreshToken is null) secrets.Remove("refreshToken");
            else secrets["refreshToken"] = refreshToken;
            secrets["grantedScopes"] = scopes;
        }

        public GoogleHealthConnectorConfiguration Configuration() => currentConfiguration = new()
        {
            SessionClientId = TestPlatform.ClientId,
            RefreshToken = secrets["refreshToken"],
            GrantedScopes = secrets["grantedScopes"],
            SyncSteps = false,
            SyncHeartRate = false,
            SyncBodyWeight = true,
            SyncSleep = false,
            BatchSize = 2
        };
    }

    private static DateTime Utc(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).UtcDateTime;

    /// <summary>The connector's state slots, with a hook that can hold each write.</summary>
    private sealed class HookedStateStore : IConnectorStateStore
    {
        private readonly InMemoryConnectorStateStore inner = new();

        public Dictionary<string, DateTime> Resume => inner.Resume;
        public Dictionary<string, JsonNode> Vendor => inner.Vendor;
        public Func<CancellationToken, Task>? WriteHook { get; set; }

        public Task<IReadOnlyDictionary<string, DateTime>> ResumeAsync(string source, CancellationToken cancellationToken = default) =>
            inner.ResumeAsync(source, cancellationToken);

        public Task<JsonNode?> VendorAsync(string source, string key, CancellationToken cancellationToken = default) =>
            inner.VendorAsync(source, key, cancellationToken);

        public async Task SetResumeAsync(string source, IReadOnlyDictionary<string, DateTime?> changes, CancellationToken cancellationToken = default)
        {
            if (WriteHook is { } hook) await hook(cancellationToken);
            await inner.SetResumeAsync(source, changes, cancellationToken);
        }

        public async Task SetVendorAsync(string source, string key, JsonNode? value, CancellationToken cancellationToken = default)
        {
            if (WriteHook is { } hook) await hook(cancellationToken);
            await inner.SetVendorAsync(source, key, value, cancellationToken);
        }

        public async Task ClearAsync(string source, ConnectorStateSlots slots, CancellationToken cancellationToken = default)
        {
            if (WriteHook is { } hook) await hook(cancellationToken);
            await inner.ClearAsync(source, slots, cancellationToken);
        }
    }

    private sealed class TestLease(SemaphoreSlim gate) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() { gate.Release(); return ValueTask.CompletedTask; }
    }

    private sealed class TestReadLease(CancellationToken token) : IGoogleHealthReadLease
    {
        public CancellationToken Token => token;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(text, Encoding.UTF8, "application/json")
    };

    /// <summary>
    /// Answers with <paramref name="point"/> (its <c>TIME</c> dated <paramref name="at"/>) only to a request whose
    /// filter window holds <paramref name="at"/>.
    /// </summary>
    private static HttpResponseMessage PointInWindow(HttpRequestMessage request, DateTimeOffset at, string point)
    {
        var (from, to) = FilterWindow(request);
        return Json(from <= at && at < to
            ? "{\"dataPoints\":[" + point.Replace("TIME", at.ToString("O")) + "]}"
            : "{\"dataPoints\":[]}");
    }

    private static (DateTimeOffset From, DateTimeOffset To) FilterWindow(HttpRequestMessage request)
    {
        var filter = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["filter"]!.Split('"');
        return (ParseFilterTime(filter[1]), ParseFilterTime(filter[3]));
    }

    private static DateTimeOffset ParseFilterTime(string time) =>
        DateTimeOffset.Parse(time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static HttpResponseMessage CaptureRange(
        HttpRequestMessage request,
        Action<DateTimeOffset> capture)
    {
        capture(FilterWindow(request).From);
        return Json("{\"dataPoints\":[]}");
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(responder(request));
    }
}
