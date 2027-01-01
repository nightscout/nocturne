using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// What Nightscout holds of an activity once a connector or a v4 edit changes it. Up to 15.0.6 Nightscout cannot edit or
/// delete an activity that it got with an <c>_id</c>, so these run against the newest release alone.
/// </summary>
[Collection(ApiIntegrationShards.Nine)]
public sealed class WriteBackActivitiesNightscoutIntegrationTests(
    ApiIntegrationTestFixture fixture, PinnedWriteBackFingerprintNightscout nightscout, ITestOutputHelper output)
    : WriteBackTreatmentsTestBase<PinnedWriteBackFingerprintNightscout>(fixture, nightscout, output)
{
    private static Kind Activities => Kinds["activity"];

    private StateSpan Span(int start, int? end, StateSpanCategory category = StateSpanCategory.Exercise, string id = "reported") => new()
    {
        Category = category,
        State = category.ToString(),
        StartTimestamp = _at.UtcDateTime.AddMinutes(start),
        EndTimestamp = end is { } minutes ? _at.UtcDateTime.AddMinutes(minutes) : null,
        OriginalId = id,
    };

    private async Task PublishAsync(WriteOrigin origin, params StateSpan[] spans) =>
        (await PublishingAsync(p => p.Metadata.PublishStateSpansAsync(spans, Pump, origin))).Should().BeTrue();

    /// <summary>An app edits the one activity served over v1, which sends it.</summary>
    private async Task SendTheOneAsync()
    {
        var served = (await StoredAsync(Activities)).Should().ContainSingle().Subject;
        served["notes"] = "edited";
        await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/activity", served);
        (await UpstreamAsync(Activities)).Should().ContainSingle();
    }

    private static (long Mills, double? Minutes) TimesOf(JsonObject document) =>
        ((long)Number(document, "mills")!.Value, Number(document, "duration"));

    private async Task AssertNightscoutHoldsAsync(params (int Start, double? Minutes)[] times)
    {
        var expected = times.Select(t => (_at.AddMinutes(t.Start).ToUnixTimeMilliseconds(), t.Minutes)).ToArray();
        (await StoredAsync(Activities)).Select(TimesOf).Should().BeEquivalentTo(expected);
        (await UpstreamAsync(Activities)).Select(TimesOf).Should().BeEquivalentTo(expected);
    }

    private async Task<Guid> TheRowAsync()
    {
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return (await db.StateSpans.SingleAsync()).Id;
    }

    private Task EndOverV4Async(Guid row, int minutes) => V4Async(
        HttpMethod.Put, $"state-spans/{row}", new JsonObject { ["endMills"] = _at.AddMinutes(minutes).ToUnixTimeMilliseconds() });

    [Theory]
    [InlineData(StateSpanCategory.Exercise, WriteOrigin.Live)]
    [InlineData(StateSpanCategory.Exercise, WriteOrigin.Backfill)]
    [InlineData(StateSpanCategory.Illness, WriteOrigin.Live)]
    [InlineData(StateSpanCategory.Travel, WriteOrigin.Live)]
    public async Task ASpanItsConnectorChanges_ChangesInNightscout(StateSpanCategory category, WriteOrigin origin)
    {
        await PublishAsync(origin, Span(0, 30, category));
        await PublishAsync(origin, Span(0, 20, category));
        (await UpstreamAsync(Activities)).Should().BeEmpty("a connector's own span is not sent");
        await SendTheOneAsync();

        await PublishAsync(origin, Span(0, 50, category));
        await AssertNightscoutHoldsAsync((0, 50));
        await PublishAsync(origin, Span(-10, 50, category));
        await AssertNightscoutHoldsAsync((-10, 60));

        var writes = _upstream.Writes.Count;
        await PublishAsync(origin, Span(-10, 50, category));
        await PublishAsync(origin, Span(200, 210, category, "unedited"));
        await SyncAsync();
        _upstream.Writes.Should().HaveCount(writes, "nothing that upstream holds changed");
        (await TreatmentsUpstreamAsync()).Should().BeEmpty();
    }

    /// <summary>The send is in no row yet when the span goes, so the send finds the delete.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASpanItsConnectorWithdrawsDuringItsFirstSend_LeavesNightscout(bool asCopied)
    {
        await PublishAsync(WriteOrigin.Live, Span(0, 30));
        var gone = 0;
        _upstream.WhileWriting = async write =>
        {
            if (write.Method != "DELETE" && Interlocked.Exchange(ref gone, 1) == 0)
                await PublishingAsync(p => asCopied
                    ? p.Copied.DeleteRowsAsync(CopiedRowKind.StateSpan, Pump, ["reported"])
                    : p.Metadata.WithdrawStateSpansAsync(Pump, StateSpanCategory.Exercise, new HashSet<string> { "reported" }));
        };
        var served = (await StoredAsync(Activities)).Should().ContainSingle().Subject;

        await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/activity", served);

        gone.Should().Be(1);
        await AssertNightscoutHoldsAsync();
    }

    [Fact]
    public async Task ASpanItsConnectorWithdraws_LeavesNightscout()
    {
        await PublishAsync(WriteOrigin.Live, Span(0, 30));
        await SendTheOneAsync();

        (await PublishingAsync(p => p.Metadata.WithdrawStateSpansAsync(Pump, StateSpanCategory.Exercise, new HashSet<string> { "reported" }))).Should().Be(1);

        await AssertNightscoutHoldsAsync();
        await SyncAsync();
        (await StoredAsync(Activities)).Should().BeEmpty();
    }

    /// <summary>The write a re-date of a pump's log makes (<see cref="TandemRedateIntegrationTests"/>).</summary>
    [Fact]
    public async Task ASpanThatIsRedated_MovesInNightscout()
    {
        await PublishAsync(WriteOrigin.Backfill, Span(0, 30));
        await SendTheOneAsync();

        await WithTenantScopeAsync(async services =>
        {
            var spans = services.GetRequiredService<IStateSpanRepository>();
            var row = (await spans.GetStateSpansKeyedAsync(["reported"])).Single();
            (row.StartTimestamp, row.EndTimestamp) = (row.StartTimestamp.AddHours(-1), row.EndTimestamp?.AddHours(-1));
            return await services.GetRequiredService<ITreatmentService>().WritingByConnectorAsync(
                () => spans.UpdateStateSpansAsync([row], WriteOrigin.Backfill));
        });

        await AssertNightscoutHoldsAsync((-60, 30));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASpanEditedOverV4_ChangesInNightscoutWhenItHoldsIt(bool isHeld)
    {
        await PublishAsync(WriteOrigin.Live, Span(0, 30));
        if (isHeld)
            await SendTheOneAsync();
        var row = await TheRowAsync();

        await EndOverV4Async(row, 70);

        (await StoredAsync(Activities)).Select(a => TimesOf(a).Minutes).Should().Equal(70);
        (await UpstreamAsync(Activities)).Select(a => TimesOf(a).Minutes).Should().Equal(isHeld ? [70] : []);
        if (!isHeld)
            return;

        await DeleteAsync($"/api/v4/state-spans/{row}");
        await AssertNightscoutHoldsAsync();
        await V4Async(HttpMethod.Post, $"state-spans/{row}/restore", new JsonObject());
        await AssertNightscoutHoldsAsync((0, 70));
    }

    /// <summary>Nightscout holds what it gave, so an edit of it goes back as one over v1 does.</summary>
    [Theory]
    [InlineData(DataSources.NightscoutConnector)]
    [InlineData(DataSources.MongoDbImport)]
    public async Task ASpanFromTheSiteEditedOverV4_ChangesInNightscout(string source)
    {
        await WriteUpstreamAsync(Activities, Activities.Document(_at, 30));
        await SyncAsync();
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            (await db.StateSpans.ExecuteUpdateAsync(s => s.SetProperty(e => e.Source, source))).Should().Be(1);
        _upstream.Writes.Should().BeEmpty();

        await EndOverV4Async(await TheRowAsync(), 70);

        await AssertNightscoutHoldsAsync((0, 70));
        await SyncAsync();
        await AssertNightscoutHoldsAsync((0, 70));
    }

    [Theory]
    [InlineData(WriteOrigin.Live)]
    [InlineData(WriteOrigin.Backfill)]
    public async Task AnActivityItsConnectorChangesAndWithdraws_FollowsInNightscout(WriteOrigin origin)
    {
        await PublishActivityAsync(30);
        await SendTheOneAsync();

        await PublishActivityAsync(50);
        await AssertNightscoutHoldsAsync((0, 50));

        (await PublishingAsync(p => p.Metadata.WithdrawActivitiesAsync(Pump, new HashSet<string> { "reported" }))).Should().Be(1);
        await AssertNightscoutHoldsAsync();

        async Task PublishActivityAsync(double minutes) => (await PublishingAsync(p => p.Metadata.PublishActivityAsync(
            [new Activity { Id = "reported", Type = "running", Mills = _at.ToUnixTimeMilliseconds(), Duration = minutes }], Pump, origin))).Should().BeTrue();
    }

    [Fact]
    public async Task ASpanGoneAtTheNocturneItWasCopiedFrom_LeavesNightscout()
    {
        await PublishAsync(WriteOrigin.Live, Span(0, 30));
        await SendTheOneAsync();

        (await PublishingAsync(p => p.Copied.DeleteRowsAsync(CopiedRowKind.StateSpan, Pump, ["reported"]))).Should().Be(1);

        await AssertNightscoutHoldsAsync();
    }

    private async Task<JsonObject> UploadAsync(string kind, double value)
    {
        await SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/activity", new JsonArray(Kinds[kind].Document(_at, value)));
        (await OneUpstreamAsync(Kinds[kind])).Should().Be(value);
        return (await StoredAsync(Kinds[kind])).Should().ContainSingle().Subject;
    }

    [Theory]
    [InlineData("sleep", "sleep/sessions", 480, 420)]
    [InlineData("heart rate", "heartrate", 80, 95)]
    [InlineData("steps", "stepcount", 100, 150)]
    public async Task AnUploadedActivityEditedOverV4_ChangesInNightscout(string kind, string route, double before, double after)
    {
        var served = await UploadAsync(kind, before);
        var id = (string)served["_id"]!;
        var body = JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/v4/{route}/{id}"))!.AsObject();
        if (kind == "sleep")
            body["endTime"] = Iso(_at.AddMinutes(after));
        else
            body[Kinds[kind].Value[0]] = after;

        await V4Async(HttpMethod.Put, $"{route}/{id}", body);

        (await OneStoredAsync(Kinds[kind])).Should().Be(after);
        (await OneUpstreamAsync(Kinds[kind])).Should().Be(after);
        await SyncAsync();
        (await OneStoredAsync(Kinds[kind])).Should().Be(after);
    }

    /// <summary>A night, heart rate or step count copied from another Nocturne, to which an app gave another value.</summary>
    [Theory]
    [InlineData("sleep", 480, 420, false)]
    [InlineData("heart rate", 80, 95, false)]
    [InlineData("heart rate", 80, 95, true)]
    [InlineData("steps", 100, 150, false)]
    [InlineData("steps", 100, 150, true)]
    public async Task ACopiedActivityChangedAndGoneWhereItCameFrom_FollowsInNightscout(string name, double before, double after, bool withdrawn)
    {
        var kind = Kinds[name];
        await CopyAsync(before);
        (await UpstreamAsync(kind)).Should().BeEmpty("a connector's own record is not sent");
        var served = (await StoredAsync(kind)).Should().ContainSingle().Subject;
        served[kind.Value[0]] = before + 1;
        if (name == "sleep")
            await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/activity", served);
        else
            await SendAsync(AuthenticatedClient, HttpMethod.Post, "/api/v1/activity", new JsonArray(served.DeepClone()));
        (await OneUpstreamAsync(kind)).Should().Be(before + 1);

        await CopyAsync(after);
        (await OneStoredAsync(kind)).Should().Be(after);
        (await OneUpstreamAsync(kind)).Should().Be(after);
        var writes = _upstream.Writes.Count;
        await CopyAsync(after);
        _upstream.Writes.Should().HaveCount(writes, "it is the same again");

        var (rowKind, key, row) = await CopiedAsync();
        (await PublishingAsync(p => (rowKind, withdrawn) switch
        {
            (CopiedRowKind.HeartRate, true) => p.Metadata.WithdrawHeartRatesAsync(Pump, new HashSet<string> { row.ToString() }),
            (CopiedRowKind.StepCount, true) => p.Metadata.WithdrawStepCountsAsync(Pump, new HashSet<string> { row.ToString() }),
            _ => p.Copied.DeleteRowsAsync(rowKind, Pump, [key]),
        })).Should().Be(1);
        (await StoredAsync(kind)).Should().BeEmpty();
        (await UpstreamAsync(kind)).Should().BeEmpty();

        async Task CopyAsync(double value) => (await PublishingAsync(p => name switch
        {
            "sleep" => p.Metadata.PublishSleepSessionsAsync(
                [new SleepSession { OriginalId = "reported", Source = ActivityRouting.SleepSessionSource, StartTime = _at.UtcDateTime, EndTime = _at.UtcDateTime.AddMinutes(value), DataSource = Pump }], Pump),
            "heart rate" => p.Metadata.PublishHeartRatesAsync(
                [new HeartRate { Id = CopiedId, Mills = _at.ToUnixTimeMilliseconds(), Bpm = (int)value, DataSource = Pump }], Pump, WriteOrigin.Live),
            _ => p.Metadata.PublishStepCountsAsync(
                [new StepCount { Id = CopiedId, Mills = _at.ToUnixTimeMilliseconds(), Metric = (int)value, DataSource = Pump }], Pump, WriteOrigin.Live),
        })).Should().BeTrue();

        async Task<(CopiedRowKind, string, Guid)> CopiedAsync()
        {
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            return name switch
            {
                "sleep" => (CopiedRowKind.SleepSession, (await db.SleepSessions.SingleAsync()).OriginalId!, Guid.Empty),
                "heart rate" => (CopiedRowKind.HeartRate, CopiedId, (await db.HeartRates.SingleAsync()).Id),
                _ => (CopiedRowKind.StepCount, CopiedId, (await db.StepCounts.SingleAsync()).Id),
            };
        }
    }

    private const string CopiedId = "65a1b2c3d4e5f60718293a4b";
}
