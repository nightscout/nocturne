using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Models.Responses;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The v4 boluses and carb intakes name, when asked with <c>includeCopies</c>, the records of other sources they are
/// shown in place of. Sources A, B and C report 2 units or 2 grams a few minutes apart, and the earliest is shown.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class HiddenCopiesIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Boluses = "/api/v4/insulin/boluses";
    private const string Carbs = "/api/v4/nutrition/carbs";

    /// <summary>Two hours ago, to the millisecond a record is stored with.</summary>
    private readonly DateTimeOffset _at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeMilliseconds());

    private static string AmountOf(string route) => route == Boluses ? "insulin" : "carbs";

    private async Task<string> ReportAsync(
        string route, string source, double minutes, double amount = 2, string? app = null, DateTimeOffset? from = null)
    {
        var response = await AuthenticatedClient.PostAsJsonAsync(route, new JsonObject
        {
            ["timestamp"] = (from ?? _at).AddMinutes(minutes),
            [AmountOf(route)] = amount,
            ["dataSource"] = source,
            ["app"] = app,
            ["syncIdentifier"] = $"key-{source}",
        });
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, body);
        var created = JsonNode.Parse(body)!.AsObject();
        Keys(created).Should().NotContain(["hiddenCopies", "shownAsId"]);
        return Id(created);
    }

    private static async Task<JsonObject> ReadAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!.AsObject();
    }

    private Task<JsonObject> ReadAsync(string path) => ReadAsync(AuthenticatedClient, path);

    private async Task<List<JsonObject>> ListAsync(string route, string query = "", HttpClient? client = null) =>
        [.. (await ReadAsync(client ?? AuthenticatedClient, $"{route}?includeCopies=true{query}"))["data"]!.AsArray().Select(r => r!.AsObject())];

    private static IEnumerable<string> Keys(JsonObject record) => record.Select(p => p.Key);

    private static string Id(JsonNode record) => record["id"]!.GetValue<string>();

    private static string[] CopiesOf(JsonNode record) => [.. record["hiddenCopies"]!.AsArray().Select(c => Id(c!))];

    private async Task WithdrawAsync(string route, string source, HttpStatusCode expected = HttpStatusCode.NoContent) =>
        (await AuthenticatedClient.DeleteAsync($"{route}/by-sync-id/own?dataSource={source}&syncIdentifier=key-{source}"))
            .StatusCode.Should().Be(expected);

    private static string Iso(DateTimeOffset at) => Uri.EscapeDataString(at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));

    [Theory]
    [InlineData(Boluses)]
    [InlineData(Carbs)]
    public async Task A_listed_record_names_the_copy_hidden_behind_it_and_the_copy_names_the_listed_one(string route)
    {
        var shown = await ReportAsync(route, "a", 0);
        var hidden = await ReportAsync(route, "b", 3, app: "Example Pump");
        var alone = await ReportAsync(route, "c", 60, amount: 5);

        var listed = await ListAsync(route);

        listed.Select(Id).Should().Equal(alone, shown);
        CopiesOf(listed[0]).Should().BeEmpty();
        var copy = listed[1]["hiddenCopies"]!.AsArray().Should().ContainSingle().Subject!.AsObject();
        copy.Select(p => p.Key).Should().BeEquivalentTo("id", "dataSource", "app", "timestamp", "mills", "amount");
        Id(copy).Should().Be(hidden);
        copy["dataSource"]!.GetValue<string>().Should().Be("b");
        copy["app"]!.GetValue<string>().Should().Be("Example Pump");
        copy["timestamp"]!.GetValue<DateTimeOffset>().Should().Be(_at.AddMinutes(3));
        copy["mills"]!.GetValue<long>().Should().Be(_at.AddMinutes(3).ToUnixTimeMilliseconds());
        copy["amount"]!.GetValue<double>().Should().Be(2);
        listed.Should().OnlyContain(r => !r.ContainsKey("shownAsId"));

        CopiesOf(await ReadAsync($"{route}/{shown}?includeCopies=true")).Should().Equal(hidden);
        var byId = await ReadAsync($"{route}/{hidden}?includeCopies=true");
        CopiesOf(byId).Should().BeEmpty();
        byId["shownAsId"]!.GetValue<string>().Should().Be(shown);
    }

    [Theory]
    [InlineData(Boluses)]
    [InlineData(Carbs)]
    public async Task An_answer_that_is_not_asked_for_copies_says_nothing_of_them_and_is_otherwise_the_same(string route)
    {
        var shown = await ReportAsync(route, "a", 0);
        var hidden = await ReportAsync(route, "b", 3);

        foreach (var path in new[] { $"{route}?includeTotal=true", $"{route}/{shown}?", $"{route}/{hidden}?" })
        {
            var plain = await ReadAsync(path);
            var asked = await ReadAsync($"{path}&includeCopies=true");

            plain.ToJsonString().Should().NotContain("hiddenCopies").And.NotContain("shownAsId");
            foreach (var record in asked["data"] is JsonArray data ? data.Select(r => r!.AsObject()) : [asked])
            {
                record.Remove("hiddenCopies").Should().BeTrue();
                record.Remove("shownAsId");
            }
            JsonNode.DeepEquals(asked, plain).Should().BeTrue($"{asked} differs from {plain}");
        }
    }

    [Theory]
    [InlineData(Boluses)]
    [InlineData(Carbs)]
    public async Task A_group_of_three_sources_names_both_copies_oldest_first_and_goes_on_without_the_shown_record(string route)
    {
        var first = await ReportAsync(route, "a", 0);
        var third = await ReportAsync(route, "c", 4);
        var second = await ReportAsync(route, "b", 2);

        CopiesOf((await ListAsync(route)).Should().ContainSingle(r => Id(r) == first).Subject).Should().Equal(second, third);

        await WithdrawAsync(route, "a");

        var listed = (await ListAsync(route)).Should().ContainSingle().Subject;
        Id(listed).Should().NotBe(first);
        var other = Id(listed) == second ? third : second;
        CopiesOf(listed).Should().Equal(other);
        (await ReadAsync($"{route}/{other}?includeCopies=true"))["shownAsId"]!.GetValue<string>().Should().Be(Id(listed));
    }

    [Theory]
    [InlineData(Boluses, 2.05)]
    [InlineData(Carbs, 2.8)]
    public async Task A_copy_with_another_amount_is_named_with_its_own(string route, double amount)
    {
        var shown = await ReportAsync(route, "a", 0);
        await ReportAsync(route, "b", 10d / 60, amount);

        var listed = (await ListAsync(route)).Should().ContainSingle(r => Id(r) == shown).Subject;

        listed[AmountOf(route)]!.GetValue<double>().Should().Be(2);
        listed["hiddenCopies"]!.AsArray().Should().ContainSingle().Which!["amount"]!.GetValue<double>().Should().Be(amount);
    }

    [Theory]
    [InlineData(Boluses)]
    [InlineData(Carbs)]
    public async Task A_copy_outside_the_time_window_of_the_page_is_named(string route)
    {
        await ReportAsync(route, "a", 0);
        var hidden = await ReportAsync(route, "b", 3);

        var listed = await ListAsync(route, $"&from={Iso(_at.AddMinutes(-1))}&to={Iso(_at.AddMinutes(1))}&source=a");

        CopiesOf(listed.Should().ContainSingle().Subject).Should().Equal(hidden);
        (await ListAsync(route, "&source=b")).Should().BeEmpty("the filter by source is over the listed records");
    }

    [Theory]
    [InlineData(Boluses)]
    [InlineData(Carbs)]
    public async Task A_deleted_copy_is_not_named(string route)
    {
        var shown = await ReportAsync(route, "a", 0);
        var kept = await ReportAsync(route, "b", 2);
        var deleted = await ReportAsync(route, "c", 3);
        await ExecuteAsync($"UPDATE {(route == Boluses ? "boluses" : "carb_intakes")} SET deleted_at = now() WHERE id = @id", ("id", Guid.Parse(deleted)));

        CopiesOf((await ListAsync(route)).Should().ContainSingle(r => Id(r) == shown).Subject).Should().Equal(kept);
    }

    [Theory]
    [InlineData(Boluses, false)]
    [InlineData(Boluses, true)]
    [InlineData(Carbs, false)]
    [InlineData(Carbs, true)]
    public async Task Withdrawing_ones_own_record_leaves_that_of_the_pump_listed_and_counted(string route, bool pumpIsShown)
    {
        await ReportAsync(route, "app", pumpIsShown ? 3 : 0);
        var pump = await ReportAsync(route, "pump", pumpIsShown ? 0 : 3);
        (await ListAsync(route)).Should().ContainSingle().Which.Should().Match<JsonObject>(r => CopiesOf(r).Length == 1);

        await WithdrawAsync(route, "app");

        var listed = (await ListAsync(route)).Should().ContainSingle().Subject;
        Id(listed).Should().Be(pump);
        CopiesOf(listed).Should().BeEmpty();
        Keys(listed).Should().NotContain("shownAsId");
        await CountsOnceAsync(route);
        await WithdrawAsync(route, "app", HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(Boluses)]
    [InlineData(Carbs)]
    public async Task A_credential_limited_to_24_hours_that_withdraws_its_record_leaves_the_older_one_listed_to_others(string route)
    {
        var edge = DateTimeOffset.UtcNow.AddHours(-24);
        var older = await ReportAsync(route, "pump", -2, from: edge);
        var own = await ReportAsync(route, "app", 2, from: edge);
        await ShowInsteadAsync(route, shown: own, hidden: older);
        using var clamped = await CreateHistoryClampedClientAsync();

        (await clamped.DeleteAsync($"{route}/by-sync-id/own?dataSource=pump&syncIdentifier=key-pump")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await clamped.DeleteAsync($"{route}/by-sync-id/own?dataSource=app&syncIdentifier=key-app")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await ListAsync(route, client: clamped)).Should().BeEmpty();
        Id((await ListAsync(route)).Should().ContainSingle().Subject).Should().Be(older);
    }

    /// <summary>v1 and v3 serve one treatment of 2, and the statistics count it once.</summary>
    private async Task CountsOnceAsync(string route)
    {
        var amount = AmountOf(route);
        var v1 = JsonNode.Parse(await AuthenticatedClient.GetStringAsync("/api/v1/treatments?count=100"))!.AsArray();
        v1.Should().ContainSingle().Which![amount]!.GetValue<double>().Should().Be(2);
        var v3 = (await ReadAsync("/api/v3/treatments?limit=100"))["result"]!.AsArray();
        v3.Should().ContainSingle().Which![amount]!.GetValue<double>().Should().Be(2);
        if (route != Boluses)
            return;
        var stats = await ReadAsync($"/api/v4/statistics/insulin-delivery-stats?startDate={Iso(_at.AddDays(-1))}&endDate={Iso(_at.AddDays(1))}");
        stats["manualBolus"]!.GetValue<double>().Should().Be(2);
    }

    [Theory]
    [InlineData(Boluses)]
    [InlineData(Carbs)]
    public async Task A_hidden_copy_counts_nowhere_while_it_is_named(string route)
    {
        await ReportAsync(route, "a", 0);
        await ReportAsync(route, "b", 3);

        CopiesOf((await ListAsync(route)).Should().ContainSingle().Subject).Should().ContainSingle();
        await CountsOnceAsync(route);
    }

    [Theory]
    [InlineData(Boluses)]
    [InlineData(Carbs)]
    public async Task Each_page_names_the_copies_of_its_own_records(string route)
    {
        var hidden = new Dictionary<string, string>();
        for (var i = 0; i < 3; i++)
        {
            var from = _at.AddMinutes(-40 * i);
            var shown = await ReportAsync(route, $"a{i}", 0, amount: i + 2, from: from);
            hidden[shown] = await ReportAsync(route, $"b{i}", 3, amount: i + 2, from: from);
        }

        var seen = new List<string>();
        for (var offset = 0; offset < 3; offset++)
        {
            var page = await ReadAsync($"{route}?includeCopies=true&includeTotal=true&limit=1&offset={offset}&sort=timestamp_asc");
            page["pagination"]!["total"]!.GetValue<int>().Should().Be(3);
            var record = page["data"]!.AsArray().Should().ContainSingle().Subject!;
            CopiesOf(record).Should().Equal(hidden[Id(record)]);
            seen.Add(Id(record));
        }
        seen.Should().BeEquivalentTo(hidden.Keys);
    }

    [Theory]
    [InlineData(Boluses, false)]
    [InlineData(Boluses, true)]
    [InlineData(Carbs, false)]
    [InlineData(Carbs, true)]
    public async Task A_credential_limited_to_24_hours_is_told_of_no_older_record(string route, bool olderIsShown)
    {
        // The limit falls between the two: the older record is 2 minutes past it, the other 2 minutes inside.
        var edge = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-24).ToUnixTimeMilliseconds());
        var older = await ReportAsync(route, "a", -2, from: edge);
        var recent = await ReportAsync(route, "b", 2, from: edge);
        if (!olderIsShown)
            await ShowInsteadAsync(route, shown: recent, hidden: older);
        using var clamped = await CreateHistoryClampedClientAsync();

        var byId = await ReadAsync(clamped, $"{route}/{recent}?includeCopies=true");

        byId.ToJsonString().Should().NotContain(older);
        CopiesOf(byId).Should().BeEmpty();
        (await ListAsync(route, client: clamped)).Select(Id).Should().Equal(olderIsShown ? [] : [recent]);

        // An owner is told, so the pair is linked.
        var owners = await ReadAsync($"{route}/{recent}?includeCopies=true");
        owners.ToJsonString().Should().Contain(older);
    }

    private Task ShowInsteadAsync(string route, string shown, string hidden)
    {
        var table = route == Boluses ? "boluses" : "carb_intakes";
        return ExecuteAsync(
            $"""
            UPDATE linked_records SET is_primary = (record_id = @shown) WHERE record_id IN (@shown, @hidden);
            UPDATE {table} SET is_duplicate = (id = @hidden) WHERE id IN (@shown, @hidden);
            """,
            ("shown", Guid.Parse(shown)), ("hidden", Guid.Parse(hidden)));
    }

    [Theory]
    [InlineData(Boluses, "boluses", "bolus", "automatic, insulin", "false, 2")]
    [InlineData(Carbs, "carb_intakes", "carbintake", "carbs", "2")]
    public async Task A_record_of_another_tenant_is_not_named_even_when_it_is_linked_into_the_same_group(
        string route, string table, string recordType, string columns, string values)
    {
        var shown = await ReportAsync(route, "a", 0);
        var hidden = await ReportAsync(route, "b", 3);
        var other = await AuthTestHelpers.SeedTenantAsync(Fixture, $"copies-{Guid.NewGuid():N}"[..20], "Copies");
        var foreign = Guid.CreateVersion7();
        await ExecuteInAsync(
            other,
            $"""
            INSERT INTO {table} (id, tenant_id, data_source, {columns}, "timestamp", is_duplicate) VALUES (@id, @tenant, 'c', {values}, @at, true);
            INSERT INTO linked_records (id, tenant_id, canonical_id, record_type, record_id, source_timestamp, data_source, is_primary, sys_created_at)
            VALUES (gen_random_uuid(), @tenant, @group, '{recordType}', @id, 0, 'c', false, now());
            """,
            ("id", foreign), ("tenant", other), ("at", _at.UtcDateTime), ("group", await GroupOfAsync(shown)));

        CopiesOf((await ListAsync(route)).Should().ContainSingle().Subject).Should().Equal(hidden);
        (await AuthenticatedClient.GetAsync($"{route}/{foreign}?includeCopies=true")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(Boluses)]
    [InlineData(Carbs)]
    public async Task A_public_share_reads_the_same_records_and_is_told_nothing_of_copies(string route)
    {
        var shown = await ReportAsync(route, "a", 0);
        await ReportAsync(route, "b", 3);
        using var owner = AuthTestHelpers.CreateBearerClient(Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId));
        var link = await (await owner.PostAsync("/api/v4/share/rotate", null)).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<ShareLinkDto>();
        (await owner.PutAsJsonAsync("/api/v4/share/scopes", new { scopes = new[] { Scope.TreatmentsRead } })).EnsureSuccessStatusCode();
        ((MemoryCache)Fixture.Services.GetRequiredService<IMemoryCache>()).Clear();
        using var share = Fixture.CreateApexClient();
        share.DefaultRequestHeaders.Host = new Uri(link!.Url!).Authority;

        var record = (await ListAsync(route, client: share)).Should().ContainSingle().Subject;

        Id(record).Should().Be(shown);
        Keys(record).Should().NotContain(["hiddenCopies", "shownAsId"]);
    }

    private async Task<Guid> GroupOfAsync(string record)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        return await conn.ScalarAsync<Guid>("SELECT canonical_id FROM linked_records WHERE record_id = @id", ("id", Guid.Parse(record)));
    }

    private Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters) => ExecuteInAsync(Fixture.TenantId, sql, parameters);

    private async Task ExecuteInAsync(Guid tenant, string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(tenant);
        await conn.ExecuteAsync(sql, parameters);
    }
}
