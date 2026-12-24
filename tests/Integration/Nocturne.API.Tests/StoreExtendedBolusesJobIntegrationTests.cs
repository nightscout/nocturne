using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;
using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The <c>store-extended-boluses</c> job gives a Combo Bolus stored before its extended part was the part it would be
/// stored with now, leaves one a person edited, and tells the owner once.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class StoreExtendedBolusesJobIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string JobName = RequestStoredExtendedBoluses.JobName;

    private static readonly DateTime At = DateTime.UtcNow.Date.AddDays(-3).AddHours(10);

    /// <summary>What the shared fixture keeps between tests: the connector's row, and who was told.</summary>
    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync("DELETE FROM connector_configurations; DELETE FROM owner_notices;");
    }

    private TenantContext Main => new(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false);

    [Theory]
    [InlineData(0d, 1.5, 0d, 90d, 1d, 0d)]
    [InlineData(1.2, 2d, 60d, 60d, 0.8, 0d)]
    [InlineData(1d, 2d, 50d, 120d, 0.5, 40d)]
    public async Task It_stores_the_part_a_new_upload_is_stored_with(
        double atOnce, double entered, double splitNow, double minutes, double relative, double carbs)
    {
        var id = NewId();
        await StoreOldAsync(id, atOnce, entered, splitNow, minutes, relative, carbs);
        var servedAs = (await ReadAsync("/api/v1/treatments?count=10")).Should().ContainSingle().Subject["_id"]!.GetValue<string>();

        await RunJobAsync();
        await RunJobAsync();

        var part = (await TempBasalsAsync(id)).Should().ContainSingle().Subject;
        part.Rate.Should().BeApproximately(relative, 1e-9);
        part.Minutes.Should().BeApproximately(minutes, 1e-9);
        (await InsulinAsync(id)).Should().Equal(atOnce > 0 ? [(atOnce, (double?)null)] : []);
        (await CarbsAsync(id)).Should().Equal(carbs > 0 ? [carbs] : []);

        var served = (await ReadAsync("/api/v1/treatments?count=10")).Should().ContainSingle().Subject;
        served["_id"]!.GetValue<string>().Should().Be(servedAs, "a client holds it under that id");
        served["eventType"]!.GetValue<string>().Should().Be("Combo Bolus");
        served["enteredinsulin"]!.GetValue<double>().Should().Be(entered);
        served["splitNow"]!.GetValue<double>().Should().Be(splitNow);
        served["relative"]!.GetValue<double>().Should().Be(relative);
        served["duration"]!.GetValue<double>().Should().Be(minutes);
        await SettleHistoryAsync();
        var history = JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v3/treatments/history/0"))!["result"]!.AsArray();
        history.Where(t => t!["_id"]!.GetValue<string>() == servedAs).Should().ContainSingle()
            .Which!["isValid"]?.GetValue<bool>().Should().NotBe(false, "the client is not told that its record was deleted");
    }

    [Fact]
    public async Task The_carbs_of_a_meal_with_nothing_given_at_once_stay_and_hold_the_part()
    {
        var id = NewId();
        await StoreOldAsync(id, 0, 2, 0, 120, 1, carbs: 40);

        await RunJobAsync();

        var served = (await ReadAsync("/api/v1/treatments?count=10")).Should().ContainSingle().Subject;
        served["carbs"]!.GetValue<double>().Should().Be(40);
        served["relative"]!.GetValue<double>().Should().Be(1);
        served["duration"]!.GetValue<double>().Should().Be(120);
        (await InsulinAsync(id)).Should().BeEmpty();
        (await TempBasalsAsync(id)).Should().ContainSingle();
    }

    [Fact]
    public async Task The_part_that_replaces_a_bolus_keeps_what_was_sent_of_it()
    {
        var id = NewId();
        await StoreOldAsync(id, 0, 1.5, 0, 90, 1);
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync("UPDATE boluses SET write_back_sent_fingerprint = 'sent', written_live = true WHERE legacy_id = @id", ("id", id));

        await RunJobAsync();

        (await conn.QueryAsync(
            "SELECT write_back_sent_fingerprint, written_live FROM temp_basals WHERE legacy_id = @id AND deleted_at IS NULL",
            r => (r.GetString(0), r.GetBoolean(1)), ("id", id))).Should().Equal(("sent", true));
    }

    [Fact]
    public async Task A_bolus_a_person_edited_stays_as_it_is()
    {
        var (audited, longer, larger) = (NewId(), NewId(), NewId());
        var row = await StoreOldAsync(audited, 1.2, 2, 60, 60, 0.8);
        await StoreOldAsync(longer, 1.2, 2, 60, 60, 0.8, at: At.AddHours(1), nowMinutes: 45);
        await StoreOldAsync(larger, 2, 2, 60, 60, 0.8, at: At.AddHours(2));
        await EditAsync(row, r => r.Timestamp = At.AddMinutes(5));

        await RunJobAsync();

        (await TempBasalsAsync(audited, longer, larger)).Should().BeEmpty();
        (await InsulinAsync(audited, longer, larger)).Should().BeEquivalentTo(
            [(1.2, (double?)60d), (1.2, 45d), (2d, 60d)]);
        (await NoticesAsync()).Should().BeEmpty("nothing was added");
    }

    [Theory]
    [InlineData(null, false, true)]
    [InlineData("before", false, true)]
    [InlineData(null, true, false)]
    [InlineData("before", true, false)]
    public async Task A_connector_that_reads_an_old_one_again_stores_the_part_unless_a_person_edited_the_bolus(
        string? fingerprint, bool edited, bool stores)
    {
        var id = NewId();
        await StoreOldAsync(id, 1.2, 2, 60, 60, 0.8);
        await using (var conn = await OpenPostgresAsync())
        {
            foreach (var table in new[] { "boluses", "carb_intakes" })
                await conn.ExecuteAsync(
                    $"UPDATE {table} SET data_source = @source, upstream_fingerprint = @fingerprint WHERE legacy_id = @id",
                    ("source", DataSources.NightscoutConnector), ("fingerprint", (object?)fingerprint ?? DBNull.Value), ("id", id));
            if (edited)
                await conn.ExecuteAsync("UPDATE boluses SET edited_fields = 'Insulin', insulin = 2 WHERE legacy_id = @id", ("id", id));
        }

        await PublishAsync(At, id);

        (await TempBasalsAsync(id)).Should().HaveCount(stores ? 1 : 0);
        (await InsulinAsync(id)).Should().Equal(stores ? (1.2, null) : (2, 60d));
    }

    [Theory]
    [InlineData("audited")]
    [InlineData("deleted")]
    [InlineData("sent")]
    public async Task A_connector_leaves_the_part_out_of_one_a_person_changed_before_the_row_said_so(string how)
    {
        var id = NewId();
        var row = await StoreOldAsync(id, 1.2, 2, 60, 60, 0.8, carbs: 40);
        await using var conn = await OpenPostgresAsync();
        if (how != "sent")
            await conn.ExecuteAsync("UPDATE boluses SET data_source = @s, upstream_fingerprint = 'x' WHERE legacy_id = @id; UPDATE carb_intakes SET data_source = @s, upstream_fingerprint = 'x' WHERE legacy_id = @id",
                ("s", DataSources.NightscoutConnector), ("id", id));
        else
            await conn.ExecuteAsync("UPDATE boluses SET write_back_sent_fingerprint = 'before', written_live = true WHERE legacy_id = @id", ("id", id));
        if (how == "deleted")
            await conn.ExecuteAsync("UPDATE boluses SET deleted_at = now(), deleted_by_user = true WHERE legacy_id = @id", ("id", id));
        else
            await EditAsync(row, r => r.Insulin = 2);

        await PublishAsync(At, id);

        (await TempBasalsAsync(id)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_connector_stores_the_part_of_carbs_stored_alone()
    {
        var id = NewId();
        var row = await StoreOldAsync(id, 0, 2, 60, 60, 0.8, carbs: 40);
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync("DELETE FROM boluses WHERE id = @id; UPDATE carb_intakes SET data_source = @s WHERE legacy_id = @legacy",
            ("id", row.Id), ("s", DataSources.NightscoutConnector), ("legacy", id));

        await PublishAsync(At, id);

        (await TempBasalsAsync(id)).Should().ContainSingle();
    }

    [Fact]
    public async Task The_owner_is_told_once_of_all_that_were_added_after_the_connector_read_its_own_again()
    {
        await StoreOldAsync(NewId(), 1.2, 2, 60, 60, 0.8);
        await StoreOldAsync(NewId(), 1.2, 2, 60, 60, 0.8, at: At.AddDays(1));
        await WithConfigurationsAsync(c => c.SaveConfigurationAsync("nightscout", """{"enabled":true}""", null, null, default));
        var since = DateTimeOffset.UtcNow.AddMinutes(-1);

        var waiting = (await RunJobAsync(since)).Should().BeOfType<JobOutcome.Resumed>().Subject;

        waiting.Cursor.Should().Be(new JobCursor(At: since));
        (await NoticesAsync()).Should().BeEmpty("the connector has not read its Combo Boluses again");

        await PublishAsync(At.AddDays(-2));
        await WithConfigurationsAsync(c => c.SetResumeStateAsync(
            "nightscout", new Dictionary<string, DateTime?> { [ConnectorResumeStateKeys.ComboBolusHistory] = DateTime.UtcNow }, default));
        (await RunJobAsync(since)).Should().Be(JobOutcome.Done);
        (await RunJobAsync(since)).Should().Be(JobOutcome.Done);

        var notice = (await NoticesAsync()).Should().ContainSingle().Subject;
        notice["extendedBolusCount"]!.GetValue<int>().Should().Be(3);
        notice["firstMills"]!.GetValue<long>().Should().Be(new DateTimeOffset(At.AddDays(-2)).ToUnixTimeMilliseconds());
        notice["lastMills"]!.GetValue<long>().Should().Be(new DateTimeOffset(At.AddDays(1)).ToUnixTimeMilliseconds());
    }

    [Theory]
    [InlineData(true, 3)]
    [InlineData(false, 0)]
    public async Task A_connector_that_is_off_or_never_reads_does_not_hold_the_notice(bool enabled, int daysAgo)
    {
        await StoreOldAsync(NewId(), 1.2, 2, 60, 60, 0.8, at: At.AddDays(-5));
        await WithConfigurationsAsync(c => c.SaveConfigurationAsync(
            "nightscout", enabled ? """{"enabled":true}""" : """{"enabled":false}""", null, null, default));

        (await RunJobAsync(DateTimeOffset.UtcNow.AddDays(-daysAgo).AddSeconds(-5))).Should().Be(JobOutcome.Done);

        (await NoticesAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task The_migration_makes_each_tenants_row_due_from_the_time_it_ran()
    {
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync(RequestStoredExtendedBoluses.RequestSql);

        var (cursor, due) = (await conn.QueryAsync(
            "SELECT cursor::text, next_due_at <= now() FROM job_ledger WHERE job = @job AND tenant_id = @tenant",
            r => (r.GetString(0), r.GetBoolean(1)), ("job", JobName), ("tenant", Fixture.TenantId))).Should().ContainSingle().Subject;

        due.Should().BeTrue();
        JsonSerializer.Deserialize<JobCursor>(cursor, JsonSerializerOptions.Web)!.At
            .Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));
    }

    private Task EditAsync(V4Models.Bolus row, Action<V4Models.Bolus> edit) => WithTenantScopeAsync(async services =>
    {
        var audit = (AuditContext)services.GetRequiredService<IAuditContext>();
        (audit.IsSystem, audit.SubjectId, audit.AuthType) = (false, Guid.CreateVersion7(), nameof(AuthType.SessionCookie));
        edit(row);
        return await services.GetRequiredService<IBolusRepository>().UpdateAsync(row.Id, row, WriteOrigin.Live);
    });

    /// <summary>A connector's Combo Bolus that is published now, as its read of the history publishes one.</summary>
    private Task PublishAsync(DateTime at, string? id = null) => WithTenantScopeAsync(async services =>
    {
        var document = JsonSerializer.Deserialize<Treatment>($$"""
            {"_id":"{{id ?? NewId()}}","eventType":"Combo Bolus","created_at":"{{at:yyyy-MM-ddTHH:mm:ss.fffZ}}","insulin":1.2,"splitNow":60,
             "splitExt":40,"enteredinsulin":2,"relative":0.8,"duration":60}
            """)!;
        document.DataSource = DataSources.NightscoutConnector;
        return await services.GetRequiredService<IConnectorPublisher>().Treatments
            .PublishRecentTreatmentsAsync([document], document.DataSource, WriteOrigin.Backfill);
    });

    /// <summary>The rows a Combo Bolus was stored as before its extended part was: its split and length kept on the bolus.</summary>
    private Task<V4Models.Bolus> StoreOldAsync(
        string id, double atOnce, double entered, double splitNow, double minutes, double relative, double carbs = 0,
        DateTime? at = null, double? nowMinutes = null) => WithTenantScopeAsync(async services =>
    {
        var group = Guid.CreateVersion7();
        var bolus = await services.GetRequiredService<IBolusRepository>().CreateAsync(new V4Models.Bolus
        {
            LegacyId = id,
            Timestamp = at ?? At,
            Insulin = atOnce,
            Duration = nowMinutes ?? minutes,
            CorrelationId = group,
            AdditionalProperties = new Dictionary<string, object?>
            {
                ["eventType"] = "Combo Bolus",
                ["duration"] = minutes,
                ["enteredinsulin"] = entered,
                ["splitNow"] = splitNow,
                ["splitExt"] = 100 - splitNow,
                ["relative"] = relative,
            },
        }, WriteOrigin.Live);
        await services.GetRequiredService<ICarbIntakeRepository>().CreateAsync(new V4Models.CarbIntake
        {
            LegacyId = id,
            Timestamp = at ?? At,
            Carbs = carbs,
            CorrelationId = group,
            AdditionalProperties = new Dictionary<string, object?> { ["eventType"] = "Combo Bolus" },
        }, WriteOrigin.Live);
        return bolus;
    });

    private async Task<JobOutcome> RunJobAsync(DateTimeOffset? since = null)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, Main, JobScheduler.AuditEndpointOf(JobName));
        var job = scope.ServiceProvider.GetServices<IScheduledJob>().Single(j => j.Name == JobName);
        return await job.RunAsync(
            new JobRun(Main, since is null ? null : new JobCursor(At: since), 0, scope.ServiceProvider, DateTimeOffset.UtcNow), default);
    }

    private Task<T> WithConfigurationsAsync<T>(Func<IConnectorConfigurationRepository, Task<T>> use) =>
        WithTenantScopeAsync(services => use(services.GetRequiredService<IConnectorConfigurationRepository>()));

    private static string NewId() => Guid.NewGuid().ToString("N")[..24];

    private async Task<List<JsonObject>> ReadAsync(string path) =>
        [.. (await AuthenticatedClient.GetFromJsonAsync<JsonArray>(path))!.Select(row => row!.AsObject())];

    private Task<List<(double Rate, double Minutes)>> TempBasalsAsync(params string[] ids) => QueryAsync("""
        SELECT extended_bolus_rate, extract(epoch FROM end_timestamp - start_timestamp)::float8 / 60
        FROM temp_basals WHERE legacy_id = ANY (@ids) AND deleted_at IS NULL
        """, r => (r.GetDouble(0), r.GetDouble(1)), ids);

    private Task<List<(double Insulin, double? Duration)>> InsulinAsync(params string[] ids) => QueryAsync(
        "SELECT insulin, duration FROM boluses WHERE legacy_id = ANY (@ids) AND deleted_at IS NULL",
        r => (r.GetDouble(0), r.IsDBNull(1) ? (double?)null : r.GetDouble(1)), ids);

    private Task<List<double>> CarbsAsync(params string[] ids) => QueryAsync(
        "SELECT carbs FROM carb_intakes WHERE legacy_id = ANY (@ids) AND deleted_at IS NULL", r => r.GetDouble(0), ids);

    private async Task<List<JsonObject>> NoticesAsync()
    {
        var type = "data.extended_boluses_added";
        return [.. (await QueryAsync("SELECT metadata_json::text FROM in_app_notifications WHERE type = ANY (@ids)", r => r.GetString(0), [type]))
            .Select(metadata => JsonNode.Parse(metadata)!.AsObject())];
    }

    private async Task<List<T>> QueryAsync<T>(string sql, Func<Npgsql.NpgsqlDataReader, T> read, string[] ids)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(sql, read, ("ids", ids));
    }
}
