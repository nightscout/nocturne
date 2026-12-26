using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Xunit;

namespace Nocturne.API.Tests.Integration;

/// <summary>What Nightscout holds of a record Nocturne sent once an app or a connector takes it back, alone or while a send runs.</summary>
public abstract partial class WriteBackPulledRecordsNightscoutIntegrationTests<TNightscout>
{
    private static readonly IReadOnlyDictionary<string, Action<JsonObject>> Records = new Dictionary<string, Action<JsonObject>>
    {
        ["Carb Correction"] = d => d["carbs"] = 30,
        ["Temp Basal"] = d => (d["absolute"], d["duration"]) = (1.5, 30),
        ["Temporary Target"] = d => (d["targetTop"], d["targetBottom"], d["duration"]) = (140, 120, 60),
        ["Temporary Override"] = d => (d["reason"], d["duration"]) = ("Running", 60),
        ["Profile Switch"] = d => d["profile"] = "Default",
        ["Note"] = d => d["notes"] = "out for a walk",
        ["BG Check"] = d => (d["glucose"], d["glucoseType"], d["units"]) = (120, "Finger", "mg/dl"),
        ["Site Change"] = d => d["notes"] = "left side",
        ["Correction Bolus"] = d => d["insulin"] = 2,
    };

    private JsonObject RecordOf(string eventType, bool? isValid = null) => And(Dated(_at), d =>
    {
        (d["_id"], d["identifier"], d["app"], d["date"], d["eventType"]) =
            (_uploadId, _uploadId, OtherApp, _at.ToUnixTimeMilliseconds(), eventType);
        Records[eventType](d);
        if (isValid is not null)
            d["isValid"] = isValid;
    });

    /// <summary>An app takes the record back over v1's or v3's POST, or as the classic socket's <c>dbUpdate</c> does.</summary>
    private async Task TakeBackAsync(string over, JsonObject document)
    {
        if (over != "socket")
        {
            await UploadAsync(over, document);
            return;
        }

        (await WithTenantScopeAsync(services => services.GetRequiredService<ITreatmentService>()
            .TakeBackTreatmentAsync((string)document["_id"]!))).Should().BeTrue();
    }

    public static IEnumerable<object[]> ARecordTakenBack_LeavesNightscout_AndComesBackWhenItsAppSendsItAgain_Cases => Cross(
        ["Carb Correction", "Temp Basal", "Temporary Target", "Temporary Override", "Profile Switch", "Note", "BG Check", "Site Change"],
        ["v1 POST", "v1 PUT", "v3 POST", "socket"]);

    [Theory]
    [MemberData(nameof(ARecordTakenBack_LeavesNightscout_AndComesBackWhenItsAppSendsItAgain_Cases))]
    public async Task ARecordTakenBack_LeavesNightscout_AndComesBackWhenItsAppSendsItAgain(string eventType, string over)
    {
        await UploadAsync("v1 POST", RecordOf(eventType));
        (await TreatmentsUpstreamAsync()).Should().ContainSingle();

        await TakeBackAsync(over, RecordOf(eventType, isValid: false));

        (await StoredAsync(Treatments)).Should().BeEmpty();
        (await TreatmentsUpstreamAsync()).Should().BeEmpty();
        await SyncAsync();
        (await StoredAsync(Treatments)).Should().BeEmpty();

        // Over the socket the app says that its person deleted the record, which no upload brings back.
        await UploadAsync("v1 POST", RecordOf(eventType));
        (await TreatmentsUpstreamAsync()).Should().HaveCount(over == "socket" ? 0 : 1);
    }

    private Task ReportFromPumpAsync(string eventType) => WithTenantScopeAsync(async services =>
    {
        var at = _at.UtcDateTime.AddSeconds(5);
        switch (eventType)
        {
            case "Correction Bolus":
                await services.GetRequiredService<IBolusRepository>().CreateAsync(
                    new Bolus { Timestamp = at, Insulin = 2, LegacyId = "pump-copy", DataSource = Pump, Device = Pump }, WriteOrigin.Live);
                break;
            case "Carb Correction":
                await services.GetRequiredService<ICarbIntakeRepository>().CreateAsync(
                    new CarbIntake { Timestamp = at, Carbs = 30, LegacyId = "pump-copy", DataSource = Pump, Device = Pump }, WriteOrigin.Live);
                break;
            default:
                await services.GetRequiredService<ITempBasalRepository>().CreateAsync(
                    new TempBasal
                    {
                        StartTimestamp = at,
                        EndTimestamp = at.AddMinutes(30),
                        Rate = 1.5,
                        Origin = TempBasalOrigin.Algorithm,
                        LegacyId = "pump-copy",
                        DataSource = Pump,
                        Device = Pump,
                    }, WriteOrigin.Live);
                break;
        }

        return true;
    });

