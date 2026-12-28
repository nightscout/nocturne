using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.WriteBack;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Health;
using Xunit;

namespace Nocturne.API.Tests.Integration;

public abstract partial class WriteBackPulledRecordsNightscoutIntegrationTests<TNightscout>
{
    /// <summary>The kinds a delete of a created record removes upstream, one of each path a document takes.</summary>
    public static TheoryData<string> Overlapped =>
        typeof(TNightscout) == typeof(OldestWriteBackNightscout)
            // Up to 15.0.6 no PUT or DELETE reaches an activity created there.
            ? ["sgv", "mbg", "device status", "food", "profile"]
            : ["sgv", "mbg", "cal", "activity", "heart rate", "sleep", "device status", "food", "profile"];

    /// <summary>The later edit is answered while the earlier one's document is still on its way to Nightscout.</summary>
    [Theory]
    [MemberData(nameof(Overlapped))]
    public async Task AnEditThatALaterEditOvertakes_LeavesTheLaterOneInNightscout(string name)
    {
        var kind = Kinds[name];
        await CreateHereAsync(kind);
        WhileFirstWriting(() => EditAsync(kind, 50));

        await EditAsync(kind, 45);

        (await OneStoredAsync(kind)).Should().Be(50);
        (await OneUpstreamAsync(kind)).Should().Be(50);
    }

    /// <summary>The delete has removed the copy when the edit's document reaches Nightscout.</summary>
    [Theory]
    [MemberData(nameof(Overlapped))]
    public async Task AnEditThatADeleteOvertakes_LeavesNothingInNightscout(string name)
    {
        var kind = Kinds[name];
        await CreateHereAsync(kind);
        var id = (string)(await StoredAsync(kind)).Single()["_id"]!;
        WhileFirstWriting(() => DeleteAsync($"/api/v1/{kind.Collection}/{id}"));

        await EditAsync(kind, 45);

        (await StoredAsync(kind)).Should().BeEmpty();
        (await UpstreamAsync(kind)).Should().BeEmpty();
    }

    /// <summary>The delete finds no proof that Nightscout holds the record, since its first send is still on its way there.</summary>
    [Theory]
    [MemberData(nameof(Overlapped))]
    public async Task ACreateThatADeleteOvertakes_LeavesNothingInNightscout(string name)
    {
        var kind = Kinds[name];
        WhileFirstWriting(async () => await DeleteAsync($"/api/v1/{kind.Collection}/{(string)(await StoredAsync(kind)).Single()["_id"]!}"));

        await CreateAsync(kind);

        (await StoredAsync(kind)).Should().BeEmpty();
        (await UpstreamAsync(kind)).Should().BeEmpty();
    }

    /// <summary>
    /// Nightscout accepts the first send of the record while the delete is not committed, or before a send can find that it
    /// is. The delete has asked before it which record it takes.
    /// </summary>
    [Theory]
    [MemberData(nameof(KeyedOverlapped))]
    public async Task ADeleteDuringWhichTheFirstSendIsAccepted_LeavesNothingInNightscout(string name, bool committed)
    {
        var kind = Kinds[name];
        _upstream.Refuses = _ => true;
        await CreateAsync(kind);
        _upstream.Refuses = null;
        Fixture.Services.GetRequiredService<NightscoutCircuitBreaker>().RecordSuccess(Fixture.TenantId);
        var id = (string)(await StoredAsync(kind)).Single()["_id"]!;

        await using var deleting = OpenScope();
        await using var sending = OpenScope();
        await (kind.Collection == "entries"
            ? RunAsync((await sending.ServiceProvider.GetRequiredService<IEntryService>().GetEntryByIdAsync(id))!)
            : RunAsync((await sending.ServiceProvider.GetRequiredService<IActivityService>().GetStoredActivitiesAsync(id)).Single()));

        (await UpstreamAsync(kind)).Should().BeEmpty();

        async Task RunAsync<T>(T record) where T : class
        {
            Task SendAsync() => sending.ServiceProvider.GetRequiredService<OverlappedWriteBack<T>>().OnCreatedAsync([record]);
            await deleting.ServiceProvider.GetRequiredService<IUpstreamDeletion<T>>().DeletingAsync([id], async () =>
            {
                if (!committed)
                    await SendAsync();
                var deleted = await DeleteRowsAsync();
                if (committed)
                    await SendAsync();
                (await UpstreamAsync(kind)).Should().ContainSingle();
                return deleted;
            }, deleted => deleted > 0);
        }
    }

