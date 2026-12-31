using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The <c>repair-doubled-meals</c> job deletes the copy of a meal that a writer limited to 24 hours stored a second
/// time, and nothing that is not proven to be one.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class RepairDoubledMealsJobIntegrationTests : ApiIntegrationTestBase
{
    private const string JobName = "repair-doubled-meals";

    public RepairDoubledMealsJobIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private readonly DateTime _at =
        DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddDays(-3).ToUnixTimeMilliseconds()).UtcDateTime;

    private TenantContext Main => new(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false);

    [Fact]
    public async Task A_meal_a_limited_writer_sent_again_with_another_note_is_deleted_with_its_bolus_and_stays_deleted()
    {
        await SendAsync(AuthenticatedClient, Meal(null, notes: "as eaten"));
        await StoredAtTheMealAsync();
        var (first, dose) = ((await LiveCarbsAsync()).Single(), (await LiveBolusesAsync()).Single());
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader");
        var copy = NewId();
        await SendAsync(clamped, Meal(copy, notes: "edited"));
        (await LiveCarbsAsync()).Should().HaveCount(2, "the limited writer sends the meal under an id of its own");

        await RunJobAsync();

        (await LiveCarbsAsync()).Should().Equal(first);
        (await LiveBolusesAsync()).Should().Equal(dose);
        (await TombstonesAsync("carb_intakes")).Should().Equal(true);
        (await TombstonesAsync("boluses")).Should().Equal(true);
        await SendAsync(clamped, Meal(copy, notes: "edited"));
        await SendAsync(clamped, Meal(null, notes: "edited"));
        (await LiveCarbsAsync()).Should().Equal(first);
        (await LiveBolusesAsync()).Should().Equal(dose);
        await SendAsync(AuthenticatedClient, Meal(null, notes: "edited by a writer that sees it"));
        (await LiveCarbsAsync()).Should().Equal(first);
        (await LiveBolusesAsync()).Should().Equal(dose);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Carbs_under_the_key_of_a_meals_bolus_are_deleted_and_the_meal_can_be_sent_again(bool sameGroup)
    {
        var (key, group) = (NewId(), Guid.CreateVersion7());
        var dose = await InsertBolusAsync(key, group, _at.AddMinutes(1));
        var first = await InsertCarbsAsync(NewId(), group, _at.AddMinutes(1));
        await InsertCarbsAsync(key, sameGroup ? group : Guid.CreateVersion7(), _at.AddDays(2));
        await ExecuteAsync(
            "INSERT INTO bolus_calculations (id, tenant_id, correlation_id, carb_input, timestamp) VALUES (gen_random_uuid(), @tenant, @group, 30, @at)",
            ("group", group), ("at", _at));

        await RunJobAsync();

        (await LiveCarbsAsync()).Should().Equal(first);
        (await LiveBolusesAsync()).Should().Equal(dose);
        await StoreCopyAsync(Meal(key));
        (await LiveCarbsAsync()).Should().Equal([first], "the first carbs take what is sent under the key");
        await SendAsync(AuthenticatedClient, Meal(key, carbs: 45));
        (await QueryAsync("SELECT carbs FROM carb_intakes WHERE deleted_at IS NULL", r => r.GetDouble(0))).Should().Equal(45);
        (await LiveBolusesAsync()).Should().Equal(dose);
    }

    [Fact]
    public async Task Carbs_in_the_group_of_a_meal_under_a_key_of_their_own_are_deleted()
    {
        var group = Guid.CreateVersion7();
        var dose = await InsertBolusAsync(NewId(), group, _at.AddMinutes(1));
        var first = await InsertCarbsAsync(NewId(), group, _at.AddMinutes(1));
        await InsertCarbsAsync(NewId(), group, _at.AddDays(2));

        await RunJobAsync();

        (await LiveCarbsAsync()).Should().Equal(first);
        (await LiveBolusesAsync()).Should().Equal(dose);
    }

    [Fact]
    public async Task A_copy_stays_when_the_first_meal_is_deleted_while_the_job_waits_for_it()
    {
        await StoreFirstAsync();
        var first = (await LiveCarbsAsync()).Single();
        await StoreCopyAsync(Meal(NewId()));
        await using var person = await OpenPostgresAsync();
        await using var deleting = await person.BeginTransactionAsync();
        await person.ExecuteAsync("UPDATE carb_intakes SET deleted_at = now() WHERE id = @first", ("first", first));

        var job = RunJobAsync();
        for (var i = 0; i < 100 && !await IsWaitingForARowAsync(); i++)
            await Task.Delay(100);
        (await IsWaitingForARowAsync()).Should().BeTrue("the job locks the first carbs before it deletes their copy");
        await deleting.CommitAsync();
        await job;

        (await LiveCarbsAsync()).Should().ContainSingle().Which.Should().NotBe(first);
        (await LiveBolusesAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_meal_with_a_pre_bolus_is_deleted_with_its_bolus()
    {
        await StoreFirstAsync(preBolus: 15);
        var (first, dose) = ((await LiveCarbsAsync()).Single(), (await LiveBolusesAsync()).Single());
        await StoreCopyAsync(Meal(NewId(), preBolus: 15));

        await RunJobAsync();

        (await LiveCarbsAsync()).Should().Equal(first);
        (await LiveBolusesAsync()).Should().Equal(dose);
    }

    [Fact]
    public async Task A_copy_with_a_pre_bolus_whose_bolus_has_a_calculation_with_carbs_stays()
    {
        await StoreFirstAsync(preBolus: 15);
        var dose = (await LiveBolusesAsync()).Single();
        await StoreCopyAsync(Meal(NewId(), preBolus: 15));
        await ExecuteAsync(
            """
            INSERT INTO bolus_calculations (id, tenant_id, correlation_id, carb_input, timestamp)
            SELECT gen_random_uuid(), tenant_id, correlation_id, 30, timestamp FROM boluses WHERE id <> @dose
            """,
            ("dose", dose));

        await RunJobAsync();

        (await LiveCarbsAsync()).Should().HaveCount(2);
        (await LiveBolusesAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task Each_copy_of_a_meal_sent_again_twice_is_deleted_and_a_second_run_finds_nothing()
    {
        await StoreFirstAsync();
        var first = (await LiveCarbsAsync()).Single();
        await StoreCopyAsync(Meal(NewId()));
        await StoreCopyAsync(Meal(NewId()));

        await RunJobAsync();

        (await LiveCarbsAsync()).Should().Equal(first);
        (await LiveBolusesAsync()).Should().ContainSingle();
        var summaries = await SummariesAsync(first);
        summaries.Should().HaveCount(4).And.OnlyContain(actor => actor == "system");

        await RunJobAsync();

        (await SummariesAsync(first)).Should().HaveCount(4);
    }

    [Fact]
    public async Task A_copy_whose_writer_is_not_known_is_deleted_and_v1_serves_the_meal_once()
    {
        await StoreFirstAsync();
        await StoreCopyAsync(Meal(NewId()));
        await ExecuteAsync("UPDATE carb_intakes SET writer_grant_id = NULL; UPDATE boluses SET writer_grant_id = NULL; DELETE FROM mutation_audit_log;");

        await RunJobAsync();

        var url = $"/api/v1/treatments?find[created_at][$gte]={Iso(_at.AddMinutes(-1))}&find[created_at][$lte]={Iso(_at.AddMinutes(1))}";
        var served = JsonNode.Parse(await AuthenticatedClient.GetStringAsync(url))!.AsArray();
        served.Sum(t => (double?)t!["carbs"] ?? 0).Should().Be(30);
        served.Sum(t => (double?)t!["insulin"] ?? 0).Should().Be(2.5);
    }

    [Theory]
    [InlineData("UPDATE carb_intakes SET carbs = 31 WHERE id = @copy", "the amount changed")]
    [InlineData("UPDATE carb_intakes SET fat_grams = 5 WHERE id = @copy", "the fat changed")]
    [InlineData("UPDATE carb_intakes SET protein_grams = 5 WHERE id = @copy", "the protein changed")]
    [InlineData("UPDATE carb_intakes SET timestamp = timestamp + interval '1 millisecond' WHERE id = @copy", "the time differs")]
    [InlineData("UPDATE carb_intakes SET sys_created_at = timestamp + interval '23 hours' WHERE id = @copy", "a limited writer still sees the meal")]
    [InlineData("UPDATE carb_intakes SET sys_created_at = (SELECT sys_created_at FROM carb_intakes WHERE id = @copy) - interval '50 minutes' WHERE id = @first", "one late upload brought both")]
    [InlineData("UPDATE carb_intakes SET data_source = 'glooko-connector' WHERE id = @copy", "a connector wrote the copy")]
    [InlineData("UPDATE carb_intakes SET data_source = 'nightscout-api-import' WHERE id = @copy", "an import wrote the copy")]
    [InlineData("UPDATE carb_intakes SET data_source = 'mongodb-import' WHERE id = @first", "an import wrote the first")]
    [InlineData("UPDATE carb_intakes SET legacy_id = 'tandem_1' WHERE id = @copy", "a connector's key names the copy")]
    [InlineData("UPDATE oauth_grants SET limit_to_24_hours = false", "its writer is not limited now")]
    [InlineData("UPDATE carb_intakes SET writer_grant_id = @first WHERE id = @copy", "its writer is not known to be limited")]
    [InlineData("UPDATE carb_intakes SET is_duplicate = true WHERE id = @copy", "reads leave the copy out already")]
    [InlineData("UPDATE carb_intakes SET deleted_at = now() WHERE id = @first", "it is the only one left")]
    [InlineData("UPDATE boluses SET deleted_at = now() WHERE id = @dose", "the first is no meal")]
    [InlineData("UPDATE boluses SET insulin = 2.6 WHERE id = @copyDose", "the units changed")]
    [InlineData("UPDATE boluses SET timestamp = timestamp + interval '1 minute' WHERE id = @copyDose", "the bolus is at another time")]
    [InlineData("UPDATE boluses SET insulin_type = 'Fiasp' WHERE id = @copyDose", "it is another insulin")]
    [InlineData("UPDATE boluses SET insulin_context = '{\"PatientInsulinId\":\"3f0c8a52-0000-0000-0000-000000000001\"}' WHERE id = @copyDose", "it is another of the person's insulins")]
    [InlineData("UPDATE boluses SET sys_created_at = sys_created_at - interval '10 minutes' WHERE id = @copyDose", "another upload brought the bolus")]
    [InlineData("UPDATE boluses SET writer_grant_id = NULL WHERE id = @copyDose", "another writer brought the bolus")]
    [InlineData("UPDATE boluses SET data_source = 'tandem-connector' WHERE id = @copyDose", "a connector wrote the bolus")]
    [InlineData("UPDATE boluses SET data_source = 'csv-import' WHERE id = @dose", "an import wrote the first bolus")]
    [InlineData("UPDATE boluses SET sys_created_at = (SELECT sys_created_at FROM boluses WHERE id = @copyDose) - interval '50 minutes' WHERE id = @dose", "one late upload brought both boluses")]
    [InlineData("INSERT INTO boluses (id, tenant_id, correlation_id, insulin, automatic, timestamp) SELECT gen_random_uuid(), tenant_id, correlation_id, 1, false, timestamp FROM carb_intakes WHERE id = @copy", "the copy brought a second bolus")]
    [InlineData("INSERT INTO boluses (id, tenant_id, correlation_id, insulin, automatic, timestamp, sys_created_at, writer_grant_id, data_source, insulin_type, insulin_context) SELECT gen_random_uuid(), tenant_id, correlation_id, insulin, false, timestamp, sys_created_at, writer_grant_id, data_source, insulin_type, insulin_context FROM boluses WHERE id = @copyDose", "the copy brought the bolus twice")]
    [InlineData("UPDATE boluses SET deleted_at = now() WHERE id = @copyDose", "carbs alone can be food logged late")]
    [InlineData("UPDATE boluses SET is_duplicate = true WHERE id = @copyDose", "its bolus is another source's")]
    [InlineData("INSERT INTO carb_intakes (id, tenant_id, correlation_id, carbs, timestamp) SELECT gen_random_uuid(), tenant_id, correlation_id, 45, timestamp FROM boluses WHERE id = @copyDose", "its bolus belongs to other carbs too")]
    [InlineData("UPDATE carb_intakes SET writer_grant_id = NULL WHERE id = @copy; UPDATE boluses SET writer_grant_id = NULL WHERE id = @copyDose; INSERT INTO mutation_audit_log (id, tenant_id, entity_type, entity_id, action, actor_subject_id, created_at) SELECT gen_random_uuid(), tenant_id, 'CarbIntake', id, 'create', gen_random_uuid(), now() FROM carb_intakes WHERE id = @copy", "a signed-in person logged it")]
    [InlineData("INSERT INTO bolus_calculations (id, tenant_id, correlation_id, carb_input, timestamp) SELECT gen_random_uuid(), tenant_id, correlation_id, 30, timestamp FROM carb_intakes WHERE id = @copy", "v1 would go on serving the calculation's carbs")]
    [InlineData("INSERT INTO treatment_foods (id, tenant_id, carb_intake_id, portions, carbs, time_offset_minutes) SELECT gen_random_uuid(), tenant_id, id, 1, 30, 0 FROM carb_intakes WHERE id = @copy", "a person recorded food on it")]
    [InlineData("WITH calculation AS (INSERT INTO bolus_calculations (id, tenant_id, carb_input, timestamp) SELECT gen_random_uuid(), tenant_id, 30, timestamp FROM boluses WHERE id = @copyDose RETURNING id) UPDATE boluses SET bolus_calculation_id = (SELECT id FROM calculation) WHERE id = @copyDose", "v1 would go on serving the calculation its bolus names")]
    [InlineData("INSERT INTO connector_food_entries (id, tenant_id, connector_source, external_entry_id, external_food_id, consumed_at, meal_name, carbs, protein, fat, energy, servings, matched_carb_intake_id) SELECT gen_random_uuid(), tenant_id, 'myfitnesspal-connector', 'entry', 'food', timestamp, 'Lunch', 30, 0, 0, 0, 1, id FROM carb_intakes WHERE id = @copy", "a food diary entry is matched to it")]
    [InlineData("INSERT INTO site_placements (id, tenant_id, kind, body_site, placed_at, placed_at_set_by_user, removed_at_set_by_user, bolus_id) SELECT gen_random_uuid(), tenant_id, 'Injection', 'Abdomen', timestamp, false, false, id FROM boluses WHERE id = @copyDose", "an injection site is recorded on its bolus")]
    public async Task A_copy_that_is_not_proven_stays_whole(string change, string because)
    {
        await StoreFirstAsync();
        var (first, dose) = ((await LiveCarbsAsync()).Single(), (await LiveBolusesAsync()).Single());
        await StoreCopyAsync(Meal(NewId()));
        var copy = (await LiveCarbsAsync()).Single(id => id != first);
        var copyDose = (await LiveBolusesAsync()).Single(id => id != dose);
        await ExecuteAsync(change, ("first", first), ("dose", dose), ("copy", copy), ("copyDose", copyDose));
        var before = (await LiveCarbsAsync(), await LiveBolusesAsync());

        await RunJobAsync();

        (await LiveCarbsAsync()).Should().Equal(before.Item1, because);
        (await LiveBolusesAsync()).Should().Equal(before.Item2, because);
    }

    [Theory]
    [InlineData("carb_intakes", "carbintake")]
    [InlineData("boluses", "bolus")]
    public async Task A_copy_whose_duplicate_group_has_another_live_row_stays(string table, string recordType)
    {
        await StoreFirstAsync();
        var kept = table == "boluses" ? (await LiveBolusesAsync()).Single() : (await LiveCarbsAsync()).Single();
        await StoreCopyAsync(Meal(NewId()));
        var copy = (table == "boluses" ? await LiveBolusesAsync() : await LiveCarbsAsync()).Single(id => id != kept);
        var mate = table == "boluses"
            ? await InsertBolusAsync("glooko_mate", Guid.CreateVersion7(), _at.AddDays(1))
            : await InsertCarbsAsync("glooko_mate", Guid.CreateVersion7(), _at.AddDays(1));
        await ExecuteAsync(
            $"""
            UPDATE {table} SET is_duplicate = true WHERE id = @mate;
            DELETE FROM linked_records WHERE record_id IN (@copy, @mate);
            INSERT INTO linked_records (id, tenant_id, canonical_id, record_type, record_id, source_timestamp, data_source, is_primary, sys_created_at)
            VALUES (gen_random_uuid(), @tenant, @copy, '{recordType}', @copy, 0, 'loop', true, now()),
                   (gen_random_uuid(), @tenant, @copy, '{recordType}', @mate, 0, 'glooko-connector', false, now());
            """,
            ("copy", copy), ("mate", mate));
        var before = (await LiveCarbsAsync(), await LiveBolusesAsync());

        await RunJobAsync();

        (await LiveCarbsAsync()).Should().Equal(before.Item1);
        (await LiveBolusesAsync()).Should().Equal(before.Item2);
    }

    [Fact]
    public async Task Doses_and_carbs_alone_stay()
    {
        foreach (var storedAt in new[] { _at.AddMinutes(1), _at.AddDays(2) })
        {
            await InsertBolusAsync(NewId(), Guid.CreateVersion7(), storedAt);
            await InsertCarbsAsync(NewId(), Guid.CreateVersion7(), storedAt);
        }

        await RunJobAsync();

        (await LiveCarbsAsync()).Should().HaveCount(2);
        (await LiveBolusesAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task The_same_meal_on_another_site_is_no_first_copy()
    {
        var other = await AuthTestHelpers.SeedTenantAsync(Fixture, "doubled-" + NewId()[..8], "Doubled");
        await StoreFirstAsync();
        await ExecuteAsync(
            """
            UPDATE carb_intakes SET tenant_id = @other;
            UPDATE boluses SET tenant_id = @other;
            """,
            ("other", other));
        await StoreCopyAsync(Meal(NewId()));

        await RunJobAsync();

        (await LiveCarbsAsync()).Should().HaveCount(2);
        (await LiveBolusesAsync()).Should().HaveCount(2);
    }

    private static string NewId() => Guid.NewGuid().ToString("N")[..24];

    private static string Iso(DateTime at) => at.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private JsonObject Meal(string? id, double carbs = 30, double? preBolus = null, string? notes = null)
    {
        var meal = new JsonObject
        {
            ["eventType"] = "Meal Bolus",
            ["insulin"] = 2.5,
            ["carbs"] = carbs,
            ["created_at"] = Iso(_at),
            ["enteredBy"] = "careportal",
        };
        if (id is not null) meal["_id"] = id;
        if (preBolus is not null) meal["preBolus"] = preBolus;
        if (notes is not null) meal["notes"] = notes;
        return meal;
    }

    private static async Task SendAsync(HttpClient client, JsonObject meal)
    {
        var response = await client.PostAsJsonAsync("/api/v1/treatments", new JsonArray(meal));
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private async Task StoreFirstAsync(double? preBolus = null)
    {
        await SendAsync(AuthenticatedClient, Meal(NewId(), preBolus: preBolus));
        await StoredAtTheMealAsync();
    }

    /// <summary>Sends <paramref name="meal"/> as a limited writer does now, three days after it was eaten.</summary>
    private async Task StoreCopyAsync(JsonObject meal)
    {
        using var clamped = await CreateHistoryClampedClientAsync("Clamped Uploader " + NewId());
        await SendAsync(clamped, meal);
    }

    /// <summary>Makes every row stored so far one the uploader sent a minute after the meal.</summary>
    private Task StoredAtTheMealAsync() => ExecuteAsync(
        """
        UPDATE carb_intakes SET sys_created_at = @stored;
        UPDATE boluses SET sys_created_at = @stored;
        """,
        ("stored", _at.AddMinutes(1)));

    private async Task<Guid> InsertBolusAsync(string key, Guid group, DateTime storedAt)
    {
        var id = Guid.CreateVersion7();
        await ExecuteAsync(
            """
            INSERT INTO boluses (id, tenant_id, legacy_id, data_source, correlation_id, insulin, automatic, "timestamp", sys_created_at)
            VALUES (@id, @tenant, @key, 'loop', @group, 2.5, false, @at, @stored)
            """,
            ("id", id), ("key", key), ("group", group), ("at", _at), ("stored", storedAt));
        return id;
    }

    private async Task<Guid> InsertCarbsAsync(string key, Guid group, DateTime storedAt)
    {
        var id = Guid.CreateVersion7();
        await ExecuteAsync(
            """
            INSERT INTO carb_intakes (id, tenant_id, legacy_id, data_source, correlation_id, carbs, "timestamp", sys_created_at)
            VALUES (@id, @tenant, @key, 'loop', @group, 30, @at, @stored)
            """,
            ("id", id), ("key", key), ("group", group), ("at", _at), ("stored", storedAt));
        return id;
    }

    private async Task RunJobAsync()
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, Main, JobScheduler.AuditEndpointOf(JobName));
        var job = scope.ServiceProvider.GetServices<IScheduledJob>().Single(j => j.Name == JobName);
        (await job.RunAsync(new JobRun(Main, null, 0, scope.ServiceProvider, DateTimeOffset.UtcNow), default))
            .Should().Be(JobOutcome.Done);
    }

    /// <summary>The actor of each delete recorded as a copy of the carbs <paramref name="first"/>.</summary>
    private Task<List<string>> SummariesAsync(Guid first) =>
        QueryAsync(
            $"SELECT auth_type FROM mutation_audit_log WHERE action = 'bulk_delete' AND changes ->> 'scope' LIKE '%first carbs {first}'",
            r => r.GetString(0));

    private async Task<bool> IsWaitingForARowAsync() =>
        (await QueryAsync(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE '%carb_intakes%FOR UPDATE%'",
            r => r.GetInt64(0))).Single() > 0;

    private Task<List<Guid>> LiveCarbsAsync() => LiveAsync("carb_intakes");

    private Task<List<Guid>> LiveBolusesAsync() => LiveAsync("boluses");

    private Task<List<Guid>> LiveAsync(string table) =>
        QueryAsync($"SELECT id FROM {table} WHERE deleted_at IS NULL AND NOT is_duplicate ORDER BY id", r => r.GetGuid(0));

    private Task<List<bool>> TombstonesAsync(string table) =>
        QueryAsync($"SELECT deleted_by_user FROM {table} WHERE deleted_at IS NOT NULL", r => r.GetBoolean(0));

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync(sql, [.. parameters, ("tenant", Fixture.TenantId)]);
    }

    private async Task<List<T>> QueryAsync<T>(string sql, Func<NpgsqlDataReader, T> read)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.QueryAsync(sql, read);
    }
}
