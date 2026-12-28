using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.V4;

/// <summary>
/// <c>DELETE by-sync-id/own</c> takes back a client's own record and leaves the pump's copy of the
/// same dose counting, where <c>DELETE by-sync-id</c> takes both.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class WithdrawOwnRecordIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Boluses = "/api/v4/insulin/boluses";
    private const string Carbs = "/api/v4/nutrition/carbs";
    private const string BasalInjections = "/api/v4/insulin/basal-injections";
    private const string Client = "client-app";
    private const string Key = "provisional-1";
    private static readonly string OwnKey = $"dataSource={Client}&syncIdentifier={Key}";

    private static readonly DateTime At = DateTime.UtcNow.AddMinutes(-30);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_withdrawn_bolus_leaves_the_pumps_listed_and_on_board(bool clientIsPrimary)
    {
        var (own, pump) = await SeedBolusesAsync(clientIsPrimary);

        (await AuthenticatedClient.DeleteAsync($"{Boluses}/by-sync-id/own?{OwnKey}")).StatusCode
            .Should().Be(HttpStatusCode.NoContent);

        (await ListedAsync(Boluses)).Should().Equal(pump);
        (await InsulinReadForIobAsync()).Should().Equal(2.45);
        (await DeletedAsync(db => db.Boluses.IgnoreQueryFilters().Where(b => b.DeletedAt != null).Select(b => b.Id)))
            .Should().Equal(own);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Withdrawn_carbs_leave_the_pumps_listed(bool clientIsPrimary)
    {
        var own = new CarbIntakeEntity { Timestamp = At, Carbs = 30, DataSource = Client, SyncIdentifier = Key };
        var pump = new CarbIntakeEntity { Timestamp = At.AddSeconds(20), Carbs = 30, DataSource = DataSources.TConnectSyncConnector, LegacyId = "pump-carbs-1" };
        await SeedAsync(own, pump);
        await LinkAsync(RecordType.CarbIntake, clientIsPrimary ? own.Id : pump.Id, clientIsPrimary ? pump.Id : own.Id);

        (await AuthenticatedClient.DeleteAsync($"{Carbs}/by-sync-id/own?{OwnKey}")).StatusCode
            .Should().Be(HttpStatusCode.NoContent);

        (await ListedAsync(Carbs)).Should().Equal(pump.Id);
    }

    [Fact]
    public async Task The_plain_delete_still_takes_every_copy()
    {
        await SeedBolusesAsync(clientIsPrimary: false);

        (await AuthenticatedClient.DeleteAsync($"{Boluses}/by-sync-id?{OwnKey}")).StatusCode
            .Should().Be(HttpStatusCode.NoContent);

        (await ListedAsync(Boluses)).Should().BeEmpty();
        (await InsulinReadForIobAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_withdrawn_dose_without_another_copy_is_gone_and_an_upload_does_not_bring_it_back()
    {
        var dose = new { timestamp = At, insulin = 2.5, dataSource = Client, syncIdentifier = Key };
        (await AuthenticatedClient.PostAsJsonAsync(Boluses, dose)).StatusCode.Should().Be(HttpStatusCode.Created);

        (await AuthenticatedClient.DeleteAsync($"{Boluses}/by-sync-id/own?{OwnKey}")).StatusCode
            .Should().Be(HttpStatusCode.NoContent);
        (await ListedAsync(Boluses)).Should().BeEmpty();

        (await AuthenticatedClient.PostAsJsonAsync(Boluses, dose)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        await AuthenticatedClient.PostAsJsonAsync($"{Boluses}/bulk", new[] { dose });
        (await ListedAsync(Boluses)).Should().BeEmpty();
        (await AuthenticatedClient.DeleteAsync($"{Boluses}/by-sync-id/own?{OwnKey}")).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_pumps_copy_of_a_dose_withdrawn_before_it_arrived_still_counts()
    {
        (await AuthenticatedClient.PostAsJsonAsync(Boluses, new { timestamp = At, insulin = 2.5, dataSource = Client, syncIdentifier = Key }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        await AuthenticatedClient.DeleteAsync($"{Boluses}/by-sync-id/own?{OwnKey}");

        (await AuthenticatedClient.PostAsJsonAsync(Boluses, new { timestamp = At, insulin = 2.5, dataSource = "pump", syncIdentifier = "pump-1" }))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        (await ListedAsync(Boluses)).Should().ContainSingle();
        (await InsulinReadForIobAsync()).Should().Equal(2.5);
    }

    [Fact]
    public async Task A_withdrawal_takes_only_the_record_of_that_source()
    {
        var insulin = new BasalInjectionEntity { Timestamp = At, Units = 10, DataSource = Client, SyncIdentifier = Key };
        var other = new BasalInjectionEntity { Timestamp = At.AddHours(-1), Units = 11, DataSource = "other-app", SyncIdentifier = Key };
        await SeedAsync(insulin, other);

        (await AuthenticatedClient.DeleteAsync($"{BasalInjections}/by-sync-id/own?{OwnKey}")).StatusCode
            .Should().Be(HttpStatusCode.NoContent);

        (await ListedAsync(BasalInjections)).Should().Equal(other.Id);
    }

    [Theory]
    [InlineData(Boluses)]
    [InlineData(Carbs)]
    [InlineData(BasalInjections)]
    public async Task A_withdrawal_names_both_halves_of_the_key(string path)
    {
        (await AuthenticatedClient.DeleteAsync($"{path}/by-sync-id/own?dataSource={Client}&syncIdentifier=")).StatusCode
            .Should().Be(HttpStatusCode.BadRequest);
        (await AuthenticatedClient.DeleteAsync($"{path}/by-sync-id/own?{OwnKey}")).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
    }

    private async Task<(Guid Own, Guid Pump)> SeedBolusesAsync(bool clientIsPrimary)
    {
        var own = new BolusEntity { Timestamp = At, Insulin = 2.5, DataSource = Client, SyncIdentifier = Key };
        var pump = new BolusEntity { Timestamp = At.AddSeconds(20), Insulin = 2.45, DataSource = DataSources.TConnectSyncConnector, LegacyId = "pump-bolus-1" };
        await SeedAsync(own, pump);
        await LinkAsync(RecordType.Bolus, clientIsPrimary ? own.Id : pump.Id, clientIsPrimary ? pump.Id : own.Id);
        (await ListedAsync(Boluses)).Should().Equal(clientIsPrimary ? own.Id : pump.Id);
        return (own.Id, pump.Id);
    }

    private async Task SeedAsync<T>(params T[] rows) where T : class, IIdentified
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        foreach (var row in rows)
        {
            row.Id = Guid.CreateVersion7();
            db.Add(row);
        }

        await db.SaveChangesAsync();
    }

    private async Task LinkAsync(RecordType type, Guid primary, Guid copy)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        await DuplicateGroups.LinkAsync(db, type, primary, copy);
    }

    private async Task<List<Guid>> DeletedAsync(Func<Nocturne.Infrastructure.Data.NocturneDbContext, IQueryable<Guid>> read)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return await read(db).ToListAsync();
    }

    private async Task<List<Guid>> ListedAsync(string path)
    {
        var page = await AuthenticatedClient.GetFromJsonAsync<JsonElement>($"{path}?limit=50");
        return [.. page.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("id").GetGuid())];
    }

    private async Task<List<double>> InsulinReadForIobAsync()
    {
        using var scope = Fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(
            new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false));
        var reading = await scope.ServiceProvider.GetRequiredService<IIobCobReader>()
            .ReadTotalAsync(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), live: false);
        reading.InsulinInWindow.Should().Be(reading.Inputs.Boluses.Count > 0);
        return [.. reading.Inputs.Boluses.Select(b => b.Insulin)];
    }
}
