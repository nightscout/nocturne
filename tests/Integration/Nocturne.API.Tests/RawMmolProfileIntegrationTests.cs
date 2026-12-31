using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Migrations;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The settings that can be mmol/L stored as mg/dL: which are listed, who sees them, and that an answer ends it, through
/// the API on real PostgreSQL. Settings are written as "low-high" and sensitivity blocks separated by a space.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class RawMmolProfileIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string List = "/api/v4/profile/raw-mmol";
    private const string Mgdl = "mg/dL";
    private const string Mmol = "mmol/L";

    private HttpClient _owner = null!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        _owner = await PersonAsync("Owner");
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync(
            """
            INSERT INTO tenant_member_roles (id, tenant_member_id, tenant_role_id, sys_created_at)
            SELECT gen_random_uuid(), m.id, @roleId, now() FROM tenant_members m JOIN subjects s ON s.id = m.subject_id
            WHERE m.tenant_id = @tenantId AND s.name = 'Owner'
            """,
            ("roleId", await AuthTestHelpers.GetTenantRoleIdAsync(conn, Fixture.TenantId, "owner")), ("tenantId", Fixture.TenantId));
    }

    [Theory]
    [InlineData("100-120", "50", Mgdl, "")]
    [InlineData("100-120", "20", Mgdl, "")]
    [InlineData("100-120", "9", Mgdl, "")]
    [InlineData(null, "20", Mgdl, "")]
    [InlineData("0-0", "20", Mgdl, "")]
    [InlineData("6.1-6.1", "10 15", Mgdl, "Day target 6.1-6.1; Day sensitivity 10 15")]
    [InlineData("6.1-6.1", "54", Mgdl, "Day target 6.1-6.1")]
    [InlineData("0.5-22.2", "22.2", Mgdl, "Day target 0.5-22.2; Day sensitivity 22.2")]
    [InlineData("22.3-120", "22.2", Mgdl, "")]
    [InlineData("100-120", "3.5", Mgdl, "Day sensitivity 3.5")]
    [InlineData("100-120", "8.9", Mgdl, "Day sensitivity 8.9")]
    [InlineData("5.5-7", "3", Mmol, "")]
    [InlineData("5.5-7", "0.6", Mmol, "")]
    [InlineData(null, "0.6", Mmol, "Day sensitivity 11")]
    public async Task ListsWhatCanBeMmol_AndNothingElse(string? target, string sensitivity, string units, string expected)
    {
        await SyncAsync("a", 5, units, ("Day", target, sensitivity));

        (await ListedAsync()).Should().Be(expected);
    }

    [Fact]
    public async Task ASiteWithoutSettings_SeesNothing() => (await ListedAsync()).Should().BeEmpty();

    [Fact]
    public async Task OldSettingsInDoubt_AreNotListed_OnceTheNewestAreFine()
    {
        await SyncAsync("a", 5, Mgdl, ("Day", "6.1-6.1", "12"), ("Weekend", "6.1-6.1", "12"));
        await SyncAsync("b", 1, Mgdl, ("Day", "110-110", "50"));

        (await ListedAsync()).Should().BeEmpty("the newest settings hold no program named Weekend");
        await WithTenantScopeAsync(async services =>
        {
            var detector = services.GetRequiredService<IRawMmolProfileDetector>();
            (await detector.IsInDoubtAsync("Weekend")).Should().BeTrue("a copy of the old program would bring its values back");
            (await detector.IsInDoubtAsync("Day")).Should().BeFalse();
            return true;
        });
    }

    [Fact]
    public async Task ASensitivity_StaysListed_WhenOnlyTheTargetWasCorrectedSince()
    {
        await SyncAsync("a", 5, Mgdl, ("Day", "6.1-6.1", "12"));
        await SyncAsync("b", 1, Mgdl, ("Day", "110-110", "12"));

        (await ListedAsync()).Should().Be("Day sensitivity 12");
    }

    [Fact]
    public async Task WhatTheMigrationLeavesInDoubt_IsListed_AndWhatItConverts_IsNot()
    {
        await SyncAsync("a", 5, Mgdl, ("Day", "6.1-6.1", "10 15"));
        await ExecuteAsync("UPDATE sensitivity_schedules SET sys_updated_at = sys_created_at + interval '1 day'");
        await NpgsqlTestCommands.ExecuteAsync(Fixture.MigratorConnectionString, ConvertGlookoMmolProfiles.ConvertSql);
        (await ListedAsync()).Should().Be("Day target 6.1-6.1; Day sensitivity 10 15");

        await SyncAsync("b", 1, Mgdl, ("Day", "6.1-6.1", "3.5"));
        await NpgsqlTestCommands.ExecuteAsync(Fixture.MigratorConnectionString, ConvertGlookoMmolProfiles.ConvertSql);
        (await ListedAsync()).Should().BeEmpty();
    }

    /// <summary>The migration's SQL is fixed once it ran, so it cannot read the constants.</summary>
    [Fact]
    public void TheBand_IsTheOneTheMigrationConvertedBy()
    {
        ConvertGlookoMmolProfiles.ConvertSql.Should().Contain(
            string.Create(CultureInfo.InvariantCulture, $"BETWEEN {MmolTherapyBand.Lowest} AND {MmolTherapyBand.Highest}"));
        ConvertGlookoMmolProfiles.ConvertSql.Should().Contain(
            string.Create(CultureInfo.InvariantCulture, $"x.v >= {MmolTherapyBand.LowestMgdlSensitivity},"));
    }

    [Fact]
    public async Task TheseValuesAreRight_ChangesNoValue_AndHoldsForThem()
    {
        await SyncAsync("a", 5, Mgdl, ("Day", "6.1-6.1", "12"));
        var before = await StoredAsync();

        foreach (var item in await ItemsAsync())
            (await ConfirmAsync(item)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await ListedAsync()).Should().BeEmpty();
        (await StoredAsync()).Should().Be(before);

        await SyncAsync("a", 5, Mgdl, ("Day", "6.1-6.1", "12"));
        (await ListedAsync()).Should().BeEmpty("the app sent the same settings again");
        await SyncAsync("b", 1, Mgdl, ("Day", "6.1-6.1", "12"));
        (await ListedAsync()).Should().BeEmpty("the app sent the same values as a new version");
        await SyncAsync("b", 1, Mgdl, ("Day", "6.1-6.1", "13"));
        (await ListedAsync()).Should().Be("Day sensitivity 13", "the answer was for other values");
    }

    [Theory]
    [InlineData("mg/dl", 110, 126, 216)]
    [InlineData("mmol", 6.1, 7, 12)]
    public async Task ACorrection_IsTypedInTheReadersUnit_AndEndsTheDoubt(string units, double low, double high, double sensitivity)
    {
        await SyncAsync("a", 5, Mgdl, ("Day", "6.1-7", "12"));

        foreach (var item in await ItemsAsync())
            (await CorrectAsync(item, units, low, high, sensitivity)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await ListedAsync()).Should().BeEmpty();
        (await StoredAsync()).Should().Be("Day target 110-126; Day sensitivity 216");
    }

    [Fact]
    public async Task ACorrectionToALowSensitivity_IsNotAskedAboutAgain()
    {
        await SyncAsync("a", 5, Mgdl, ("Day", "6.1-7", "12"));

        foreach (var item in await ItemsAsync())
            (await CorrectAsync(item, "mg/dl", 110, 126, 14)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await ListedAsync()).Should().BeEmpty();
        (await StoredAsync()).Should().Be("Day target 110-126; Day sensitivity 14");
    }

    [Fact]
    public async Task ACorrectionThatTheAppWritesOver_IsAskedAboutAgain()
    {
        await SyncAsync("a", 5, Mgdl, ("Day", "6.1-7", "50"));
        await CorrectAsync((await ItemsAsync()).Single(), "mg/dl", 110, 126, 0);

        await SyncAsync("a", 5, Mgdl, ("Day", "6.1-7", "50"));

        (await ListedAsync()).Should().Be("Day target 6.1-7", "the wrong values are in use again");
    }

    [Fact]
    public async Task AnAnswerToValuesThatChangedSince_IsRefused_AndWritesNothing()
    {
        await SyncAsync("a", 5, Mgdl, ("Day", "6.1-6.1", "50"));
        var shown = (await ItemsAsync()).Single();
        await SyncAsync("a", 5, Mgdl, ("Day", "6.5-6.5", "50"));

        (await ConfirmAsync(shown)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await CorrectAsync(shown, "mg/dl", 110, 110, 0)).StatusCode.Should().Be(HttpStatusCode.Conflict);

        (await ListedAsync()).Should().Be("Day target 6.5-6.5");
    }

    [Fact]
    public async Task ACorrectionWithoutValues_IsRefused()
    {
        await SyncAsync("a", 5, Mgdl, ("Day", "6.1-6.1", "50"));
        var item = (await ItemsAsync()).Single();

        (await _owner.PostAsJsonAsync($"{List}/{item["id"]}/correct", new { revision = (string)item["revision"]!, glucoseUnits = "mg/dl" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await ListedAsync()).Should().Be("Day target 6.1-6.1");
    }

    [Fact]
    public async Task AnAnswerFromBeforeTheMark_StillHolds()
    {
        await SyncAsync("a", 5, Mgdl, ("Day", "110-110", "3.5"));
        await ExecuteAsync("""UPDATE therapy_settings SET additional_properties = '{"isfIsMgdl": true}'""");

        (await ListedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task TheLastAnswer_TakesTheNoticeOutOfTheOwnersBell()
    {
        await SyncAsync("a", 5, Mgdl, ("Day", "6.1-6.1", "12"));
        await using var scope = Fixture.Services.CreateAsyncScope();
        // A list of its own: the host's was read before this tenant was seeded.
        var tenants = ActivatorUtilities.CreateInstance<ActiveTenantSnapshot>(scope.ServiceProvider);
        await ActivatorUtilities.CreateInstance<RawMmolProfileNotifier>(Fixture.Services, tenants).NotifyAllAsync();
        (await NoticesAsync()).Should().Be(1);

        var items = await ItemsAsync();
        await ConfirmAsync(items[0]);
        (await NoticesAsync()).Should().Be(1, "one schedule is still in doubt");
        await ConfirmAsync(items[1]);

        (await NoticesAsync()).Should().Be(0);
    }

    [Fact]
    public async Task OnlyAPersonWhoMayChangeTherapySettings_SeesOrAnswers()
    {
        await SyncAsync("a", 5, Mgdl, ("Day", "6.1-6.1", "50"));
        var item = (await ItemsAsync()).Single();
        using var caretaker = await PersonAsync("Caretaker", Scope.TherapyReadWrite);
        using var viewer = await PersonAsync("Viewer", Scope.TherapyRead, Scope.GlucoseRead);
        using var share = await ShareAsync();

        (await caretaker.GetAsync(List)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await viewer.GetAsync("/api/v4/profile/summary")).StatusCode.Should().Be(HttpStatusCode.OK, "a viewer reads the profile");
        foreach (var reader in new[] { viewer, share })
        {
            (await reader.GetAsync(List)).StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized);
            (await reader.PostAsJsonAsync($"{List}/{item["id"]}/confirm", new { revision = (string)item["revision"]! }))
                .StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized);
        }

        (await ListedAsync()).Should().Be("Day target 6.1-6.1");
        (await _owner.DeleteAsync("/api/v4/share")).EnsureSuccessStatusCode();
    }

    private Task SyncAsync(string id, int daysAgo, string units, params (string Name, string? Target, string Sensitivity)[] programs)
    {
        static List<TimeValue> Blocks(IEnumerable<string> values) =>
            [.. values.Select((v, i) => new TimeValue { Time = $"{i * 6:00}:00", Value = double.Parse(v, CultureInfo.InvariantCulture) })];

        var start = DateTimeOffset.UtcNow.Date.AddDays(-daysAgo);
        var profile = new Profile
        {
            Id = $"glooko_{id}",
            DefaultProfile = "Day",
            StartDate = start.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            Mills = new DateTimeOffset(start, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            Units = units,
            IsExternallyManaged = true,
            Store = programs.ToDictionary(p => p.Name, p => new ProfileData
            {
                Units = units,
                Sens = Blocks(p.Sensitivity.Split(' ')),
                TargetLow = Blocks(p.Target is null ? [] : [p.Target.Split('-')[0]]),
                TargetHigh = Blocks(p.Target is null ? [] : [p.Target.Split('-')[1]]),
            }),
        };
        profile.PublishedBy(DataSources.GlookoConnector);
        return WithTenantScopeAsync(async services =>
        {
            (await services.GetRequiredService<IConnectorPublisher>().Metadata
                .PublishProfilesAsync([profile], DataSources.GlookoConnector, WriteOrigin.Live)).Should().BeTrue();
            return true;
        });
    }

    private async Task<List<JsonObject>> ItemsAsync() =>
        [.. (await _owner.GetFromJsonAsync<JsonArray>(List))!.Select(item => item!.AsObject())];

    private async Task<string> ListedAsync() => Describe(await ItemsAsync(), item => (string)item["kind"]! == "TargetRange");

    /// <summary>The newest version of both schedules, as <see cref="ListedAsync"/> writes them.</summary>
    private async Task<string> StoredAsync()
    {
        var summary = (await _owner.GetFromJsonAsync<JsonObject>("/api/v4/profile/summary"))!;
        return Describe([summary["targetRangeSchedules"]![0]!.AsObject()], _ => true) + "; "
            + Describe([summary["sensitivitySchedules"]![0]!.AsObject()], _ => false);
    }

    private static string Describe(IEnumerable<JsonObject> schedules, Func<JsonObject, bool> isTarget) => string.Join("; ", schedules
        .Select(s => $"{s["profileName"]} {(isTarget(s) ? "target" : "sensitivity")} " + string.Join(" ", s["entries"]!.AsArray()
            .Select(e => isTarget(s) ? $"{e!["low"]}-{e["high"]}" : $"{e!["value"]}"))));

    private Task<HttpResponseMessage> ConfirmAsync(JsonObject item) =>
        _owner.PostAsJsonAsync($"{List}/{item["id"]}/confirm", new { revision = (string)item["revision"]! });

    private Task<HttpResponseMessage> CorrectAsync(JsonObject item, string units, double low, double high, double sensitivity)
    {
        var target = (string)item["kind"]! == "TargetRange";
        return _owner.PostAsJsonAsync($"{List}/{item["id"]}/correct", new
        {
            revision = (string)item["revision"]!,
            glucoseUnits = units,
            targetRange = target ? new[] { new { time = "00:00", low, high } } : null,
            sensitivity = target ? null : new[] { new { time = "00:00", value = sensitivity } },
        });
    }

    private async Task<HttpClient> PersonAsync(string name, params string[] permissions)
    {
        await using var conn = await OpenPostgresAsync();
        var (subjectId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(
            conn, await AuthTestHelpers.GetTenantIdAsync(conn), name, permissions.Length == 0 ? null : permissions);
        return AuthTestHelpers.CreateBearerClient(Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId));
    }

    private async Task<HttpClient> ShareAsync()
    {
        using var rotate = await _owner.PostAsync("/api/v4/share/rotate", null);
        var url = (string)(await rotate.Content.ReadFromJsonAsync<JsonObject>())!["url"]!;
        (await _owner.PutAsJsonAsync("/api/v4/share/scopes", new { scopes = new[] { "glucose.read" } })).EnsureSuccessStatusCode();
        var share = Fixture.CreateApexClient();
        share.DefaultRequestHeaders.Host = new Uri(url).Authority;
        await Eventually.UntilAsync(
            "the share host to serve readings",
            async () => (await share.GetAsync("/api/v1/entries?count=1")).StatusCode == HttpStatusCode.OK);
        return share;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync($"{sql} WHERE tenant_id = '{Fixture.TenantId}'");
    }

    private async Task<long> NoticesAsync()
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.ScalarAsync<long>(
            "SELECT count(*) FROM in_app_notifications WHERE type = 'profile.raw_mmol_values' AND NOT is_archived");
    }
}
