using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A person deletes a record that Nightscout had itself. An edit Nightscout accepted made its document one Nocturne
/// wrote, which goes with the record; one Nocturne never wrote onto stays.
/// </summary>
public abstract partial class WriteBackPulledRecordsNightscoutIntegrationTests<TNightscout>
{
    public static IEnumerable<object[]> ADeleteOfAPulledRecord_RemovesItsDocument_OnlyOnceAnEditWasAccepted_Cases => Cross(
        ["sgv", "treatment", "target", "activity", "heart rate", "steps", "sleep"],
        ["accepted", "accepted, then changed there", "refused", "only there", "none"]);

    /// <summary>What the edit was, and whether the document goes with the record then.</summary>
    [Theory]
    [MemberData(nameof(ADeleteOfAPulledRecord_RemovesItsDocument_OnlyOnceAnEditWasAccepted_Cases))]
    public async Task ADeleteOfAPulledRecord_RemovesItsDocument_OnlyOnceAnEditWasAccepted(string name, string edit)
    {
        var kind = Kinds[name];
        await WriteUpstreamAsync(kind, kind.Document(_at, 40));
        await SyncAsync();
        switch (edit)
        {
            case "accepted":
                await EditAsync(kind, 45);
                break;
            case "accepted, then changed there":
                await EditAsync(kind, 45);
                await ChangeUpstreamAsync(kind, 50);
                await SyncAsync();
                break;
            case "refused":
                _upstream.Refuses = _ => true;
                await EditAsync(kind, 45);
                _upstream.Refuses = null;
                break;
            case "only there":
                await ChangeUpstreamAsync(kind, 50);
                await SyncAsync();
                break;
        }

        await DeleteTheOneStoredAsync(kind);

        (await UpstreamAsync(kind)).Should().HaveCount(edit.StartsWith("accepted", StringComparison.Ordinal) ? 0 : 1);
    }

    public static IEnumerable<object[]> ADoseAPumpReportsToo_LeavesNightscout_WhenItIsDeletedAfterAnEdit_Cases => Cross(
        [true, false],
        ["v1", "v3", "v4"],
        [true, false]);

    [Theory]
    [MemberData(nameof(ADoseAPumpReportsToo_LeavesNightscout_WhenItIsDeletedAfterAnEdit_Cases))]
    public async Task ADoseAPumpReportsToo_LeavesNightscout_WhenItIsDeletedAfterAnEdit(bool pulledFirst, string api, bool withIdentifier)
    {
        if (!pulledFirst)
            await ReportFromPumpAsync(2.5);
        await WriteUpstreamAsync(Treatments, And(Treatments.Document(_at, 2.5), d =>
        {
            if (withIdentifier)
                d["identifier"] = "other-app-7";
        }));
        await SyncAsync();
        if (pulledFirst)
            await ReportFromPumpAsync(2.5);
        await EditAsync(Treatments, 3);
        (await HeldAsync()).Should().Equal((3, 0));

        await DeleteTheOneStoredAsync(Treatments, api);

        (await HeldAsync()).Should().BeEmpty();
        await SyncAsync();
        (await StoredAsync(Treatments)).Should().BeEmpty();
    }

    /// <summary>A v4 edit marks every row of the dose as sent, and only one document took it.</summary>
    [Theory]
    [InlineData("v1")]
    [InlineData("v4")]
    public async Task ASecondPulledCopyThatWasNeverWrittenOnto_KeepsItsDocument(string editedOver)
    {
        await WriteUpstreamAsync(Treatments, Treatments.Document(_at, 2.5));
        await SyncAsync();
        await ReportFromPumpAsync(2.5);
        // A dose joins no copy of its own source, so the first is one an import brought.
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            await db.Boluses.Where(b => b.DataSource == DataSources.NightscoutConnector)
                .ExecuteUpdateAsync(u => u.SetProperty(b => b.DataSource, DataSources.NightscoutApiImport));
            await db.LinkedRecords.Where(l => l.DataSource == DataSources.NightscoutConnector)
                .ExecuteUpdateAsync(u => u.SetProperty(l => l.DataSource, DataSources.NightscoutApiImport));
        }

