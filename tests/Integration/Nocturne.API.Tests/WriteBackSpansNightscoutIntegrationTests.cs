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
/// What Nightscout holds of a state span served as a treatment once a connector changes or withdraws it. An edit by
/// an app or a person brought the span to Nightscout.
/// </summary>
public abstract class WriteBackSpansNightscoutIntegrationTests<TNightscout>(
    ApiIntegrationTestFixture fixture, TNightscout nightscout, ITestOutputHelper output)
    : WriteBackTreatmentsTestBase<TNightscout>(fixture, nightscout, output)
    where TNightscout : WriteBackFingerprintNightscout
{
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

    /// <summary>
    /// Changes the one span served, which sends it: an app its note over v1, or an app or a person who signed in its
    /// reason over v4.
    /// </summary>
    /// <param name="by">Who changes it.</param>
    /// <param name="end">The end a person gives it too.</param>
    private async Task EditTheOneAsync(string by = "app", int? end = null)
    {
        var served = (await StoredAsync(Treatments)).Should().ContainSingle().Subject;
        if (by == "app")
        {
            served["notes"] = "edited";
            await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/treatments", served);
        }
        else
        {
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            var row = (await db.StateSpans.SingleAsync()).Id;
            var edit = new JsonObject
            {
                ["metadata"] = new JsonObject
                {
                    [StateSpanMetadataExtensions.CollectionKey] = "treatments",
                    [StateSpanMetadataExtensions.UtcOffsetKey] = 0,
                    ["reason"] = "edited",
                },
            };
            if (end is { } minutes)
                edit["endMills"] = _at.AddMinutes(minutes).ToUnixTimeMilliseconds();
            using var person = by == "person" ? await SignInAsync() : null;
            await SendAsync(person ?? AuthenticatedClient, HttpMethod.Put, $"/api/v4/state-spans/{row}", edit);
            db.ChangeTracker.Clear();
            ((await db.StateSpans.SingleAsync()).EditedFields is { Length: > 0 }).Should().Be(by == "person");
        }

        (await TreatmentsUpstreamAsync()).Should().ContainSingle();
    }

    private async Task<HttpClient> SignInAsync()
    {
        await using var connection = await OpenPostgresAsync();
        var (subject, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(connection, Fixture.TenantId, "Editor");
        return AuthTestHelpers.CreateBearerClient(Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subject));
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
        await EditTheOneAsync("person");
        var open = TimesOf(await TreatmentUpstreamAsync());

        await PublishAsync(origin, Span(StateSpanCategory.TemporaryTarget, 20, 40, "later"));
        await AssertTheFirstAloneIsHeldAsync(Times(0, 20));
        await PublishAsync(origin, Span(StateSpanCategory.TemporaryTarget, 30, 40, "later"));
        await AssertTheFirstAloneIsHeldAsync(Times(0, 30));
        (await PublishingAsync(p => p.Metadata.WithdrawStateSpansAsync(Pump, StateSpanCategory.TemporaryTarget, new HashSet<string> { "later" }))).Should().Be(1);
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

        (await PublishingAsync(p => p.Metadata.WithdrawStateSpansAsync(Pump, category, new HashSet<string> { "reported" }))).Should().Be(1);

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

    /// <summary>A span that stays is open again once the one that had ended it is gone. One a person edited always stays.</summary>
    [Theory]
    [InlineData("app over v4", false)]
    [InlineData("app over v4", true)]
    [InlineData("person", true)]
    public async Task SpansGoneAtTheNocturneTheyWereCopiedFrom_LeaveOrReopenInNightscout(string editedBy, bool bothGone)
    {
        await PublishAsync(WriteOrigin.Live, Span(StateSpanCategory.Override, 0, end: null));
        await EditTheOneAsync(editedBy);
        var open = TimesOf(await TreatmentUpstreamAsync());
        await PublishAsync(WriteOrigin.Live, Span(StateSpanCategory.Override, 20, 40, "later"));
        (await TreatmentsUpstreamAsync()).Select(TimesOf).Should().Equal(Times(0, 20));

        string[] gone = bothGone ? ["later", "reported"] : ["later"];
        await PublishingAsync(p => p.Copied.DeleteRowsAsync(CopiedRowKind.StateSpan, Pump, gone));

        await AssertNightscoutHoldsAsync(bothGone && editedBy != "person" ? [] : [open]);
    }

    /// <summary>A connector's device status ends an override that a treatment started, and one that goes releases it.</summary>
    [Theory]
    [InlineData("published")]
    [InlineData("backfilled")]
    [InlineData("published as recent")]
    [InlineData("rewritten")]
    public async Task AnOverrideThatADeviceStatusEnds_EndsInNightscout(string how)
    {
        await PublishAsync(WriteOrigin.Live, Span(StateSpanCategory.Override, 0, end: null));
        await EditTheOneAsync("person");
        var open = TimesOf(await TreatmentUpstreamAsync());
        var at = _at.AddMinutes(20);
        DeviceStatus status = new()
        {
            Id = "status",
            Mills = at.ToUnixTimeMilliseconds(),
            CreatedAt = Iso(at),
            Device = "loop://iPhone",
            Loop = new LoopStatus { Timestamp = Iso(at) },
            Override = new OverrideStatus { Active = true, Name = "Running", Multiplier = 0.8, Timestamp = Iso(at) },
        };

        if (how == "rewritten")
        {
            var running = status.Override;
            status.Override = null;
            await PublishingAsync(p => p.Device.PublishRecentDeviceStatusAsync([status], Pump, WriteOrigin.Live));
            await AssertNightscoutHoldsAsync(open);
            status.Override = running;
        }

        await PublishingAsync<object?>(async p => how is "published as recent" or "rewritten"
            ? await p.Device.PublishRecentDeviceStatusAsync([status], Pump, WriteOrigin.Live)
            : await p.Device.PublishDeviceStatusAsync([status], Pump, how == "published" ? WriteOrigin.Live : WriteOrigin.Backfill));

        await AssertNightscoutHoldsAsync(Times(0, 20));

        (await PublishingAsync(p => p.Copied.DeleteRowsAsync(CopiedRowKind.DeviceStatus, Pump, ["status"]))).Should().Be(1);

        await AssertNightscoutHoldsAsync(open);
    }

    /// <summary>The length a person gave stays, and the start follows the connector.</summary>
    [Fact]
    public async Task ASpanWhoseLengthAPersonChanged_MovesInNightscoutAsItDoesHere()
    {
        await PublishAsync(WriteOrigin.Live, Span(StateSpanCategory.TemporaryTarget, 0, 30));
        await EditTheOneAsync("person", end: 20);
        await AssertNightscoutHoldsAsync(Times(0, 20));

        await PublishAsync(WriteOrigin.Live, Span(StateSpanCategory.TemporaryTarget, -10, 50));

        await AssertNightscoutHoldsAsync(Times(-10, 20));
        await AssertPullsBackAsEchoAsync();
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
