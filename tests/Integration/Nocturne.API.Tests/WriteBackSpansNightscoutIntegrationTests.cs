using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// What Nightscout holds of a state span served as a treatment once a connector changes or withdraws it. A person's
/// edit brought the span to Nightscout.
/// </summary>
public abstract class WriteBackSpansNightscoutIntegrationTests<TNightscout>(
    ApiIntegrationTestFixture fixture, TNightscout nightscout, ITestOutputHelper output)
    : WriteBackNightscoutTestBase<TNightscout>(fixture, nightscout, output)
    where TNightscout : WriteBackFingerprintNightscout
{
    private async Task<T> PublishingAsync<T>(Func<IConnectorPublisher, Task<T>> publish)
    {
        await using var scope = OpenScope();
        return await publish(scope.ServiceProvider.GetRequiredService<IConnectorPublisher>());
    }

    /// <summary>A span as another Nocturne serves one it stored from a treatment.</summary>
    private StateSpan Span(StateSpanCategory category, int start, int? end, string id = "reported") => new()
    {
        Category = category,
        State = category == StateSpanCategory.TemporaryTarget ? "Active" : "Custom",
        StartTimestamp = _at.UtcDateTime.AddMinutes(start),
        EndTimestamp = end is { } minutes ? _at.UtcDateTime.AddMinutes(minutes) : null,
        OriginalId = id,
        Metadata = new Dictionary<string, object>
        {
            [StateSpanMetadataExtensions.CollectionKey] = "treatments",
            [StateSpanMetadataExtensions.UtcOffsetKey] = 0,
        },
    };

    private async Task PublishAsync(WriteOrigin origin, params StateSpan[] spans) =>
        (await PublishingAsync(p => p.Metadata.PublishStateSpansAsync(spans, Pump, origin))).Should().BeTrue();

    private static (DateTime At, double? Minutes) TimesOf(JsonObject document) =>
        (DateTimeOffset.Parse((string)document["created_at"]!).UtcDateTime, Number(document, "duration"));

    private (DateTime, double?) Times(int start, double? minutes) => (_at.UtcDateTime.AddMinutes(start), minutes);

    /// <summary>A person changes the note of the one span served, or over v4 its reason, which sends it.</summary>
    private async Task EditTheOneAsync(string api = "v1")
    {
        var served = (await StoredAsync(Treatments)).Should().ContainSingle().Subject;
        if (api == "v1")
        {
            served["notes"] = "edited";
            await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", served);
        }
        else
        {
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            var row = (await db.StateSpans.SingleAsync()).Id;
            await V4Async(HttpMethod.Put, $"state-spans/{row}", new JsonObject
            {
                ["metadata"] = new JsonObject
                {
                    [StateSpanMetadataExtensions.CollectionKey] = "treatments",
                    [StateSpanMetadataExtensions.UtcOffsetKey] = 0,
                    ["reason"] = "edited",
                },
            });
        }

        (await TreatmentsUpstreamAsync()).Should().ContainSingle();
    }

    private async Task AssertNightscoutHoldsAsync(params (DateTime, double?)[] times)
    {
        var (stored, held) = (await StoredAsync(Treatments), await TreatmentsUpstreamAsync());
        stored.Select(TimesOf).Should().BeEquivalentTo(times);
        held.Select(TimesOf).Should().BeEquivalentTo(times);
        held.Select(d => ((string?)d["notes"], (string?)d["reason"])).Should().BeEquivalentTo(stored.Select(d => ((string?)d["notes"], (string?)d["reason"])));
    }

    public static IEnumerable<object[]> ASpanItsConnectorChanges_ChangesInNightscout_Cases => Cross(
        [StateSpanCategory.TemporaryTarget, StateSpanCategory.Override, StateSpanCategory.Exercise], [WriteOrigin.Live, WriteOrigin.Backfill]);

    [Theory]
    [MemberData(nameof(ASpanItsConnectorChanges_ChangesInNightscout_Cases))]
    public async Task ASpanItsConnectorChanges_ChangesInNightscout(StateSpanCategory category, WriteOrigin origin)
    {
        await PublishAsync(origin, Span(category, 0, 30));
        await PublishAsync(origin, Span(category, 0, 40));
        (await TreatmentsUpstreamAsync()).Should().BeEmpty("a connector's own span is not sent");
        await EditTheOneAsync();
        await AssertNightscoutHoldsAsync(Times(0, 40));

        await PublishAsync(origin, Span(category, 0, 50));
        await AssertNightscoutHoldsAsync(Times(0, 50));
        await PublishAsync(origin, Span(category, -10, 50));
        await AssertNightscoutHoldsAsync(Times(-10, 60));

        var writes = _upstream.Writes.Count;
        await PublishAsync(origin, Span(category, -10, 50));
        _upstream.Writes.Should().HaveCount(writes, "nothing changed");
        await AssertPullsBackAsEchoAsync();
    }

    [Theory]
    [InlineData(WriteOrigin.Live)]
    [InlineData(WriteOrigin.Backfill)]
    public async Task ASpanThatAnotherOneOfItsConnectorEndsAndReleases_FollowsInNightscout(WriteOrigin origin)
    {
        await PublishAsync(origin, Span(StateSpanCategory.TemporaryTarget, 0, end: null));
        await EditTheOneAsync("v4");
        var open = TimesOf(await TreatmentUpstreamAsync());

        await PublishAsync(origin, Span(StateSpanCategory.TemporaryTarget, 20, 40, "later"));
        await AssertTheFirstAloneIsHeldAsync(Times(0, 20));
        await PublishAsync(origin, Span(StateSpanCategory.TemporaryTarget, 30, 40, "later"));
        await AssertTheFirstAloneIsHeldAsync(Times(0, 30));
        (await PublishingAsync(p => p.Metadata.WithdrawStateSpansAsync(Pump, new HashSet<string> { "later" }))).Should().Be(1);
        await AssertTheFirstAloneIsHeldAsync(open);

        async Task AssertTheFirstAloneIsHeldAsync((DateTime At, double?) times)
        {
            (await StoredAsync(Treatments)).Select(TimesOf).Should().Contain(times);
            (await TreatmentsUpstreamAsync()).Select(TimesOf).Should().Equal(times);
        }
    }

    [Theory]
    [InlineData(StateSpanCategory.TemporaryTarget)]
    [InlineData(StateSpanCategory.Override)]
    [InlineData(StateSpanCategory.Exercise)]
    public async Task ASpanItsConnectorWithdraws_LeavesNightscout(StateSpanCategory category)
    {
        await PublishAsync(WriteOrigin.Live, Span(category, 0, 30));
        await EditTheOneAsync();
        (await TreatmentsUpstreamAsync()).Should().ContainSingle();

        (await PublishingAsync(p => p.Metadata.WithdrawStateSpansAsync(Pump, new HashSet<string> { "reported" }))).Should().Be(1);

        await AssertNightscoutHoldsAsync();
        await SyncAsync();
        (await StoredAsync(Treatments)).Should().BeEmpty();
    }

    /// <summary>The write a re-date of a pump's log makes (<see cref="TandemRedateIntegrationTests"/>).</summary>
    [Theory]
    [InlineData(StateSpanCategory.TemporaryTarget)]
    [InlineData(StateSpanCategory.Override)]
    [InlineData(StateSpanCategory.Exercise)]
    public async Task ASpanThatIsRedated_MovesInNightscout(StateSpanCategory category)
    {
        await PublishAsync(WriteOrigin.Backfill, Span(category, 0, 30));
        await EditTheOneAsync();
        await PublishAsync(WriteOrigin.Backfill, Span(category, 120, 150, "unedited"));

        await WithTenantScopeAsync(async services =>
        {
            var spans = services.GetRequiredService<IStateSpanRepository>();
            List<StateSpan> rows = [.. await spans.GetStateSpansKeyedAsync(["reported", "unedited"])];
            foreach (var row in rows)
                (row.StartTimestamp, row.EndTimestamp) = (row.StartTimestamp.AddHours(-1), row.EndTimestamp?.AddHours(-1));
            return await services.GetRequiredService<ITreatmentService>().ChangingSpansByConnectorAsync(
                () => spans.UpdateStateSpansAsync(rows, WriteOrigin.Backfill));
        });

        (await StoredAsync(Treatments)).Select(TimesOf).Should().BeEquivalentTo([Times(-60, 30), Times(60, 30)]);
        (await TreatmentsUpstreamAsync()).Select(TimesOf).Should().Equal(Times(-60, 30));
    }

    /// <summary>A span that stays is open again once the one that had ended it is gone.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SpansGoneAtTheNocturneTheyWereCopiedFrom_LeaveOrReopenInNightscout(bool bothGone)
    {
        await PublishAsync(WriteOrigin.Live, Span(StateSpanCategory.Override, 0, end: null));
        await EditTheOneAsync("v4");
        var open = TimesOf(await TreatmentUpstreamAsync());
        await PublishAsync(WriteOrigin.Live, Span(StateSpanCategory.Override, 20, 40, "later"));
        (await TreatmentsUpstreamAsync()).Select(TimesOf).Should().Equal(Times(0, 20));

        string[] gone = bothGone ? ["later", "reported"] : ["later"];
        (await PublishingAsync(p => p.Copied.DeleteRowsAsync(CopiedRowKind.StateSpan, Pump, gone))).Should().Be(gone.Length);

        await AssertNightscoutHoldsAsync(bothGone ? [] : [open]);
    }

    /// <summary>The next sync finds nothing changed, so it would not send it.</summary>
    [Fact]
    public async Task ASpanWrittenBeforeItsPublishFailed_ChangesInNightscout()
    {
        await PublishAsync(WriteOrigin.Live, Span(StateSpanCategory.Exercise, 0, 30));
        await EditTheOneAsync();
        var changed = Span(StateSpanCategory.Exercise, 0, 50);
        changed.Source = Pump;

        var publish = () => WithTenantScopeAsync(services => services.GetRequiredService<ITreatmentService>().ChangingSpansByConnectorAsync<int>(async () =>
        {
            await services.GetRequiredService<IStateSpanRepository>().UpsertStateSpanAsync(changed, WriteOrigin.Live);
            throw new OperationCanceledException();
        }));
        await publish.Should().ThrowAsync<OperationCanceledException>();

        await AssertNightscoutHoldsAsync(Times(0, 50));
    }
}

[Collection(ApiIntegrationShards.Nine)]
public sealed class WriteBackSpansPinnedNightscoutIntegrationTests(
    ApiIntegrationTestFixture fixture, PinnedWriteBackFingerprintNightscout nightscout, ITestOutputHelper output)
    : WriteBackSpansNightscoutIntegrationTests<PinnedWriteBackFingerprintNightscout>(fixture, nightscout, output);

[Collection(ApiIntegrationShards.Three)]
public sealed class WriteBackSpansOldestNightscoutIntegrationTests(
    ApiIntegrationTestFixture fixture, OldestWriteBackNightscout nightscout, ITestOutputHelper output)
    : WriteBackSpansNightscoutIntegrationTests<OldestWriteBackNightscout>(fixture, nightscout, output);