    public static IEnumerable<object[]> ARecordTakenBackThatAPumpStillReports_StaysInNightscout_Cases => Cross(
        ["Correction Bolus", "Carb Correction", "Temp Basal"],
        ["v1 POST", "socket"]);

    [Theory]
    [MemberData(nameof(ARecordTakenBackThatAPumpStillReports_StaysInNightscout_Cases))]
    public async Task ARecordTakenBackThatAPumpStillReports_StaysInNightscout(string eventType, string over)
    {
        await UploadAsync("v1 POST", RecordOf(eventType));
        await ReportFromPumpAsync(eventType);
        (await StoredAsync(Treatments)).Should().ContainSingle();

        await TakeBackAsync(over, RecordOf(eventType, isValid: false));

        (await StoredAsync(Treatments)).Should().ContainSingle();
        (await TreatmentsUpstreamAsync()).Should().ContainSingle();
        await SyncAsync();
        (await StoredAsync(Treatments)).Should().ContainSingle();
    }

    [Theory]
    [InlineData("v1 POST")]
    [InlineData("socket")]
    public async Task CarbsOfTheirOwnIdTakenBackFromAMeal_LeaveItsBolusAloneInNightscout(string over)
    {
        await CreateV4Async(Boluses, BolusOf(2));
        var group = Guid.Parse((string)(await OneV4Async(Boluses))["correlationId"]!);
        await WithTenantScopeAsync(services => services.GetRequiredService<ICarbIntakeRepository>().CreateAsync(
            new CarbIntake { Timestamp = _at.UtcDateTime, Carbs = 30, LegacyId = _uploadId, CorrelationId = group, DataSource = OtherApp },
            WriteOrigin.Live));
        await EditAsync(Treatments, 3);
        (await HeldAsync()).Should().Equal((3, 30));

        await TakeBackAsync(over, RecordOf("Carb Correction", isValid: false));

        (await HeldAsync()).Should().Equal((3, 0));
    }

    public static IEnumerable<object[]> TheDocumentThatStayedForAPumpsDose_FollowsIt_Cases => Cross(
        ["v1 POST", "socket"],
        ["deleted v1", "deleted v4", "edited v1", "edited v4", "corrected by its connector", "deleted by its connector"]);

    /// <summary>The app's document stayed since the pump still reported the dose, so it is the pump's dose from then on.</summary>
    [Theory]
    [MemberData(nameof(TheDocumentThatStayedForAPumpsDose_FollowsIt_Cases))]
    public async Task TheDocumentThatStayedForAPumpsDose_FollowsIt(string over, string then)
    {
        await UploadAsync("v1 POST", Uploaded(2));
        await ReportFromPumpAsync(2);
        await TakeBackAsync(over, Uploaded(2, isValid: false));
        (await HeldAsync()).Should().Equal((2, 0));
        var row = (string)(await OneV4Async(Boluses))["id"]!;

        switch (then)
        {
            case "deleted v1":
                await DeleteTheOneStoredAsync(Treatments);
                break;
            case "deleted v4":
                await DeleteAsync($"/api/v4/{Boluses}/{row}");
                break;
            case "edited v1":
                await EditAsync(Treatments, 3);
                break;
            case "edited v4":
                await V4Async(HttpMethod.Put, $"{Boluses}/{row}", BolusOf(3));
                break;
            case "corrected by its connector":
                (await PublishingAsync(p => p.Treatments.ReplaceChangedBolusesAsync(
                    [new(["pump-copy"], 2, new Bolus { Timestamp = _at.UtcDateTime.AddSeconds(5), Insulin = 3, SyncIdentifier = "pump-copy-3", DataSource = Pump, Device = Pump })],
                    Pump, WriteOrigin.Live))).Should().Be(1);
                break;
            default:
                (await PublishingAsync(p => p.Treatments.DeleteBolusesAsync(Pump, new HashSet<string> { "pump-copy" }))).Should().Be(1);
                break;
        }

        if (then.StartsWith("deleted", StringComparison.Ordinal))
        {
            (await HeldAsync()).Should().BeEmpty();
            return;
        }

        (await HeldAsync()).Should().Equal((3, 0));
        await SyncAsync();
        (await HeldAsync()).Should().Equal((3, 0));
        DoseOf(await OneServedAsync()).Should().Be((3, 0));

        await DeleteTheOneStoredAsync(Treatments);
        (await HeldAsync()).Should().BeEmpty();
    }