    /// <summary>Deletes every entry and activity, by no person.</summary>
    private async Task<int> DeleteRowsAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        var at = DateTime.UtcNow;
        return await db.SensorGlucose.ExecuteUpdateAsync(u => u.SetProperty(e => e.DeletedAt, at))
            + await db.MeterGlucose.ExecuteUpdateAsync(u => u.SetProperty(e => e.DeletedAt, at))
            + await db.Calibrations.ExecuteUpdateAsync(u => u.SetProperty(e => e.DeletedAt, at))
            + await db.StateSpans.ExecuteUpdateAsync(u => u.SetProperty(e => e.DeletedAt, at))
            + await db.HeartRates.ExecuteUpdateAsync(u => u.SetProperty(e => e.DeletedAt, at))
            + await db.StepCounts.ExecuteUpdateAsync(u => u.SetProperty(e => e.DeletedAt, at))
            + await db.SleepSessions.ExecuteUpdateAsync(u => u.SetProperty(e => e.DeletedAt, at));
    }

    public static TheoryData<string, bool> KeyedOverlapped
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (var name in (string[])(IsOldest ? ["sgv", "mbg"] : ["sgv", "mbg", "cal", "activity", "heart rate", "steps", "sleep"]))
            {
                data.Add(name, false);
                data.Add(name, true);
            }

            return data;
        }
    }

    /// <summary>The V4 delete names the record by its row, and the send under way by its legacy id.</summary>
    [Theory]
    [MemberData(nameof(NativeDeletes))]
    public async Task AFirstSendThatAV4DeleteOvertakes_LeavesNothingInNightscout(string name, string route)
    {
        if (IsOldest)
            return;

        var kind = Kinds[name];
        var document = kind.Document(_at, 40);
        document["_id"] = "65a1b2c3d4e5f60718293a4b";
        WhileFirstWriting(() => DeleteNativelyAsync(route));

        await SendAsync(AuthenticatedClient, HttpMethod.Post, $"/api/v1/{kind.Collection}", new JsonArray(document));

        (await StoredAsync(kind)).Should().BeEmpty();
        (await UpstreamAsync(kind)).Should().BeEmpty();
    }

    /// <summary>Both are stored, each in its own table, under one uuid.</summary>
    [Fact]
    public async Task ADeleteOfAHeartRateAndAStepCountUnderOneId_LeavesNothingInNightscout()
    {
        if (IsOldest)
            return;

        foreach (var name in (string[])["heart rate", "steps"])
        {
            var document = Kinds[name].Document(_at, 40);
            document["_id"] = "65a1b2c3d4e5f60718293a4b";
            await SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/activity", new JsonArray(document));
        }

        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.HeartRates.SingleAsync()).Id.Should().Be((await db.StepCounts.SingleAsync()).Id);

        await DeleteAsync("/api/v1/activity/65a1b2c3d4e5f60718293a4b");

        (await StoredAsync(Kinds["heart rate"])).Should().BeEmpty();
        (await StoredAsync(Kinds["steps"])).Should().BeEmpty();
        (await UpstreamAsync(Kinds["heart rate"])).Should().BeEmpty();
    }

    /// <summary>Another writer can hold a document under an ObjectId, so the send has to prove that this one is Nocturne's.</summary>
    [Theory]
    [InlineData("food")]
    [InlineData("profile")]
    public async Task ACreateUnderAnObjectIdThatADeleteOvertakes_LeavesNothingInNightscout(string name)
    {
        var kind = Kinds[name];
        var document = kind.Document(_at, 40);
        document["_id"] = "65a1b2c3d4e5f60718293a4b";
        WhileFirstWriting(() => DeleteAsync($"/api/v1/{kind.Collection}/65a1b2c3d4e5f60718293a4b"));

        await SendAsync(AuthenticatedClient, HttpMethod.Post, $"/api/v1/{kind.Collection}", document);

        (await StoredAsync(kind)).Should().BeEmpty();
        (await UpstreamAsync(kind)).Should().BeEmpty();
    }

    /// <summary>The delete by name has removed the document when the write of it reaches Nightscout.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AProfileWriteThatADeleteByNameOvertakes_LeavesNothingInNightscout(bool create)
    {
        var kind = Kinds["profile"];
        var document = kind.Document(_at.AddDays(-1), 40);
        document["_id"] = "65a1b2c3d4e5f60718293a4b";
        var current = kind.Document(_at.AddHours(1), 5);
        (current["defaultProfile"], current["store"]) = ("Weekend", new JsonObject { ["Weekend"] = current["store"]!["Default"]!.DeepClone() });
        await SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/profile", current);
        if (!create)
            await SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/profile", document);
        WhileFirstWriting(() => DeleteAsync("/api/v4/profile/by-name/Default"));

        await SendAsync(AuthenticatedClient, create ? HttpMethod.Post : HttpMethod.Put, "/api/v1/profile", kind.With(document, 45));

        (await UpstreamAsync(kind)).Should().ContainSingle().Which["defaultProfile"]!.ToString().Should().Be("Weekend");
    }

    /// <summary>The same delete a moment later removes the original the edit wrote onto.</summary>
    [Theory]
    [MemberData(nameof(PulledAndEdited))]
    public async Task AnEditOfAPulledRecordThatAPersonsDeleteOvertakes_LeavesNothingInNightscout(string name)
    {
        var (kind, id) = await PullAsync(name);
        WhileFirstWriting(() => DeleteAsync($"/api/v1/{kind.Collection}/{id}"));

        await EditAsync(kind, 45);

        (await StoredAsync(kind)).Should().BeEmpty();
        (await UpstreamAsync(kind)).Should().BeEmpty();
    }

    /// <summary>A bulk delete leaves an original in Nightscout, whenever it runs.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEditOfAPulledReadingAndABulkDelete_LeaveADocumentInNightscout(bool overtakes)
    {
        var (kind, _) = await PullAsync("sgv");
        Task DeleteInBulkAsync() =>
            DeleteAsync($"/api/v1/entries?find[date][$gte]={_at.AddMinutes(-1).ToUnixTimeMilliseconds()}");
        if (overtakes)
            WhileFirstWriting(DeleteInBulkAsync);

        await EditAsync(kind, 45);
        if (!overtakes)
            await DeleteInBulkAsync();

        (await StoredAsync(kind)).Should().BeEmpty();
        (await UpstreamAsync(kind)).Should().ContainSingle();
    }

    /// <summary>A source that takes its record back decides itself what Nightscout keeps of it.</summary>
    [Theory]
    [MemberData(nameof(PulledAndEdited))]
    public async Task AnEditOfAPulledRecordThatTheSystemDeletesMeanwhile_LeavesADocumentInNightscout(string name)
    {
        var (kind, id) = await PullAsync(name);
        await using var other = OpenScope();
        WhileFirstWriting(async () =>
        {
            await DeleteRowsAsync();
            other.ServiceProvider.GetRequiredService<ServedDocuments>().Note([id]);
        });

        await EditAsync(kind, 45);

        (await StoredAsync(kind)).Should().BeEmpty();
        (await UpstreamAsync(kind)).Should().ContainSingle();
    }

    public static TheoryData<string> PulledAndEdited =>
        IsOldest ? ["sgv", "mbg", "activity", "heart rate", "steps", "sleep"] : ["sgv", "mbg", "cal", "activity", "heart rate", "steps", "sleep"];

    private async Task<(Kind Kind, string Id)> PullAsync(string name)
    {
        var kind = Kinds[name];
        await WriteUpstreamAsync(kind, kind.Document(_at, 40));
        await SyncAsync();
        return (kind, (string)(await StoredAsync(kind)).Single()["_id"]!);
    }

    /// <summary>A plain delete leaves the original of these too: the document the edit wrote may be all that is left there of it.</summary>
    [Theory]
    [InlineData("device status")]
    [InlineData("food")]
    [InlineData("profile")]
    public async Task AnEditOfAPulledRecordThatADeleteOvertakes_LeavesADocumentInNightscout(string name)
    {
        var (kind, id) = await PullAsync(name);
        WhileFirstWriting(() => DeleteAsync($"/api/v1/{kind.Collection}/{id}"));

        await EditAsync(kind, 45);

        (await StoredAsync(kind)).Should().BeEmpty();
        (await UpstreamAsync(kind)).Should().ContainSingle();
    }

    private Task CreateAsync(Kind kind) => SendAsync(
        AuthenticatedClient, HttpMethod.Post, $"/api/v1/{kind.Collection}",
        kind.Collection is "food" or "profile" ? kind.Document(_at, 40) : new JsonArray(kind.Document(_at, 40)));

    private async Task CreateHereAsync(Kind kind)
    {
        await CreateAsync(kind);
        (await OneUpstreamAsync(kind)).Should().Be(40);
    }

    private void WhileFirstWriting(Func<Task> act) => _upstream.WhileWriting = _ =>
    {
        _upstream.WhileWriting = null;
        return act();
    };
}
