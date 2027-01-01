using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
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

    private async Task EditAsync(JsonObject served)
    {
        served["notes"] = "edited";
        await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", served);
    }

    private async Task AssertNightscoutHoldsAsync(params (DateTime, double?)[] times)
    {
        (await StoredAsync(Treatments)).Select(TimesOf).Should().BeEquivalentTo(times);
        (await TreatmentsUpstreamAsync()).Select(TimesOf).Should().BeEquivalentTo(times);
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
        await EditAsync((await StoredAsync(Treatments)).Should().ContainSingle().Subject);
        await AssertNightscoutHoldsAsync(Times(0, 40));

        await PublishAsync(origin, Span(category, 0, 50));
        await AssertNightscoutHoldsAsync(Times(0, 50));
        await PublishAsync(origin, Span(category, -10, 50));
        await AssertNightscoutHoldsAsync(Times(-10, 60));

        ((string?)(await TreatmentUpstreamAsync())["notes"]).Should().Be("edited");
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
        await PublishAsync(origin, Span(StateSpanCategory.TemporaryTarget, 0, 60));
        await EditAsync((await StoredAsync(Treatments)).Should().ContainSingle().Subject);

        await PublishAsync(origin, Span(StateSpanCategory.TemporaryTarget, 20, 40, "later"));
        (await TreatmentsUpstreamAsync()).Select(TimesOf).Should().Equal(Times(0, 20));
        await PublishAsync(origin, Span(StateSpanCategory.TemporaryTarget, 30, 40, "later"));
        (await TreatmentsUpstreamAsync()).Select(TimesOf).Should().Equal(Times(0, 30));

        (await PublishingAsync(p => p.Metadata.WithdrawStateSpansAsync(Pump, new HashSet<string> { "later" }))).Should().Be(1);

        var stored = (await StoredAsync(Treatments)).Select(TimesOf).Should().ContainSingle().Subject;
        (await TreatmentsUpstreamAsync()).Select(TimesOf).Should().Equal(stored);
        stored.Should().NotBe(Times(0, 30));
    }

    [Theory]
    [InlineData(StateSpanCategory.TemporaryTarget)]
    [InlineData(StateSpanCategory.Override)]
    [InlineData(StateSpanCategory.Exercise)]
    public async Task ASpanItsConnectorWithdraws_LeavesNightscout(StateSpanCategory category)
    {
        await PublishAsync(WriteOrigin.Live, Span(category, 0, 30));
        await EditAsync((await StoredAsync(Treatments)).Should().ContainSingle().Subject);
        (await TreatmentsUpstreamAsync()).Should().ContainSingle();

        (await PublishingAsync(p => p.Metadata.WithdrawStateSpansAsync(Pump, new HashSet<string> { "reported" }))).Should().Be(1);

        await AssertNightscoutHoldsAsync();
        await SyncAsync();
        (await StoredAsync(Treatments)).Should().BeEmpty();
    }

    [Fact]
    public async Task ZZ_ExperimentAnUnmarkedExercise()
    {
        var span = Span(StateSpanCategory.Exercise, 0, 30);
        span.Metadata = null;
        await PublishAsync(WriteOrigin.Live, span);
        Guid row;
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            row = db.StateSpans.Single().Id;
        await V4Async(HttpMethod.Put, $"state-spans/{row}", new JsonObject { ["endMills"] = _at.AddMinutes(20).ToUnixTimeMilliseconds() });
        Output.WriteLine("treatments " + (await TreatmentsUpstreamAsync()).Count + " stored " + (await StoredAsync(Treatments)).Count);
        var activity = (await StoredAsync(Kinds["activity"])).Single();
        Output.WriteLine(activity.ToJsonString());
        activity["notes"] = "edited";
        await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/activity", activity);
        Output.WriteLine("activity upstream " + string.Join("\n", (await UpstreamAsync(Kinds["activity"])).Select(d => d.ToJsonString())));
        Output.WriteLine("treatments " + (await TreatmentsUpstreamAsync()).Count);
        Assert.Fail("look");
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
