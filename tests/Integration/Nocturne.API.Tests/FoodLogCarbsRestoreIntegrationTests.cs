using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A food log is one meal whichever form it is stored in (<see cref="FoodLogCarbs"/>): it never counts twice, and an
/// edit never leaves it without the carbs that were there.
/// </summary>
[Collection(ApiIntegrationShards.Two)]
[Trait("Category", "Integration")]
public class FoodLogCarbsRestoreIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Carbs = "/api/v4/nutrition/carbs";

    private readonly DateTime _at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeMilliseconds()).UtcDateTime;
    private readonly Guid _log = Guid.CreateVersion7();
    private readonly Guid _served = Guid.CreateVersion7();

    [Fact]
    public async Task A_restore_of_the_served_entry_beside_its_edited_copy_is_refused()
    {
        await StoreServedAsync();
        var held = await EditAsync(45);

        (await RestoreAsync(_served)).Should().Be(HttpStatusCode.Conflict);
        var bulk = await AuthenticatedClient.PostAsJsonAsync($"{Carbs}/restore", new[] { _served });

        JsonNode.Parse(await bulk.Content.ReadAsStringAsync())!["conflicts"]!.AsArray()
            .Select(id => id!.GetValue<Guid>()).Should().Equal(_served);
        (await LiveAsync()).Should().Equal((held, 45d));
    }

    [Theory]
    [InlineData("v4")]
    [InlineData("v1")]
    [InlineData("v3")]
    public async Task An_edit_of_a_restored_served_entry_is_stored_though_its_edited_copy_was_deleted(string api)
    {
        await StoreServedAsync();
        await RestoredAsync(await EditAsync(45));

        if (api == "v4")
        {
            await EditAsync(50);
        }
        else
        {
            var served = JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v1/treatments?count=10"))!.AsArray()
                .Should().ContainSingle().Subject!.DeepClone();
            served["carbs"] = 50;
            using var edit = api == "v1"
                ? await AuthenticatedClient.PutAsJsonAsync("/api/v1/treatments", served)
                : await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/treatments/{served["_id"]}", new { carbs = 50 });
            if (api == "v3")
                edit.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var live = (await LiveAsync()).Should().ContainSingle().Subject;
        live.Carbs.Should().Be(50);
        live.Id.Should().NotBe(_served);
        (await KeyOfAsync(live.Id)).Should().Be(FoodLogCarbs.Held(_log));
    }

    /// <summary>A loop doses from what these clients are told, and the held carbs are not for it.</summary>
    [Theory]
    [InlineData("v1 PUT", null)]
    [InlineData("v1 POST", null)]
    [InlineData("v3 PUT", null)]
    [InlineData("v3 PATCH", null)]
    [InlineData("v1 PUT", "pizza")]
    [InlineData("v1 POST", "pizza")]
    public async Task An_edit_of_a_served_entry_by_a_legacy_client_is_a_delete_to_it_and_a_later_one_changes_the_held_copy(string first, string? notes)
    {
        await StoreServedAsync();
        var served = JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v1/treatments?count=10"))!.AsArray()
            .Should().ContainSingle().Subject!;
        if (notes is not null)
            served["notes"] = notes;
        var log = Fixture.Services.GetRequiredService<BroadcastLog>();
        log.Clear();

        var answer = await SendAsync(first, served, 50);

        if (first == "v1 PUT")
            (answer!["isValid"]!.GetValue<bool>(), answer["_id"]!.GetValue<string>()).Should().Be((false, served["_id"]!.GetValue<string>()));
        var held = (await LiveAsync()).Should().ContainSingle().Subject;
        held.Carbs.Should().Be(50);
        NoneCarries(log, 50);
        log.DeletedTreatments.Select(MongoObjectId.Coerce).Should().Contain(served["_id"]!.GetValue<string>());

        foreach (var (again, carbs) in new[] { ("v1 PUT", 50d), ("v1 POST", 50d), ("v1 PUT", 55d), ("v1 POST", 57d), ("v3 PUT", 58d), ("v3 PATCH", 59d) })
        {
            log.Clear();
            var later = await SendAsync(again, served, carbs, again[..2] == "v3" ? HttpStatusCode.Gone : HttpStatusCode.OK);
            if (again[..2] == "v1")
                (later is JsonArray list ? list.Single() : later)!["isValid"]!.GetValue<bool>().Should().BeFalse();
            (await LiveAsync()).Should().Equal((held.Id, carbs));
            NoneCarries(log, carbs);
        }

        (await AuthenticatedClient.GetStringAsync("/api/v1/treatments?count=10")).Should().Be("[]");
        (await AuthenticatedClient.DeleteAsync($"{Carbs}/{held.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await SendAsync("v1 PUT", served, 60);
        (await LiveAsync()).Should().BeEmpty("the person deleted the meal");
    }

    [Theory]
    [InlineData("v1 PUT")]
    [InlineData("v3 PATCH")]
    public async Task A_note_stored_on_a_served_entry_goes_with_it(string how)
    {
        await StoreServedAsync();
        await ExecuteAsync("UPDATE carb_intakes SET utc_offset = 0");
        var served = JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v1/treatments?count=10"))!.AsArray().Single()!.DeepClone();
        served["notes"] = "pizza";
        await SendAsync("v1 PUT", served, 40);
        JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v1/treatments?count=10"))!.AsArray().Single()!["notes"]!.GetValue<string>()
            .Should().Be("pizza");

        await SendAsync(how, served, 50);

        (await AuthenticatedClient.GetStringAsync("/api/v1/treatments?count=10")).Should().Be("[]");
    }

    [Fact]
    public async Task A_v3_write_by_the_old_id_stores_no_dose_and_moves_the_held_meal_only_to_a_time_it_states()
    {
        await StoreServedAsync();
        var served = JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v1/treatments?count=10"))!.AsArray().Single()!.DeepClone();
        var held = await EditAsync(45);
        var path = $"/api/v3/treatments/{served["_id"]}";

        using var undated = await AuthenticatedClient.PutAsJsonAsync(path, new { app = "x", eventType = "Carb Correction", carbs = 50 });
        using var dosed = await AuthenticatedClient.PatchAsJsonAsync(path, new { insulin = 3, carbs = 47 });

        (undated.StatusCode, dosed.StatusCode).Should().Be((HttpStatusCode.Gone, HttpStatusCode.Gone));
        (await LiveAsync()).Should().Equal((held, 47d));
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        db.CarbIntakes.Single(c => c.Id == held).Timestamp.Should().Be(_at);
        db.Boluses.Should().BeEmpty();
    }

    [Fact]
    public async Task A_clamped_writers_re_send_of_a_replaced_entry_from_before_its_window_stores_no_second_meal()
    {
        await StoreServedAsync();
        var served = JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v1/treatments?count=10"))!.AsArray().Single()!.DeepClone();
        var held = await EditAsync(45);
        await ExecuteAsync("UPDATE carb_intakes SET \"timestamp\" = \"timestamp\" - interval '3 days'");
        using var clamped = await CreateHistoryClampedClientAsync("Uploader");

        using var sent = await clamped.PostAsJsonAsync("/api/v1/treatments", served);

        sent.StatusCode.Should().Be(HttpStatusCode.OK);
        (await LiveAsync()).Should().Equal((held, 45d));
    }

    private async Task<JsonNode?> SendAsync(string how, JsonNode served, double carbs, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var document = served.DeepClone();
        document["carbs"] = carbs;
        var id = served["_id"]!.GetValue<string>();
        using var response = how switch
        {
            "v1 PUT" => await AuthenticatedClient.PutAsJsonAsync("/api/v1/treatments", document),
            "v1 POST" => await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", document),
            "v3 PUT" => await AuthenticatedClient.PutAsJsonAsync($"/api/v3/treatments/{id}", document),
            _ => await AuthenticatedClient.PatchAsJsonAsync($"/api/v3/treatments/{id}", new { carbs }),
        };
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(expected, body);
        return body.Length == 0 ? null : JsonNode.Parse(body);
    }

    /// <remarks>The record changes the store publishes, which go to no legacy client, start with their type.</remarks>
    private static void NoneCarries(BroadcastLog log, double carbs) =>
        log.Sent.Where(sent => !sent.StartsWith("{\"Type\":", StringComparison.Ordinal)).Should().NotContain(told => Regex.IsMatch(told, $"\"carbs\":\\s*{carbs}\\b", RegexOptions.IgnoreCase));

    [Fact]
    public async Task An_edit_hands_the_food_lines_to_the_held_copy()
    {
        await StoreServedAsync();
        await StoreFoodLineAsync();

        var held = await EditAsync(45);

        (await FoodLinesOfAsync()).Should().Equal(held);
    }

    [Fact]
    public async Task An_edit_that_dates_the_entry_before_a_clamped_writers_window_is_stored()
    {
        await StoreServedAsync();
        await StoreFoodLineAsync();
        using var clamped = await CreateHistoryClampedClientAsync("Uploader");

        using var edit = await clamped.PutAsJsonAsync($"{Carbs}/{_served}", new { timestamp = _at.AddDays(-2), carbs = 45 });

        edit.StatusCode.Should().Be(HttpStatusCode.OK, await edit.Content.ReadAsStringAsync());
        var held = (await LiveAsync()).Should().ContainSingle().Subject;
        held.Carbs.Should().Be(45);
        (await FoodLinesOfAsync()).Should().Equal(held.Id);
    }

    [Theory]
    [InlineData("INSERT", "carb_intakes", "NEW.sync_identifier LIKE '%:held'")]
    [InlineData("UPDATE", "treatment_foods", "NEW.carbs = 40")]
    public async Task An_edit_that_fails_part_way_leaves_the_served_entry_with_its_food_line(string write, string table, string refused)
    {
        await StoreServedAsync();
        await StoreFoodLineAsync();
        await using (await RowRefusal.OfAsync(
            Fixture.MigratorConnectionString, write, table, refused, PostgresErrorCodes.StringDataRightTruncation))
        {
            (await PutAsync(45)).IsSuccessStatusCode.Should().BeFalse();
        }

        (await LiveAsync()).Should().Equal((_served, 40d));
        (await FoodLinesOfAsync()).Should().Equal(_served);
    }

    /// <summary>
    /// No index spans the two forms. The first restore is stopped at its save by a lock on its row, past the check
    /// that no other form is live, and the second runs into it there.
    /// </summary>
    [Fact]
    public async Task Restores_of_both_forms_at_once_bring_back_one()
    {
        await StoreServedAsync();
        var held = await EditAsync(45);
        (await AuthenticatedClient.DeleteAsync($"{Carbs}/{held}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await using var blocker = await TenantConnectionAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        await blocker.QueryAsync("SELECT id FROM carb_intakes WHERE id = @served FOR UPDATE", r => r.GetGuid(0), ("served", _served));

        var first = RestoreAsync(_served);
        await PostgresLockWaits.UntilWaitingAsync(Fixture.AppConnectionString, 1, first);
        var second = RestoreAsync(held);
        await PostgresLockWaits.UntilWaitingAsync(Fixture.AppConnectionString, 2, first, second);
        await transaction.RollbackAsync();

        (await first).Should().Be(HttpStatusCode.OK);
        (await second).Should().Be(HttpStatusCode.Conflict);
        (await LiveAsync()).Should().Equal((_served, 40d));
    }

    /// <summary>The lock on the served row stops the first edit; the second read the row as live before it is replaced.</summary>
    [Fact]
    public async Task Of_two_edits_at_once_one_is_stored_and_the_other_is_refused()
    {
        await StoreServedAsync();
        await using var blocker = await TenantConnectionAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        await blocker.QueryAsync("SELECT id FROM carb_intakes WHERE id = @served FOR UPDATE", r => r.GetGuid(0), ("served", _served));

        var first = PutAsync(45);
        await PostgresLockWaits.UntilWaitingAsync(Fixture.AppConnectionString, 1, first);
        var second = PutAsync(50);
        await PostgresLockWaits.UntilWaitingAsync(Fixture.AppConnectionString, 2, first, second);
        await transaction.RollbackAsync();

        HttpStatusCode[] answers = [(await first).StatusCode, (await second).StatusCode];
        answers.Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict]);
        (await LiveAsync()).Should().ContainSingle().Which.Carbs.Should().Be(answers[0] == HttpStatusCode.OK ? 45 : 50);
    }

    private Task StoreServedAsync() => ExecuteAsync(
        """
        INSERT INTO carb_intakes (id, tenant_id, data_source, sync_identifier, carbs, "timestamp")
        VALUES (@served, @tenant, @source, @live, 40, @at)
        """,
        ("source", DataSources.GoogleHealthConnector), ("live", FoodLogCarbs.Live(_log)), ("at", _at));

    private Task StoreFoodLineAsync() => ExecuteAsync(
        """
        INSERT INTO treatment_foods (id, tenant_id, carb_intake_id, portions, carbs, time_offset_minutes, sys_created_at, sys_updated_at)
        VALUES (gen_random_uuid(), @tenant, @served, 1, 40, 0, now(), now())
        """);

    /// <summary>The carb entries that have a food line.</summary>
    private async Task<List<Guid>> FoodLinesOfAsync()
    {
        await using var conn = await TenantConnectionAsync();
        return await conn.QueryAsync("SELECT carb_intake_id FROM treatment_foods", r => r.GetGuid(0));
    }

    private async Task RestoredAsync(Guid held)
    {
        (await AuthenticatedClient.DeleteAsync($"{Carbs}/{held}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await RestoreAsync(_served)).Should().Be(HttpStatusCode.OK);
        (await LiveAsync()).Should().Equal((_served, 40d));
    }

    private async Task<HttpStatusCode> RestoreAsync(Guid id) =>
        (await AuthenticatedClient.PostAsync($"{Carbs}/{id}/restore", null)).StatusCode;

    private Task<HttpResponseMessage> PutAsync(double carbs) =>
        AuthenticatedClient.PutAsJsonAsync($"{Carbs}/{_served}", new { timestamp = _at, carbs });

    private async Task<Guid> EditAsync(double carbs)
    {
        var response = await PutAsync(carbs);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!["id"]!.GetValue<Guid>();
    }

    private async Task<List<(Guid Id, double Carbs)>> LiveAsync() =>
        [.. JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"{Carbs}?limit=10"))!["data"]!.AsArray()
            .Select(c => (c!["id"]!.GetValue<Guid>(), c["carbs"]!.GetValue<double>()))];

    private async Task<string> KeyOfAsync(Guid id)
    {
        await using var conn = await TenantConnectionAsync();
        return (await conn.QueryAsync("SELECT sync_identifier FROM carb_intakes WHERE id = @id", r => r.GetString(0), ("id", id))).Single();
    }

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = await TenantConnectionAsync();
        (string, object)[] all = [("tenant", Fixture.TenantId), ("served", _served), .. parameters];
        await conn.ExecuteAsync(sql, [.. all.Where(p => sql.Contains("@" + p.Item1))]);
    }

    private async Task<NpgsqlConnection> TenantConnectionAsync()
    {
        var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        return conn;
    }
}