    private async Task<T> PublishingAsync<T>(Func<IConnectorPublisher, Task<T>> publish)
    {
        await using var scope = OpenScope();
        return await publish(scope.ServiceProvider.GetRequiredService<IConnectorPublisher>());
    }

    /// <summary>Runs <paramref name="act"/> as the first write of a send reaches Nightscout.</summary>
    private void DuringTheNextSend(Func<Task> act)
    {
        var due = 1;
        _upstream.WhileWriting = async write =>
        {
            if (write.Method != "DELETE" && Interlocked.Exchange(ref due, 0) == 1)
                await act();
        };
    }

    private Task DeleteByConnectorAsync() => PublishingAsync(p => p.Treatments.DeleteTreatmentsAsync(OtherApp, new HashSet<string> { _uploadId }));

    private async Task SetSourceOfAllAsync(string source)
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        await db.Boluses.ExecuteUpdateAsync(u => u.SetProperty(b => b.DataSource, source));
        await db.CarbIntakes.ExecuteUpdateAsync(u => u.SetProperty(c => c.DataSource, source));
        await db.TempBasals.ExecuteUpdateAsync(u => u.SetProperty(t => t.DataSource, source));
        await db.StateSpans.ExecuteUpdateAsync(u => u.SetProperty(s => s.Source, source));
    }

    public static IEnumerable<object[]> ADoseTakenBackDuringItsSend_LeavesNoCopyInNightscout_Cases => Cross(
        [true, false],
        ["v1", "v3"],
        ["upload", "socket", "connector"]);

    [Theory]
    [MemberData(nameof(ADoseTakenBackDuringItsSend_LeavesNoCopyInNightscout_Cases))]
    public async Task ADoseTakenBackDuringItsSend_LeavesNoCopyInNightscout(bool firstUpload, string version, string takenBackBy)
    {
        JsonObject Dose(double units) => version == "v3" ? Without(Uploaded(units), "_id") : Uploaded(units);
        Task SendDoseAsync(double units) => SendAsync(
            AuthenticatedClient, version == "v3" && !firstUpload ? HttpMethod.Put : HttpMethod.Post,
            version == "v3" && !firstUpload ? $"/api/v3/treatments/{_uploadId}" : $"/api/{version}/treatments",
            version == "v3" ? Dose(units) : new JsonArray(Dose(units)));
        if (!firstUpload)
            await UploadAsync("v1 POST", Uploaded(2));
        DuringTheNextSend(async () =>
        {
            if (takenBackBy == "connector")
            {
                await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
                    await db.Boluses.ExecuteUpdateAsync(u => u.SetProperty(b => b.DataSource, OtherApp));
                await DeleteByConnectorAsync();
            }
            else
            {
                await TakeBackAsync(takenBackBy == "socket" ? "socket" : "v1 POST", Uploaded(2, isValid: false));
            }
        });

        await SendDoseAsync(3);

        (await StoredAsync(Treatments)).Should().BeEmpty();
        (await HeldAsync()).Should().BeEmpty();
    }

    /// <summary>The app sends the dose again as the removal of its document reaches Nightscout, which then takes the new one.</summary>
    [Theory]
    [InlineData("Correction Bolus")]
    [InlineData("Carb Correction")]
    [InlineData("Temporary Target")]
    public async Task ARecordTakenBackAndSentAgainAtOnce_StaysInNightscout(string eventType)
    {
        await UploadAsync("v1 POST", RecordOf(eventType));
        var due = 1;
        _upstream.WhileWriting = async write =>
        {
            if (write.Method == "DELETE" && Interlocked.Exchange(ref due, 0) == 1)
                await UploadAsync("v1 POST", RecordOf(eventType));
        };

        await UploadAsync("v1 POST", RecordOf(eventType, isValid: false));

        due.Should().Be(0);
        (await StoredAsync(Treatments)).Should().ContainSingle();
        (await TreatmentsUpstreamAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task APartAnEditDropsDuringASend_DoesNotRemoveWhatIsLeft()
    {
        await UploadAsync("v1 POST", Uploaded(2, carbs: 30));
        DuringTheNextSend(() => UploadAsync("v1 PUT", Uploaded(4)));

        await UploadAsync("v1 PUT", Uploaded(3, carbs: 30));

        DoseOf(await OneServedAsync()).Should().Be((4, 0));
        (await HeldAsync()).Should().Equal((4, 0));
    }

    public static IEnumerable<object[]> ARecordAConnectorDeletes_LeavesNightscout_Cases => Cross(
        ["Correction Bolus", "Carb Correction", "Temp Basal", "Temporary Target"],
        [true, false],
        [true, false]);

    [Theory]
    [MemberData(nameof(ARecordAConnectorDeletes_LeavesNightscout_Cases))]
    public async Task ARecordAConnectorDeletes_LeavesNightscout(string eventType, bool removalRefused, bool changedThere)
    {
        await UploadAsync("v1 POST", RecordOf(eventType));
        await SetSourceOfAllAsync(Pump);
        if (removalRefused)
            _upstream.Refuses = write => write.Method == "DELETE";

        (await PublishingAsync(p => eventType switch
        {
            "Correction Bolus" => p.Treatments.DeleteBolusesAsync(Pump, new HashSet<string> { _uploadId }),
            "Temp Basal" => p.Treatments.DeleteTempBasalsAsync(Pump, new HashSet<string> { _uploadId }),
            _ => p.Treatments.DeleteTreatmentsAsync(Pump, new HashSet<string> { _uploadId }),
        })).Should().Be(1);

        _upstream.Refuses = null;
        (await TreatmentsUpstreamAsync()).Should().HaveCount(removalRefused ? 1 : 0);
        if (removalRefused && changedThere)
        {
            var held = And(await TreatmentUpstreamAsync(), d => d["notes"] = "changed in Nightscout");
            await PullAsync(Treatments, [held]);
            (await StoredAsync(Treatments)).Should().ContainSingle("a person's change there is stored");
            return;
        }

        await SyncAsync();
        (await StoredAsync(Treatments)).Should().BeEmpty("the document is what Nocturne had sent");

        await UploadAsync("v1 POST", RecordOf(eventType));
        (await StoredAsync(Treatments)).Should().ContainSingle();
        (await TreatmentsUpstreamAsync()).Should().ContainSingle();
    }

    [Theory]
    [InlineData("v1 POST")]
    [InlineData("socket")]
    public async Task ADoseAPumpReports_TakenBackDuringItsSend_StaysInNightscoutUntilThePumpsGoes(string over)
    {
        DuringTheNextSend(async () =>
        {
            await ReportFromPumpAsync(2);
            await TakeBackAsync(over, Uploaded(2, isValid: false));
        });

        await UploadAsync("v1 POST", Uploaded(2));

        (await HeldAsync()).Should().Equal((2, 0));
        await DeleteTheOneStoredAsync(Treatments);
        (await HeldAsync()).Should().BeEmpty();
    }

    /// <summary>A source can give a bolus and its carbs one id, and delete the bolus alone.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABolusAConnectorDeletes_LeavesNightscout_AndTheCarbsOfItsIdStay(bool carbsEditedToo)
    {
        await using (var scope = OpenScope())
        {
            var treatments = scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Treatments;
            (await treatments.PublishBolusesAsync(
                [new Bolus { Timestamp = _at.UtcDateTime, Insulin = 4, DataSource = Pump, LegacyId = "event-1" }], Pump, WriteOrigin.Live)).Should().BeTrue();
            (await treatments.PublishCarbIntakesAsync(
                [new CarbIntake { Timestamp = _at.UtcDateTime, Carbs = 40, DataSource = Pump, LegacyId = "event-1" }], Pump, WriteOrigin.Live)).Should().BeTrue();
        }

        await V4Async(HttpMethod.Put, $"{Boluses}/{(string)(await OneV4Async(Boluses))["id"]!}", BolusOf(5));
        if (carbsEditedToo)
            await V4Async(HttpMethod.Put, $"nutrition/carbs/{(string)(await OneV4Async("nutrition/carbs"))["id"]!}", CarbsOf(42));
        (await HeldAsync()).Sum(dose => dose.Insulin).Should().Be(5);

        (await PublishingAsync(p => p.Treatments.DeleteBolusesAsync(Pump, new HashSet<string> { "event-1" }))).Should().Be(1);

        (await HeldAsync()).Should().Equal(carbsEditedToo ? [(0d, 42d)] : Array.Empty<(double, double)>());
        DoseOf(await OneServedAsync()).Should().Be((0, carbsEditedToo ? 42 : 40));
    }

    [Fact]
    public async Task ADoseItsSourceWithdraws_LeavesNightscout()
    {
        await WithTenantScopeAsync(services => services.GetRequiredService<IBolusRepository>().CreateAsync(
            new Bolus { Timestamp = _at.UtcDateTime, Insulin = 2, LegacyId = "dose", SyncIdentifier = "dose", DataSource = Pump, Device = Pump }, WriteOrigin.Live));
        await V4Async(HttpMethod.Put, $"{Boluses}/{(string)(await OneV4Async(Boluses))["id"]!}", BolusOf(3));
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            await db.Boluses.ExecuteUpdateAsync(u => u.SetProperty(b => b.EditedFields, (string[]?)null));
        (await HeldAsync()).Should().Equal((3, 0));

        (await PublishingAsync(p => p.Treatments.WithdrawTreatmentsAsync(SyncDataType.Boluses, Pump, new HashSet<string> { "dose" }))).Should().Be(1);

        (await HeldAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task TheSurplusCarbsOfAMealAConnectorReports_LeaveNightscout()
    {
        CarbIntake Carbs(string id, double grams) => new()
        {
            Timestamp = _at.UtcDateTime,
            Carbs = grams,
            LegacyId = id,
            SyncIdentifier = id,
            DataSource = Pump,
            Device = Pump,
        };
        MealEntry entry = new("meal", 25, Deleted: false, [new MealBolus("bolus-1", NamesCarbs: true, Deleted: false)]);
        await WithTenantScopeAsync(services => services.GetRequiredService<ICarbIntakeRepository>().CreateAsync(Carbs("meal", 25), WriteOrigin.Live));
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            var row = await db.CarbIntakes.Select(c => c.Id).SingleAsync();
            await V4Async(HttpMethod.Put, $"nutrition/carbs/{row}", CarbsOf(26));
            await db.CarbIntakes.ExecuteUpdateAsync(u => u.SetProperty(c => c.EditedFields, (string[]?)null));
        }

        (await HeldAsync()).Should().Equal((0, 26));

        (await PublishingAsync(p => p.Treatments.PublishMealCarbsAsync([Carbs("bolus-1", 30)], [entry], Pump, WriteOrigin.Live))).Should().BeTrue();

        (await HeldAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("moved")]
    public async Task ASendOfAMemberLimitedToTheLastDay_ThatAnotherPersonOverlaps_LeavesNightscoutWithWhatIsStored(string by)
    {
        using var limited = await CreateHistoryClampedClientAsync();
        var before = _at.AddHours(-30);
        DuringTheNextSend(async () =>
        {
            if (by == "deleted")
            {
                await DeleteTheOneStoredAsync(Treatments);
                return;
            }

            var row = (string)(await OneV4Async(Boluses))["id"]!;
            await V4Async(HttpMethod.Put, $"{Boluses}/{row}", And(BolusOf(4), d => d["timestamp"] = Iso(before)));
        });

        using var response = await limited.PostAsJsonAsync("/api/v1/treatments", new JsonArray(Uploaded(2)));
        var answer = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(answer);

        answer.Should().NotContain(Iso(before)[..13], "the answer is of what the member sent");
        if (by == "deleted")
        {
            (await HeldAsync()).Should().BeEmpty();
            return;
        }

        var held = await TreatmentUpstreamAsync();
        DoseOf(held).Should().Be((4, 0));
        DateTimeOffset.Parse((string)held["created_at"]!, System.Globalization.CultureInfo.InvariantCulture).Should().Be(before);
    }
}