        await WriteUpstreamAsync(Treatments, And(Treatments.Document(_at.AddSeconds(8), 2.5), d => d["enteredBy"] = "third-app"));
        await SyncAsync();
        (await StoredAsync(Treatments)).Should().ContainSingle();
        if (editedOver == "v1")
        {
            await EditAsync(Treatments, 3);
        }
        else
        {
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            var row = await db.Boluses.Where(b => !b.IsDuplicate).Select(b => b.Id).SingleAsync();
            await V4Async(HttpMethod.Put, $"{Boluses}/{row}", BolusOf(3));
        }

        (await HeldAsync()).Should().BeEquivalentTo([(3d, 0d), (2.5d, 0d)]);

        await DeleteTheOneStoredAsync(Treatments);

        (await HeldAsync()).Should().Equal((2.5, 0));
    }

    [Theory]
    [InlineData(DataSources.NightscoutApiImport, 0)]
    [InlineData(DataSources.MongoDbImport, 0)]
    [InlineData("other-app", 1)]
    public async Task AnImportedRecordEditedHere_LosesItsDocument_UnlessItKeptItsAppsSource(string source, int left)
    {
        await WriteUpstreamAsync(Treatments, Treatments.Document(_at, 2.5));
        await SyncAsync();
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            await db.Boluses.ExecuteUpdateAsync(u => u.SetProperty(b => b.DataSource, source));
        await EditAsync(Treatments, 3);
        (await HeldAsync()).Should().Equal((3, 0));

        await DeleteTheOneStoredAsync(Treatments);

        (await HeldAsync()).Should().HaveCount(left);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEditedPulledRecord_KeepsItsDocument_WhenItsDeleteIsNotSent(bool inBulk)
    {
        await WriteUpstreamAsync(Treatments, Treatments.Document(_at, 2.5));
        await SyncAsync();
        await EditAsync(Treatments, 3);
        if (inBulk)
        {
            await DeleteAsync($"/api/v1/treatments?find[eventType]=Correction%20Bolus&find[created_at][$gte]={Iso(_at.AddHours(-1))}");
        }
        else
        {
            await using (var scope = OpenScope())
            {
                await scope.ServiceProvider.GetRequiredService<IConnectorConfigurationService>().SaveConfigurationAsync(
                    Connector, System.Text.Json.JsonSerializer.SerializeToDocument(new { enabled = true, url = _upstream.Url, writeBackEnabled = false }));
            }

            await DeleteTheOneStoredAsync(Treatments);
        }

        (await StoredAsync(Treatments)).Should().BeEmpty();
        (await HeldAsync()).Should().Equal((3, 0));
    }

    public static IEnumerable<object[]> AnEditOfAPulledTreatmentThatADeleteOvertakes_Cases => Cross(
        ["v1", "v4"],
        ["v1", "v3", "v4", "bulk", "bulk by time"],
        [true, false]);

    /// <summary>A bulk delete is not sent, so what another app stored stays, as it does when the delete comes after the edit.</summary>
    [Theory]
    [MemberData(nameof(AnEditOfAPulledTreatmentThatADeleteOvertakes_Cases))]
    public async Task AnEditOfAPulledTreatmentThatADeleteOvertakes_LeavesTheOriginalOnlyWhenThatDeleteIsLocal(
        string edit, string deletedBy, bool meal)
    {
        await WriteUpstreamAsync(Treatments, And(Dated(_at), d =>
        {
            d["eventType"] = meal ? "Meal Bolus" : "Correction Bolus";
            d["insulin"] = 2;
            if (meal)
                d["carbs"] = 30;
        }));
        await SyncAsync();
        var bolus = await OneV4Async(Boluses);
        var delete = Task.CompletedTask;
        WhileFirstWriting(async () =>
        {
            delete = DeleteAsThatAsync();
            // The removal of a V4 delete waits for the send of a V4 edit.
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            while (!delete.IsCompleted && await db.Boluses.AnyAsync())
                await Task.Delay(20);
        });

        if (edit == "v1")
            await EditAsync(Treatments, 3);
        else
            await V4Async(HttpMethod.Put, $"{Boluses}/{(string)bolus["id"]!}", BolusOf(3, (Guid?)bolus["correlationId"]));
        await delete;

        var left = await StoredAsync(Treatments);
        if (deletedBy == "v4" && meal)
        {
            DoseOf(left.Should().ContainSingle().Subject).Should().Be((0, 30));
            (await HeldAsync()).Should().Equal((0, 30));
            return;
        }

        left.Should().BeEmpty();
        (await HeldAsync()).Should().Equal(deletedBy.StartsWith("bulk", StringComparison.Ordinal) ? [(3d, meal ? 30d : 0d)] : []);

        Task DeleteAsThatAsync() => deletedBy switch
        {
            "v4" => DeleteAsync($"/api/v4/{Boluses}/{(string)bolus["id"]!}"),
            "bulk" => DeleteAsync($"/api/v1/treatments?find[eventType]={(meal ? "Meal" : "Correction")}%20Bolus&find[created_at][$gte]={Iso(_at.AddHours(-1))}"),
            "bulk by time" => DeleteAsync($"/api/v1/treatments?find[created_at][$gte]={Iso(_at.AddHours(-1))}"),
            _ => DeleteTheOneStoredAsync(Treatments, deletedBy),
        };
    }

    /// <summary>The first edit reaches Nightscout last, and brings the meal back there.</summary>
    [Theory]
    [InlineData("v1", "PUT")]
    [InlineData("v1", "POST")]
    [InlineData("v4", "PUT")]
    public async Task AnEditOfAPulledMeal_ThatLosesItsCarbsAndIsThenDeletedMeanwhile_LeavesNothingInNightscout(string edit, string carbsTakenOutBy)
    {
        await WriteUpstreamAsync(Treatments, And(Dated(_at), d =>
        {
            d["eventType"] = "Meal Bolus";
            d["insulin"] = 2;
            d["carbs"] = 30;
        }));
        await SyncAsync();
        await EditAsync(Treatments, 2.5);
        var bolus = await OneV4Async(Boluses);
        WhileFirstWriting(async () =>
        {
            var withoutCarbs = (await StoredAsync(Treatments)).Single();
            withoutCarbs["carbs"] = null;
            withoutCarbs["eventType"] = "Correction Bolus";
            await SendAsync(AuthenticatedClient, new HttpMethod(carbsTakenOutBy), "/api/v1/treatments", withoutCarbs);
            DoseOf((await StoredAsync(Treatments)).Single()).Should().Be((3, 0));
            await DeleteTheOneStoredAsync(Treatments);
        });

        if (edit == "v1")
            await EditAsync(Treatments, 3);
        else
            await V4Async(HttpMethod.Put, $"{Boluses}/{(string)bolus["id"]!}", BolusOf(3, (Guid?)bolus["correlationId"]));

        (await StoredAsync(Treatments)).Should().BeEmpty();
        (await HeldAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task TheCarbsOfAnEditedPulledMeal_DeletedAlone_LeaveItsBolusInNightscout()
    {
        await WriteUpstreamAsync(Treatments, And(Dated(_at), d =>
        {
            d["eventType"] = "Meal Bolus";
            d["insulin"] = 2;
            d["carbs"] = 30;
        }));
        await SyncAsync();
        await EditAsync(Treatments, 3);
        (await HeldAsync()).Should().Equal((3, 30));
        var carbs = (string)(await OneV4Async(Carbs))["id"]!;

        await DeleteAsync($"/api/v4/{Carbs}/{carbs}");
        (await HeldAsync()).Should().Equal((3, 0));

        await DeleteTheOneStoredAsync(Treatments);
        (await HeldAsync()).Should().BeEmpty();
    }

    /// <summary>The document held the carbs a person added to the bolus, which get one of their own.</summary>
    [Fact]
    public async Task APulledBolusDeletedFromAMeal_LeavesTheAddedCarbsAloneInNightscout()
    {
        await WriteUpstreamAsync(Treatments, Treatments.Document(_at, 2));
        await SyncAsync();
        var group = Guid.Parse((string)(await OneV4Async(Boluses))["correlationId"]!);
        await CreateV4Async(Carbs, CarbsOf(30, group));
        (await HeldAsync()).Should().Equal((2, 30));
        var bolus = (string)(await OneV4Async(Boluses))["id"]!;

        await DeleteAsync($"/api/v4/{Boluses}/{bolus}");

        (await HeldAsync()).Should().Equal((0, 30));
        await AssertPullsBackAsEchoAsync();
    }
}
