using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Audit;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A person signs in and moves a record a connector stored; the connector then reads the record again, in a sync and
/// in a re-import, with another time and another offset.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class ConnectorKeepsPersonEditsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Source = DataSources.GlookoConnector;
    private const int SourceOffset = -300;

    private static readonly DateTime Stored = new(2026, 11, 3, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Edited = Stored.AddMinutes(20);
    private static readonly DateTime Corrected = Stored.AddHours(-5);

    private Task PublishAsync(Func<IConnectorPublisher, Task<bool>> publish) => PublishAsync((_, publisher) => publish(publisher));

    private async Task PublishAsync(Func<IServiceProvider, IConnectorPublisher, Task<bool>> publish)
    {
        await using var scope = TenantJobScope.Open(
            Fixture.Services,
            new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
            "test:keeps-person-edits");
        (await publish(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<IConnectorPublisher>())).Should().BeTrue();
    }

    private async Task<(Guid Id, DateTime At, int? Offset, double Value)> RowAsync(string table, string column, string legacyId)
    {
        await using var connection = await OpenPostgresAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT id, \"timestamp\", utc_offset, {column}::double precision FROM {table} " +
            "WHERE tenant_id = @tenant AND legacy_id = @legacy AND deleted_at IS NULL";
        command.Parameters.AddWithValue("tenant", Fixture.TenantId);
        command.Parameters.AddWithValue("legacy", legacyId);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue($"{table} holds {legacyId}");
        return (reader.GetGuid(0), reader.GetDateTime(1), reader.IsDBNull(2) ? null : reader.GetInt32(2), reader.GetDouble(3));
    }

    private async Task<HttpClient> SignedInAsync()
    {
        var token = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId);
        var handler = new HttpClientHandler();
        handler.CookieContainer.Add(Fixture.CookieOrigin, new Cookie(".Nocturne.AccessToken", token));
        return Fixture.CreateHttpClient(handler);
    }

    private sealed record Kind(
        string Table,
        string Column,
        string Route,
        Func<string, DateTime, int, double, V4RecordBase> Make,
        Func<double, JsonObject> Body,
        Func<IConnectorPublisher, V4RecordBase, Task<bool>> Publish,
        Func<IConnectorPublisher, V4RecordBase, Task<bool>>? Redate,
        bool SyncUpdates = true);

    private static readonly Dictionary<string, Kind> Kinds = new()
    {
        ["bolus"] = new(
            "boluses", "insulin", "/api/v4/insulin/boluses",
            (id, at, offset, value) => new Bolus { LegacyId = id, SyncIdentifier = id, DataSource = Source, Timestamp = at, UtcOffset = offset, Insulin = value },
            value => new JsonObject { ["insulin"] = value },
            (p, r) => p.Treatments.PublishBolusesAsync([(Bolus)r], Source, WriteOrigin.Live),
            (p, r) => p.Treatments.RedateBolusesAsync([(Bolus)r], Source)),
        ["carbs"] = new(
            "carb_intakes", "carbs", "/api/v4/nutrition/carbs",
            (id, at, offset, value) => new CarbIntake { LegacyId = id, SyncIdentifier = id, DataSource = Source, Timestamp = at, UtcOffset = offset, Carbs = value },
            value => new JsonObject { ["carbs"] = value },
            (p, r) => p.Treatments.PublishCarbIntakesAsync([(CarbIntake)r], Source, WriteOrigin.Live),
            (p, r) => p.Treatments.RedateCarbIntakesAsync([(CarbIntake)r], Source)),
        ["finger stick"] = new(
            "bg_checks", "glucose", "/api/v4/observations/bg-checks",
            (id, at, offset, value) => new BGCheck { LegacyId = id, SyncIdentifier = id, DataSource = Source, Timestamp = at, UtcOffset = offset, Glucose = value },
            value => new JsonObject { ["glucose"] = value, ["units"] = "MgDl", ["glucoseType"] = "Finger" },
            (p, r) => p.Treatments.PublishBGChecksAsync([(BGCheck)r], Source, WriteOrigin.Live),
            (p, r) => p.Treatments.RedateBGChecksAsync([(BGCheck)r], Source)),
        ["device event"] = new(
            "device_events", "notes", "/api/v4/observations/device-events",
            (id, at, offset, value) => new DeviceEvent
            {
                LegacyId = id,
                SyncIdentifier = id,
                DataSource = Source,
                Timestamp = at,
                UtcOffset = offset,
                EventType = DeviceEventType.SiteChange,
                Notes = $"{value}",
            },
            value => new JsonObject { ["eventType"] = "SiteChange", ["notes"] = $"{value}" },
            (p, r) => p.Device.PublishDeviceEventsAsync([(DeviceEvent)r], Source, WriteOrigin.Live),
            (p, r) => p.Device.RedateDeviceEventsAsync([(DeviceEvent)r], Source)),
        ["note"] = new(
            "notes", "text", "/api/v4/observations/notes",
            (id, at, offset, value) => new Note { LegacyId = id, SyncIdentifier = id, DataSource = Source, Timestamp = at, UtcOffset = offset, Text = $"{value}" },
            value => new JsonObject { ["text"] = $"{value}" },
            (p, r) => p.Metadata.PublishNotesAsync([(Note)r], Source, WriteOrigin.Live),
            Redate: null),
        ["CGM reading"] = new(
            "sensor_glucose", "mgdl", "/api/v4/glucose/sensor",
            (id, at, offset, value) => new SensorGlucose { LegacyId = id, SyncIdentifier = id, DataSource = Source, Timestamp = at, UtcOffset = offset, Mgdl = value },
            value => new JsonObject { ["mgdl"] = value },
            (p, r) => p.Glucose.PublishSensorGlucoseAsync([(SensorGlucose)r], Source, WriteOrigin.Live),
            Redate: null),
        ["basal injection"] = new(
            "basal_injections", "units", "/api/v4/insulin/basal-injections",
            (id, at, offset, value) => new BasalInjection { LegacyId = id, SyncIdentifier = id, DataSource = Source, Timestamp = at, UtcOffset = offset, Units = value },
            value => new JsonObject { ["units"] = value },
            (p, r) => p.Treatments.PublishBasalInjectionsAsync([(BasalInjection)r], Source, WriteOrigin.Live),
            (p, r) => p.Treatments.RedateBasalInjectionsAsync([(BasalInjection)r], Source)),
        ["bolus calculation"] = new(
            "bolus_calculations", "carb_input", "/api/v4/insulin/calculations",
            (id, at, offset, value) => new BolusCalculation { LegacyId = id, DataSource = Source, Timestamp = at, UtcOffset = offset, CarbInput = value },
            value => new JsonObject { ["carbInput"] = value },
            (p, r) => p.Treatments.PublishBolusCalculationsAsync([(BolusCalculation)r], Source, WriteOrigin.Live),
            (p, r) => p.Treatments.RedateBolusCalculationsAsync([(BolusCalculation)r], Source),
            SyncUpdates: false),
        ["meter reading"] = new(
            "meter_glucose", "mgdl", "/api/v4/glucose/meter",
            (id, at, offset, value) => new MeterGlucose { LegacyId = id, DataSource = Source, Timestamp = at, UtcOffset = offset, Mgdl = value },
            value => new JsonObject { ["mgdl"] = value },
            (p, r) => PublishEntryAsync(p, r, "mbg", entry => entry.Mbg = ((MeterGlucose)r).Mgdl),
            Redate: null),
        ["calibration"] = new(
            "calibrations", "slope", "/api/v4/glucose/calibrations",
            (id, at, offset, value) => new Calibration { LegacyId = id, DataSource = Source, Timestamp = at, UtcOffset = offset, Slope = value },
            value => new JsonObject { ["slope"] = value },
            (p, r) => PublishEntryAsync(p, r, "cal", entry => entry.Slope = ((Calibration)r).Slope),
            Redate: null),
    };

    private static Task<bool> PublishEntryAsync(IConnectorPublisher publisher, V4RecordBase record, string type, Action<Entry> fill)
    {
        var entry = new Entry { Id = record.LegacyId, Type = type, Mills = record.Timestamp.ToMills(), UtcOffset = record.UtcOffset, DataSource = Source };
        fill(entry);
        return publisher.Glucose.PublishEntriesAsync([entry], Source, WriteOrigin.Live);
    }

    public static TheoryData<string, bool> Cases()
    {
        var data = new TheoryData<string, bool>();
        foreach (var (name, kind) in Kinds)
        {
            if (kind.Redate is not null)
                data.Add(name, true);
            if (kind.SyncUpdates)
                data.Add(name, false);
        }

        return data;
    }

    private async Task<(DateTime At, int? Offset, double Value)> EditAndReadAgainAsync(Kind kind, bool signedIn, bool reimport)
    {
        var legacyId = $"edited-{Guid.NewGuid():N}";
        await PublishAsync(p => kind.Publish(p, kind.Make(legacyId, Stored, 0, 40)));
        var stored = await RowAsync(kind.Table, kind.Column, legacyId);

        var body = kind.Body(40);
        body["timestamp"] = Edited;
        body["utcOffset"] = 60;
        using var client = signedIn ? await SignedInAsync() : CreateAuthenticatedClient();
        var response = await client.PutAsJsonAsync($"{kind.Route}/{stored.Id}", body);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadAsStringAsync()).Should().NotContainEquivalentOf("editedFields");
        (await RowAsync(kind.Table, kind.Column, legacyId)).At.Should().Be(Edited);

        var again = kind.Make(legacyId, Corrected, SourceOffset, 50);
        await PublishAsync(p => reimport ? kind.Redate!(p, again) : kind.Publish(p, again));

        var row = await RowAsync(kind.Table, kind.Column, legacyId);
        row.Id.Should().Be(stored.Id);
        return (row.At, row.Offset, row.Value);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task A_time_a_signed_in_person_set_stays_and_the_rest_follows_the_source(string kind, bool reimport)
    {
        var row = await EditAndReadAgainAsync(Kinds[kind], signedIn: true, reimport);

        row.Should().Be((Edited, SourceOffset, reimport ? 40 : 50));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task A_time_an_uploader_set_with_its_api_secret_follows_the_source(string kind, bool reimport)
    {
        var row = await EditAndReadAgainAsync(Kinds[kind], signedIn: false, reimport);

        row.Should().Be((Corrected, SourceOffset, reimport ? 40 : 50));
    }

    /// <summary>
    /// A form holds the record as it was when it was opened. Sent back with another time, its old value must neither
    /// replace the correction nor count as one the person gave.
    /// </summary>
    [Theory]
    [InlineData("bolus")]
    [InlineData("carbs")]
    [InlineData("finger stick")]
    [InlineData("device event")]
    [InlineData("note")]
    [InlineData("basal injection")]
    public async Task A_form_opened_before_the_source_corrected_a_record_changes_only_what_the_person_changed(string name)
    {
        var kind = Kinds[name];
        var legacyId = $"stale-{Guid.NewGuid():N}";
        await PublishAsync(p => kind.Publish(p, kind.Make(legacyId, Stored, 0, 40)));
        var opened = await RowAsync(kind.Table, kind.Column, legacyId);
        await PublishAsync(p => kind.Publish(p, kind.Make(legacyId, Stored, 0, 50)));

        var form = kind.Body(40);
        form["timestamp"] = Edited;
        form["utcOffset"] = 0;
        form["unchanged"] = new JsonArray([.. kind.Body(40).Select(field => (JsonNode)field.Key), "utcOffset", "dataSource"]);
        using var client = await SignedInAsync();
        using var response = await client.PutAsJsonAsync($"{kind.Route}/{opened.Id}", form);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await RowAsync(kind.Table, kind.Column, legacyId)).Should().Be((opened.Id, Edited, 0, 50));

        await PublishAsync(p => kind.Publish(p, kind.Make(legacyId, Stored, 0, 60)));
        (await RowAsync(kind.Table, kind.Column, legacyId)).Should().Be((opened.Id, Edited, 0, 60));
    }

    /// <summary>The next sync has to ask the source for what it dated between the record and the time a person gave it.</summary>
    [Theory]
    [InlineData("note", SyncDataType.Notes)]
    [InlineData("basal injection", SyncDataType.BasalInjections)]
    [InlineData("bolus calculation", SyncDataType.BolusCalculations)]
    public Task A_record_a_person_moved_ahead_does_not_move_the_resume_point(string name, SyncDataType type) =>
        ResumesFromTheEarlierRecordAsync(
            name,
            p => p.Treatments.GetLatestTreatmentTimestampAsync(type, Source, Stored.AddDays(1)),
            p => p.Treatments.GetLatestTreatmentTimestampAsync(Source, Stored.AddDays(1)));

    [Fact]
    public Task A_meter_reading_a_person_moved_ahead_does_not_move_the_resume_point_of_the_readings() =>
        ResumesFromTheEarlierRecordAsync(
            "meter reading", p => p.Glucose.GetLatestEntryTimestampAsync(Source, Stored.AddDays(1)));

    private async Task ResumesFromTheEarlierRecordAsync(string name, params Func<IConnectorPublisher, Task<DateTime?>>[] resumePoints)
    {
        var kind = Kinds[name];
        string earlier = $"resume-{Guid.NewGuid():N}", moved = $"resume-{Guid.NewGuid():N}";
        await PublishAsync(p => kind.Publish(p, kind.Make(earlier, Stored.AddHours(-1), 0, 40)));
        await PublishAsync(p => kind.Publish(p, kind.Make(moved, Stored, 0, 40)));
        var row = await RowAsync(kind.Table, kind.Column, moved);
        var body = kind.Body(40);
        body["timestamp"] = Stored.AddHours(3);
        using var client = await SignedInAsync();
        (await client.PutAsJsonAsync($"{kind.Route}/{row.Id}", body)).EnsureSuccessStatusCode();

        await PublishAsync(async p =>
        {
            foreach (var resumePoint in resumePoints)
                (await resumePoint(p)).Should().Be(Stored.AddHours(-1));
            return true;
        });
    }

    /// <summary>A sync by hand runs in the request of the person who asks for it, and its writes are the connector's all the same.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task An_exercise_a_person_corrected_keeps_what_they_changed_and_follows_the_source_in_the_rest(bool activity, bool byHand)
    {
        var id = MongoObjectId.NewObjectId();
        Task SyncAsync(DateTime at, int minutes, string type) => PublishAsync((services, publisher) =>
        {
            if (byHand)
                ActAsTheOwner(services);

            return activity
                ? publisher.Metadata.PublishActivityAsync(
                    [new Activity { Id = id, Type = type, Mills = new DateTimeOffset(at).ToUnixTimeMilliseconds(), Duration = minutes }],
                    Source, WriteOrigin.Live)
                : publisher.Metadata.PublishStateSpansAsync(
                    [
                        new StateSpan
                        {
                            Category = StateSpanCategory.Exercise, State = type, StartTimestamp = at, EndTimestamp = at.AddMinutes(minutes),
                            OriginalId = id,
                        },
                    ],
                    Source, WriteOrigin.Live);
        });
        await SyncAsync(Stored, 60, "Cycling");
        using var client = await SignedInAsync();
        (await client.PutAsJsonAsync(
            $"/api/v4/state-spans/{id}", new JsonObject { ["endMills"] = new DateTimeOffset(Stored.AddMinutes(25)).ToUnixTimeMilliseconds() }))
            .EnsureSuccessStatusCode();

        for (var i = 0; i < 2; i++)
            await SyncAsync(Corrected, 90, "Running");

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var row = await db.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == id);
        (row.StartTimestamp, row.EndTimestamp, row.State).Should().Be((Corrected, Corrected.AddMinutes(25), "Running"));
        row.EditedFields.Should().Equal("EndTimestamp");
    }

    [Theory]
    [InlineData("/api/v1/activity", "Exercise", false)]
    [InlineData("/api/v1/activity", "Exercise", true)]
    [InlineData("/api/v1/activity", "Illness", false)]
    [InlineData("/api/v1/activity", "Travel", true)]
    [InlineData("/api/v4/activity/{0}", "Exercise", false)]
    [InlineData("/api/v4/activity/{0}", "Exercise", true)]
    [InlineData("/api/v4/activity/{0}", "Illness", true)]
    [InlineData("/api/v4/activity/{0}", "Travel", false)]
    public async Task An_edit_of_an_ended_activity_without_a_duration_leaves_its_length(string route, string type, bool signedIn)
    {
        var id = MongoObjectId.NewObjectId();
        await PublishAsync(p => p.Metadata.PublishActivityAsync(
            [new Activity { Id = id, Type = type, Mills = Stored.ToMills(), Duration = 45 }], Source, WriteOrigin.Live));
        using var client = signedIn ? await SignedInAsync() : CreateAuthenticatedClient();

        var response = await client.PutAsJsonAsync(string.Format(route, id), new JsonObject
        {
            ["_id"] = id,
            ["type"] = type,
            ["mills"] = Stored.ToMills(),
            ["created_at"] = "2026-11-03T12:00:00.000Z",
            ["notes"] = "edited",
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadFromJsonAsync<JsonObject>())!["duration"]!.GetValue<double>().Should().Be(45);
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var row = await db.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == id);
        (row.StartTimestamp, row.EndTimestamp).Should().Be((Stored, Stored.AddMinutes(45)));
        row.MetadataJson.Should().Contain("edited");
        row.EditedFields.Should().BeEquivalentTo(signedIn ? ["Metadata/notes"] : null);
    }

    /// <summary>The actor of the request in which a person starts a sync.</summary>
    private void ActAsTheOwner(IServiceProvider services)
    {
        var actor = (AuditContext)services.GetRequiredService<IAuditContext>();
        (actor.IsSystem, actor.SubjectId, actor.AuthType) = (false, Fixture.OwnerSubjectId, nameof(AuthType.SessionCookie));
    }

    private sealed record HealthKind(
        string Table,
        string TimeColumn,
        string ValueColumn,
        string Route,
        Func<DateTime, JsonObject> Body,
        Func<IConnectorPublisher, string, DateTime, int, Task<bool>> Publish);

    private static readonly Dictionary<string, HealthKind> HealthKinds = new()
    {
        ["body weight"] = new(
            "body_weights", "to_timestamp(mills / 1000.0)", "weight_kg", "/api/v4/body-weight",
            at => new JsonObject { ["mills"] = at.ToMills(), ["weightKg"] = 40 },
            (p, id, at, value) => p.Metadata.PublishBodyWeightsAsync(
                [new BodyWeight { Mills = at.ToMills(), WeightKg = value, DataSource = Source, SyncIdentifier = id }], Source, WriteOrigin.Live)),
        ["heart rate"] = new(
            "heart_rates", "\"timestamp\"", "bpm", "/api/v4/heartrate",
            at => new JsonObject { ["timestamp"] = at, ["bpm"] = 40 },
            (p, id, at, value) => p.Metadata.PublishHeartRatesAsync(
                [new HeartRate { Timestamp = at, Bpm = value, DataSource = Source, SyncIdentifier = id }], Source, WriteOrigin.Live)),
        ["step count"] = new(
            "step_counts", "\"timestamp\"", "metric", "/api/v4/stepcount",
            at => new JsonObject { ["timestamp"] = at, ["metric"] = 40 },
            (p, id, at, value) => p.Metadata.PublishStepCountsAsync(
                [new StepCount { Timestamp = at, Metric = value, DataSource = Source, SyncIdentifier = id }], Source, WriteOrigin.Live)),
        ["night"] = new(
            "sleep_sessions", "start_time", "sleep_score", "/api/v4/sleep/sessions",
            at => new JsonObject
            {
                ["startTime"] = at,
                ["endTime"] = at.AddHours(8),
                ["type"] = "Overnight",
                ["detectionMethod"] = "Auto",
                ["sleepScore"] = 40,
            },
            (p, id, at, value) => p.Metadata.PublishSleepSessionsAsync(
                [
                    new SleepSession
                    {
                        StartTime = at, EndTime = at.AddHours(8), SleepScore = (short)value, Source = SleepSource.Fitbit, OriginalId = id,
                    },
                ],
                Source)),
    };

    public static TheoryData<string, bool, bool> HealthCases()
    {
        var data = new TheoryData<string, bool, bool>();
        foreach (var name in HealthKinds.Keys)
            foreach (var signedIn in new[] { true, false })
                foreach (var byHand in new[] { true, false })
                    data.Add(name, signedIn, byHand);
        return data;
    }

    private async Task<(Guid Id, DateTime At, double Value)> HealthRowAsync(HealthKind kind, string id)
    {
        await using var connection = await OpenPostgresAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT id, {kind.TimeColumn}, {kind.ValueColumn}::double precision FROM {kind.Table} "
            + $"WHERE tenant_id = @tenant AND {(kind.Table == "sleep_sessions" ? "original_id" : "sync_identifier")} = @id AND deleted_at IS NULL";
        command.Parameters.AddWithValue("tenant", Fixture.TenantId);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue($"{kind.Table} holds {id}");
        return (reader.GetGuid(0), reader.GetDateTime(1), reader.GetDouble(2));
    }

    /// <summary>The time a signed-in person set stays, and one that an uploader set with its API secret does not.</summary>
    [Theory]
    [MemberData(nameof(HealthCases))]
    public async Task A_health_reading_keeps_the_time_a_person_set_and_follows_the_source_in_the_rest(string name, bool signedIn, bool byHand)
    {
        var kind = HealthKinds[name];
        var id = $"edited-{Guid.NewGuid():N}";
        Task SyncAsync(DateTime at, int value) => PublishAsync((services, publisher) =>
        {
            if (byHand)
                ActAsTheOwner(services);
            return kind.Publish(publisher, id, at, value);
        });
        await SyncAsync(Stored, 40);
        var stored = await HealthRowAsync(kind, id);
        using var client = signedIn ? await SignedInAsync() : CreateAuthenticatedClient();
        var response = await client.PutAsJsonAsync($"{kind.Route}/{stored.Id}", kind.Body(Edited));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadAsStringAsync()).Should().NotContainEquivalentOf("editedFields");

        for (var i = 0; i < 2; i++)
            await SyncAsync(Corrected, 50);

        (await HealthRowAsync(kind, id)).Should().Be((stored.Id, signedIn ? Edited : Corrected, 50));
    }

    [Theory]
    [InlineData("/api/v1/activity", true, false)]
    [InlineData("/api/v1/activity", true, true)]
    [InlineData("/api/v1/activity", false, false)]
    [InlineData("/api/v1/activity", false, true)]
    [InlineData("/api/v4/activity/{0}", true, false)]
    [InlineData("/api/v4/activity/{0}", true, true)]
    [InlineData("/api/v4/activity/{0}", false, false)]
    [InlineData("/api/v4/activity/{0}", false, true)]
    public async Task An_edit_of_a_night_as_an_activity_leaves_its_stages_score_and_length(
        string route, bool saysTheLength, bool signedIn)
    {
        var id = $"night-{Guid.NewGuid():N}";
        await PublishAsync(p => p.Metadata.PublishSleepSessionsAsync(
            [
                new SleepSession
                {
                    StartTime = Stored, EndTime = Stored.AddHours(6), DurationMs = 21_600_000, TotalSleepMs = 20_000_000, SleepScore = 81,
                    Source = SleepSource.Oura, OriginalId = id,
                    Stages = [new() { StartTime = Stored, EndTime = Stored.AddHours(1), Stage = SleepStageType.Deep }],
                },
            ],
            Source));
        async Task<SleepSessionEntity> NightAsync()
        {
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            return await db.SleepSessions.AsNoTracking().Include(s => s.Stages).SingleAsync(s => s.OriginalId == id);
        }
        var night = await NightAsync();
        using var client = signedIn ? await SignedInAsync() : CreateAuthenticatedClient();

        var response = await client.PutAsJsonAsync(string.Format(route, night.Id), new JsonObject
        {
            ["_id"] = night.Id.ToString(),
            ["type"] = "sleep",
            ["mills"] = new DateTimeOffset(Stored).ToUnixTimeMilliseconds(),
            ["created_at"] = "2026-11-03T12:00:00.000Z",
            ["duration"] = saysTheLength ? 360 : null,
            ["notes"] = "slept badly",
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var after = await NightAsync();
        after.MetadataJson.Should().Contain("slept badly");
        (after.Id, after.SleepScore, after.TotalSleepMs, after.EndTime, after.DurationMs)
            .Should().Be((night.Id, night.SleepScore, night.TotalSleepMs, night.EndTime, night.DurationMs));
        (await response.Content.ReadFromJsonAsync<JsonObject>())!["duration"]!.GetValue<double>().Should().Be(360);
        after.EditedFields.Should().BeEquivalentTo(signedIn ? ["Metadata/notes"] : null);
        after.Stages.Should().ContainSingle().Which.Stage.Should().Be(nameof(SleepStageType.Deep));
    }

    [Fact]
    public async Task A_night_uploaded_again_under_its_id_without_a_duration_keeps_its_length()
    {
        var id = MongoObjectId.NewObjectId();
        using var app = CreateAuthenticatedClient();
        JsonObject Night(double? duration, string notes) => new()
        {
            ["_id"] = id,
            ["type"] = "sleep",
            ["created_at"] = "2026-11-03T12:00:00.000Z",
            ["duration"] = duration,
            ["notes"] = notes,
        };
        (await app.PostAsJsonAsync("/api/v1/activity", new JsonArray(Night(390, "first")))).EnsureSuccessStatusCode();

        (await app.PostAsJsonAsync("/api/v1/activity", new JsonArray(Night(null, "second")))).EnsureSuccessStatusCode();

        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var night = await db.SleepSessions.AsNoTracking().SingleAsync(s => s.OriginalId == id);
        night.MetadataJson.Should().Contain("second");
        (night.EndTime - night.StartTime).Should().Be(TimeSpan.FromMinutes(390));
    }

    private static Treatment Meal(string id, DateTime at, double insulin, double carbs) => new()
    {
        Id = id,
        EventType = "Meal Bolus",
        Mills = new DateTimeOffset(at).ToUnixTimeMilliseconds(),
        Insulin = insulin,
        Carbs = carbs,
        DataSource = DataSources.NightscoutConnector,
    };

    [Fact]
    public async Task A_meal_the_Nightscout_connector_pulled_keeps_the_carbs_a_person_changed_when_its_document_changes()
    {
        var id = MongoObjectId.NewObjectId();
        await PublishAsync(p => p.Treatments.PublishTreatmentsAsync(
            [Meal(id, Stored, 4, 40)], DataSources.NightscoutConnector, WriteOrigin.Backfill));
        var carbs = await RowAsync("carb_intakes", "carbs", id);
        using var client = await SignedInAsync();
        (await client.PutAsJsonAsync($"/api/v4/nutrition/carbs/{carbs.Id}", new JsonObject { ["timestamp"] = Stored, ["carbs"] = 30 }))
            .EnsureSuccessStatusCode();

        await PublishAsync(p => p.Treatments.PublishTreatmentsAsync(
            [Meal(id, Corrected, 5, 50)], DataSources.NightscoutConnector, WriteOrigin.Backfill));

        var after = await RowAsync("carb_intakes", "carbs", id);
        (after.Id, after.At, after.Value).Should().Be((carbs.Id, Corrected, 30));
        var bolus = await RowAsync("boluses", "insulin", id);
        (bolus.At, bolus.Value).Should().Be((Corrected, 5));
    }
}
