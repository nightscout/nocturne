using Nocturne.Core.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// The set-based reads a device status batch makes, against PostgreSQL as <c>nocturne_app</c>: what
/// each returns, and that each is one statement whatever it is asked for.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class DeviceStatusBatchReadsTests(RlsCompletenessFixture fx)
{
    private static readonly DateTime Start = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

    private static DateTime At(int minute) => Start.AddMinutes(minute);

    [Fact]
    public async Task GetMarksAsync_ReadsEachDevicesOwnFollowingMarksAndLeavesOutTheExcluded()
    {
        await using var store = await OpenAsync();
        var aps = store.Aps;
        var phone = await SeedApsAsync(aps, "phone", [1, 2, 3, 20, 21, 22, 23, 24]);
        var watch = await SeedApsAsync(aps, "watch", [4, 5, 6, 7, 8]);
        store.Recorder.Clear();

        var marks = await aps.GetMarksAsync(
            ["phone", null], after: At(0), through: At(3), following: 2, excluded: [phone[At(2)]]);

        store.Recorder.Count("SELECT").Should().Be(1);
        marks.Select(m => (m.Device, m.Timestamp)).Should().BeEquivalentTo(
        [
            ("phone", At(1)), ("phone", At(3)),
            ("phone", At(20)), ("phone", At(21)),
            ("watch", At(4)), ("watch", At(5)),
        ], "the phone takes its own two after the window, and every device's first two follow for the null device");
        watch.Should().HaveCount(5);
    }

    [Fact]
    public async Task GetMarksAsync_ReadsTheMarksOfADeviceNameLongerThanItsColumn()
    {
        await using var store = await OpenAsync();
        var device = "loop://long-".PadRight(300, 'x');
        await SeedApsAsync(store.Aps, device, [1, 2]);

        var marks = await store.Aps.GetMarksAsync([device], after: At(0), through: At(3), following: 1, excluded: []);

        marks.Select(m => (m.Device, m.Timestamp)).Should().BeEquivalentTo(
            [(device[..256], At(1)), (device[..256], At(2))]);
    }

    [Fact]
    public async Task GetNextMarkAsync_ReadsTheDevicesFirstMarkBetweenTheTimesInOneStatement()
    {
        await using var store = await OpenAsync();
        var aps = store.Aps;
        var phone = await SeedApsAsync(aps, "phone", [1, 2, 3, 9]);
        await SeedApsAsync(aps, "watch", [2]);
        store.Recorder.Clear();

        var next = await aps.GetNextMarkAsync("phone", At(1), before: null, leaving: null, excluded: []);
        store.Recorder.Count("SELECT").Should().Be(1);

        next!.Timestamp.Should().Be(At(2), "the start is not within the times");
        (await aps.GetNextMarkAsync("phone", At(1), null, null, [phone[At(2)]]))!.Timestamp.Should().Be(At(3));
        (await aps.GetNextMarkAsync("phone", At(3), At(9), null, [])).Should().BeNull("nor is the end");
        (await aps.GetNextMarkAsync("phone", At(1), null, RecordSelector.ForSource("phone"), []))
            .Should().BeNull("a source's selector names its device");
        (await aps.GetNextMarkAsync("phone", At(1), null, RecordSelector.ForWriters([Guid.CreateVersion7()]), []))!
            .Timestamp.Should().Be(At(2), "a row with no writer is not one of a writer's");
        (await aps.GetNextMarkAsync(null, At(0), null, null, [])).Should().BeNull("no device is not every device");
        (await aps.GetNextMarkAsync("pho", At(0), null, null, [])).Should().BeNull("a short source is a whole name");
    }

    [Fact]
    public async Task GetNextMarkAsync_FindsADeviceWhoseNameASpanKeepsCut()
    {
        await using var store = await OpenAsync();
        var device = "loop://long-".PadRight(80, 'x');
        await SeedApsAsync(store.Aps, device, [2]);

        var next = await store.Aps.GetNextMarkAsync(StateSpan.StoredSource(device), At(1), before: null, leaving: null, excluded: []);

        next!.Device.Should().Be(device);
    }

    /// <summary>The cut is one character short, so it is also the start of names that are cut to another text.</summary>
    [Fact]
    public async Task GetNextMarkAsync_FindsADeviceWhoseNameIsCutBeforeASurrogatePair()
    {
        await using var store = await OpenAsync();
        var start = "loop://pair-".PadRight(49, 'x');
        var device = start + "\U0001F4F1 phone";
        await SeedApsAsync(store.Aps, start + "yy", [2, 3]);
        await SeedApsAsync(store.Aps, start + "zz", [4]);
        await SeedApsAsync(store.Aps, device, [5]);

        var source = StateSpan.StoredSource(device);
        var next = await store.Aps.GetNextMarkAsync(source, At(1), before: null, leaving: null, excluded: []);
        var before = await store.Aps.GetNextMarkAsync(source, At(1), before: At(5), leaving: null, excluded: []);

        source.Should().Be(start);
        next!.Device.Should().Be(device);
        before.Should().BeNull("the other two names are cut to other sources");
    }

    [Fact]
    public async Task FindByIdentitiesAsync_MatchesWholeIdentitiesOnly()
    {
        await using var store = await OpenAsync();
        var devices = new DeviceRepository(store.Factory);
        await devices.CreateAsync(Device(DeviceCategory.InsulinPump, "Omnipod", "A1"), WriteOrigin.Live);
        await devices.CreateAsync(Device(DeviceCategory.InsulinPump, "Medtronic", "B2"), WriteOrigin.Live);
        store.Recorder.Clear();

        var crossed = await devices.FindByIdentitiesAsync(
            [(DeviceCategory.InsulinPump, "Omnipod", "B2"), (DeviceCategory.InsulinPump, "Medtronic", "A1")]);
        var exact = await devices.FindByIdentitiesAsync([(DeviceCategory.InsulinPump, "Omnipod", "A1")]);

        crossed.Should().BeEmpty("each column matching some identity is not a match");
        exact.Should().ContainSingle().Which.Serial.Should().Be("A1");
        store.Recorder.Count("SELECT").Should().Be(2, "one statement per lookup");
    }

    [Fact]
    public async Task CreateAsync_ADeviceAConcurrentWriterStoredFirst_ReturnsTheStoredOne()
    {
        await using var store = await OpenAsync();
        var devices = new DeviceRepository(store.Factory);
        var first = await devices.CreateAsync(Device(DeviceCategory.CGM, "Dexcom", "G7"), WriteOrigin.Live);

        var second = await devices.CreateAsync(Device(DeviceCategory.CGM, "Dexcom", "G7"), WriteOrigin.Live);

        second.Id.Should().Be(first.Id);
    }

    [Fact]
    public async Task CreateUnlessHeldAsync_HoldsTheSameExtrasAtTheSameInstant()
    {
        await using var store = await OpenAsync();
        var extras = new DeviceStatusExtrasRepository(store.Factory, new SystemAuditContext(), NullLogger<DeviceStatusExtrasRepository>.Instance);
        await extras.BulkCreateAsync(
            [Extras(At(1), new() { ["a"] = 1, ["b"] = new Dictionary<string, object?> { ["c"] = 2 } })], WriteOrigin.Live);
        store.Recorder.Clear();

        var write = await extras.CreateUnlessHeldAsync(
        [
            Extras(At(1), new() { ["b"] = new Dictionary<string, object?> { ["c"] = 2 }, ["a"] = 1 }),
            Extras(At(2), new() { ["a"] = 1, ["b"] = new Dictionary<string, object?> { ["c"] = 2 } }),
            Extras(At(1), new() { ["a"] = 2 }),
        ], WriteOrigin.Live);

        write.Held.Select(f => f is not null).Should().Equal(true, false, false);
        write.Created.Created.Should().HaveCount(2);
    }

    /// <summary>
    /// A row stored before its device and the unmodelled rig keys were kept has neither, and its re-send, which now
    /// carries both, must not become a second row.
    /// </summary>
    [Fact]
    public async Task CreateUnlessHeldAsync_HoldsByARowStoredBeforeItsDeviceAndRigKeysWereKept()
    {
        await using var store = await OpenAsync();
        var repository = new DeviceStatusExtrasRepository(store.Factory, new SystemAuditContext(), NullLogger<DeviceStatusExtrasRepository>.Instance);
        await repository.BulkCreateAsync(
            [Extras(At(1), new() { ["xdripjs"] = new { state = 6, stateString = (string?)null, voltagea = (double?)null, voltageb = (double?)null } })],
            WriteOrigin.Live);
        await repository.BulkCreateAsync([Rig(At(2), "rig-a", "A")], WriteOrigin.Live);

        var write = await repository.CreateUnlessHeldAsync(
        [
            Rig(At(1), "rig-a", "A"),
            Rig(At(2), "rig-a", "A"),
            Rig(At(2), "rig-b", "A"),
            Rig(At(2), "rig-a", "B"),
            Rig(At(1), "rig-a", "A", state: 7),
        ], WriteOrigin.Live);

        write.Held.Select(f => f is not null).Should().Equal(true, true, false, false, false);

        static DeviceStatusExtras Rig(DateTime at, string device, string txId, int state = 6)
        {
            var extras = Extras(at, new()
            {
                ["xdripjs"] = new XDripJsStatus
                {
                    State = state,
                    ExtensionData = new() { ["txId"] = System.Text.Json.JsonSerializer.SerializeToElement(txId) },
                },
            });
            extras.Device = device;
            return extras;
        }
    }

    [Fact]
    public async Task GetNewestAsync_ReadsTheNewestSinceStoredByOfTheDeviceAndSourceOnly()
    {
        await using var store = await OpenAsync();
        var reports = Reports(store);
        await reports.BulkCreateAsync(
        [
            Report(At(0)),
            Report(At(5)),
            Report(At(9), SensorState.Ok),
            Report(At(13), dataSource: "nightscout"),
            Report(At(14), device: "CareLink Guardian"),
        ], WriteOrigin.Live);
        var deleted = Report(At(15));
        await reports.BulkCreateAsync([deleted], WriteOrigin.Live);
        await reports.DeleteByCorrelationIdAsync(deleted.CorrelationId!.Value, WriteOrigin.Live);
        store.Recorder.Clear();

        var newest = await reports.GetNewestAsync(CareLinkDevice, CareLinkSource, At(5), Later);
        var tooOld = await reports.GetNewestAsync(CareLinkDevice, CareLinkSource, At(10), Later);
        var notStoredYet = await reports.GetNewestAsync(CareLinkDevice, CareLinkSource, At(5), At(10));

        store.Recorder.Count("SELECT").Should().Be(3);
        newest!.Report.Should().Match<SensorStateReport>(r =>
            r.Timestamp == At(9) && r.State == SensorState.Ok
            && r.ReportedField == SensorStateReport.CareLinkField && r.ReportedValue == "NO_ERROR_MESSAGE" && r.CreatedAt != default,
            "a deleted row and another device's or source's are not read");
        newest.ArrivedAt.Should().Be(At(9), "a report dated before it was stored arrived at its timestamp");
        tooOld.Should().BeNull("a report dated before the instant asked from is not read");
        notStoredYet.Should().BeNull("a row stored after the instant read was not there then");
    }

    [Fact]
    public async Task GetWindowAsync_AnswersEveryInstantOfTheWindowAsGetNewestAsyncDoes()
    {
        await using var store = await OpenAsync();
        var reports = Reports(store);
        var (lower, higher) = Ids();
        var now = DateTime.UtcNow;
        var longDevice = "CareLink ".PadRight(300, 'x');
        await reports.BulkCreateAsync(
        [
            Report(now.AddMinutes(-9)),
            Report(now.AddMinutes(-7), SensorState.Ok, id: lower),
            Report(now.AddMinutes(-7), SensorState.Error, id: higher),
            Report(now.AddMinutes(-5), state: null),
            Report(now.AddMinutes(-4), dataSource: "nightscout"),
            Report(now.AddMinutes(-3), device: "CareLink Guardian"),
            Report(now.AddMinutes(-3), device: longDevice),
        ], WriteOrigin.Live);
        await reports.BulkCreateAsync([Report(now.AddMinutes(2), SensorState.Error)], WriteOrigin.Live);
        await reports.BulkCreateAsync([Report(now.AddMinutes(1), SensorState.Ok)], WriteOrigin.Live);
        var deleted = Report(now.AddMinutes(-1));
        await reports.BulkCreateAsync([deleted], WriteOrigin.Live);
        await reports.DeleteByCorrelationIdAsync(deleted.CorrelationId!.Value, WriteOrigin.Live);
        var stored = (await reports.GetWindowAsync(now.AddMinutes(-30), Later)).Select(r => r.Report.CreatedAt).Order().ToList();
        store.Recorder.Clear();

        var window = await reports.GetWindowAsync(now.AddMinutes(-30), Later);

        store.Recorder.Count("SELECT").Should().Be(1);
        DateTime[] instants = [stored[0].AddMilliseconds(-1), .. stored, Later];
        var found = 0;
        foreach (var asOf in instants)
            foreach (var since in new[] { -30, -8, -6, -2, 0 }.Select(m => now.AddMinutes(m)))
                foreach (var (device, source) in new[] { (CareLinkDevice, CareLinkSource), (CareLinkDevice, "nightscout"), ("CareLink Guardian", CareLinkSource), (longDevice, CareLinkSource), ("other", "other") })
                {
                    var newest = await reports.GetNewestAsync(device, source, since, asOf);
                    window.NewestOf(device, source, since, asOf).Should().BeEquivalentTo(newest, $"{device} {source} {since:O} {asOf:O}");
                    found += newest is null ? 0 : 1;
                }
        window.NewestOf(longDevice, CareLinkSource, now.AddMinutes(-30), Later).Should().NotBeNull();
        found.Should().BeGreaterThan(20);
    }

    [Theory]
    [InlineData(SensorState.Error)]
    [InlineData(SensorState.Ok)]
    public async Task GetNewestAsync_ANewerReportWithNoStateIsTheNewest(SensorState older)
    {
        await using var store = await OpenAsync();
        var reports = Reports(store);
        await reports.BulkCreateAsync([Report(At(5), older), Report(At(6), state: null)], WriteOrigin.Live);

        var newest = await reports.GetNewestAsync(CareLinkDevice, CareLinkSource, At(0), Later);

        newest!.Report.Timestamp.Should().Be(At(6));
        newest.Report.State.Should().BeNull("the older state does not stand in for a value outside the allowlist");
    }

    [Fact]
    public async Task AReportThatStatesNoSensorStateDoesNotReplaceTheOlderState()
    {
        await using var store = await OpenAsync();
        var reports = Reports(store);
        await reports.BulkCreateAsync([Report(At(5), SensorState.Error), Readings(At(6), battery: 71)], WriteOrigin.Live);

        var newest = await reports.GetNewestAsync(CareLinkDevice, CareLinkSource, At(0), Later);
        var window = await reports.GetWindowAsync(At(0), Later);

        newest!.Report.State.Should().Be(SensorState.Error);
        window.Should().ContainSingle().Which.Report.State.Should().Be(SensorState.Error);
    }

    [Fact]
    public async Task GetLastReadingsAsync_FindsEachReadingOnItsOwnAtAnyAge()
    {
        await using var store = await OpenAsync();
        var reports = Reports(store);
        await reports.BulkCreateAsync(
        [
            Readings(At(0), battery: 90, lifeLeft: 500),
            Readings(At(5), lifeLeft: 400),
            Readings(At(7), battery: 71, source: "nightscout"),
            Readings(At(8), lifeLeft: 300),
            Report(At(9), SensorState.Ok),
        ], WriteOrigin.Live);
        var deleted = Readings(At(10), battery: 1, lifeLeft: 1);
        await reports.BulkCreateAsync([deleted], WriteOrigin.Live);
        await reports.DeleteByCorrelationIdAsync(deleted.CorrelationId!.Value, WriteOrigin.Live);

        var last = await reports.GetLastReadingsAsync();

        last.TransmitterBatteryPercent.Should().Be(new SensorReading(71, At(7)));
        last.SensorLifeLeftMinutes.Should().Be(new SensorReading(300, At(8)));
    }

    [Fact]
    public async Task GetLastReadingsAsync_AReadingDatedAheadDoesNotOutrankANewerOne()
    {
        await using var store = await OpenAsync();
        var reports = Reports(store);
        var now = DateTime.UtcNow;
        await reports.BulkCreateAsync([Readings(now.AddDays(2), battery: 90)], WriteOrigin.Live);
        await reports.BulkCreateAsync([Readings(now.AddDays(1), battery: 71)], WriteOrigin.Live);

        var last = await reports.GetLastReadingsAsync();

        last.TransmitterBatteryPercent!.Value.Should().Be(71);
        last.TransmitterBatteryPercent.ArrivedAt.Should().BeCloseTo(now, TimeSpan.FromMinutes(1), "it arrived when it was stored");
        last.SensorLifeLeftMinutes.Should().BeNull();
    }

    [Fact]
    public async Task GetNewestAsync_OrdersByArrivalNotTimestamp()
    {
        await using var store = await OpenAsync();
        var reports = Reports(store);
        var now = DateTime.UtcNow;
        await reports.BulkCreateAsync([Report(now.AddMinutes(2), SensorState.Error)], WriteOrigin.Live);
        await reports.BulkCreateAsync([Report(now.AddMinutes(1), SensorState.Ok)], WriteOrigin.Live);

        var newest = await reports.GetNewestAsync(CareLinkDevice, CareLinkSource, now.AddMinutes(-5), Later);

        newest!.Report.State.Should().Be(SensorState.Ok, "the error is dated ahead, but the ok was stored after it");
        newest.ArrivedAt.Should().Be(newest.Report.CreatedAt, "a report dated ahead arrived when it was stored");
    }

    [Theory]
    [InlineData(8, true)]
    [InlineData(3, true)]
    [InlineData(-3, false)]
    public async Task GetNewestAsync_ReadsAReportAtTheWriteThatStoresItAndCountsItFromItsArrival(
        double minutesFromStore, bool arrivedWhenStored)
    {
        await using var store = await OpenAsync();
        var reports = Reports(store);
        var stored = DateTime.UtcNow;
        var dated = stored.AddMinutes(minutesFromStore);
        await reports.BulkCreateAsync([Report(dated, SensorState.Error)], WriteOrigin.Live);

        var newest = await reports.GetNewestAsync(CareLinkDevice, CareLinkSource, stored.AddMinutes(-11), Later);

        newest.Should().NotBeNull("a report dated beyond the clock tolerance is visible once it is stored");
        newest!.ArrivedAt.Should().BeCloseTo(
            arrivedWhenStored ? newest.Report.CreatedAt : dated, TimeSpan.FromMilliseconds(1));
    }

    [Theory]
    [InlineData(SensorState.Error)]
    [InlineData(null)]
    public async Task GetNewestAsync_OfReportsThatArrivedTogether_TakesOneThatIsNotOk(SensorState? notOk)
    {
        await using var store = await OpenAsync();
        var reports = Reports(store);
        var (lower, higher) = Ids();
        await reports.BulkCreateAsync(
            [Report(At(5), SensorState.Ok, id: lower), Report(At(5), notOk, id: higher)], WriteOrigin.Live);

        var newest = await reports.GetNewestAsync(CareLinkDevice, CareLinkSource, At(0), Later);

        newest!.Report.Id.Should().Be(higher, "ok ranks last of reports that arrived together");
    }

    [Fact]
    public async Task GetNewestAsync_OfReportsThatArrivedTogether_TakesAStateThatIsNotOkOverNoState()
    {
        await using var store = await OpenAsync();
        var reports = Reports(store);
        var (lower, higher) = Ids();
        await reports.BulkCreateAsync(
            [Report(At(5), state: null, id: lower), Report(At(5), SensorState.Error, id: higher)], WriteOrigin.Live);

        var newest = await reports.GetNewestAsync(CareLinkDevice, CareLinkSource, At(0), Later);

        newest!.Report.State.Should().Be(SensorState.Error, "a report that flagged the sensor is not outvoted by one that arrived with it");
    }

    [Fact]
    public async Task GetNewestAsync_OfReportsThatArrivedTogether_TakesTheLowerId()
    {
        await using var store = await OpenAsync();
        var reports = Reports(store);
        var (lower, higher) = Ids();
        await reports.BulkCreateAsync(
            [Report(At(5), SensorState.Error, id: higher), Report(At(5), SensorState.Expired, id: lower)], WriteOrigin.Live);

        var newest = await reports.GetNewestAsync(CareLinkDevice, CareLinkSource, At(0), Later);

        newest!.Report.Id.Should().Be(lower);
    }

    [Fact]
    public async Task A_tenant_with_only_extras_stored_before_reports_existed_reads_no_sensor_state()
    {
        await using var store = await OpenAsync();
        var extras = new DeviceStatusExtrasRepository(store.Factory, new SystemAuditContext(), NullLogger<DeviceStatusExtrasRepository>.Instance);
        await extras.BulkCreateAsync(
        [
            Extras(At(5), new() { ["cgm"] = new Dictionary<string, object?> { ["sensorState"] = "NO_ERROR_MESSAGE" } }),
            Extras(At(6), new() { ["xdripjs"] = new Dictionary<string, object?> { ["state"] = 6 } }),
        ], WriteOrigin.Live);
        var read = await Reports(store).GetNewestAsync(CareLinkDevice, CareLinkSource, At(0), Later);

        read.Should().BeNull("an extras row states nothing to alerts, so the state is absent and never ok");
    }

    [Fact]
    public async Task A_write_or_delete_of_a_report_announces_the_type()
    {
        await using var store = await OpenAsync();
        var changes = new RecordingRecordChanges();
        var reports = new SensorStateReportRepository(
            store.Factory, new SystemAuditContext(), NullLogger<SensorStateReportRepository>.Instance, changes);

        var report = Report(At(3));
        await reports.BulkCreateAsync([report], WriteOrigin.Backfill);
        var afterWrite = changes.Changes.Count;
        await reports.BulkCreateAsync([report], WriteOrigin.Live);
        var afterResend = changes.Changes.Count;
        await reports.DeleteByCorrelationIdAsync(report.CorrelationId!.Value, WriteOrigin.Live);

        afterWrite.Should().BePositive("a backfilled write announces the type as a live one does");
        afterResend.Should().Be(afterWrite, "a re-upload the stored row holds writes nothing");
        changes.Changes.Count.Should().BeGreaterThan(afterResend, "a delete announces the type");
        changes.Changes.Select(c => c.RecordType).Should().OnlyContain(t => t == typeof(SensorStateReport));
    }

    [Fact]
    public async Task A_report_a_grant_backed_credential_writes_carries_its_grant()
    {
        await using var store = await OpenAsync();
        var grant = Guid.NewGuid();
        var actor = new TestAuditActor
        {
            TokenId = grant,
            AuthType = nameof(Nocturne.Core.Models.Authorization.AuthType.DirectGrant),
            Endpoint = "POST /api/v1/devicestatus",
        };
        store.Context.AttributedTo(actor);
        var reports = new SensorStateReportRepository(store.Factory, actor, NullLogger<SensorStateReportRepository>.Instance);

        await reports.BulkCreateAsync([Report(At(1))], WriteOrigin.Live);

        (await store.Context.SensorStateReports.AsNoTracking().SingleAsync()).WriterGrantId.Should().Be(grant);
    }

    [Fact]
    public async Task UpdateStateSpansAsync_MatchesTheOriginalIdBeforeTheUuid()
    {
        await using var store = await OpenAsync();
        var spans = Spans(store.Factory);
        await spans.BulkUpsertAsync([Span("tt", At(0), At(1), "by-uuid")], WriteOrigin.Live);
        var uuid = (await store.Context.StateSpans.AsNoTracking().SingleAsync(s => s.LegacyId == "by-uuid")).Id.ToString();
        await spans.BulkUpsertAsync([Span("tt", At(2), At(3), uuid)], WriteOrigin.Live);

        var written = await spans.UpdateStateSpansAsync([new StateSpan
        {
            Id = uuid, Category = StateSpanCategory.TemporaryTarget, State = "Custom",
            StartTimestamp = At(2), EndTimestamp = At(9), OriginalId = uuid,
        }], WriteOrigin.Live);

        written.Should().ContainSingle().Which!.EndTimestamp.Should().Be(At(9));
        var rows = await store.Context.StateSpans.AsNoTracking().ToDictionaryAsync(s => s.LegacyId!);
        rows[uuid].EndTimestamp.Should().Be(At(9), "the span whose original id is the uuid is the one updated");
        rows["by-uuid"].EndTimestamp.Should().Be(At(1));
    }

    [Fact]
    public async Task GetStateSpansAroundAsync_ReadsTheWindowOpenSpansAndOnlyTheFirstFollowingPerSource()
    {
        await using var store = await OpenAsync();
        var spans = Spans(store.Factory);
        await spans.BulkUpsertAsync(
        [
            Span("before", At(1), At(2), "ended-before", "phone"),
            Span("overlapping", At(5), At(15), "overlapping", "phone"),
            Span("open", At(100), null, "open-later", "pump"),
            .. Enumerable.Range(0, 20).Select(i => Span($"later-{i}", At(30 + i), At(30 + i).AddSeconds(30), $"phone-later-{i}", "phone")),
            .. Enumerable.Range(0, 5).Select(i => Span($"other-{i}", At(60 + i), At(60 + i).AddSeconds(30), $"watch-later-{i}", "watch")),
        ], WriteOrigin.Live);
        store.Recorder.Clear();

        var around = await spans.GetStateSpansAroundAsync(
            StateSpanCategory.TemporaryTarget, from: At(10), through: At(20), followingSources: ["phone"], following: 3);

        store.Recorder.Count("SELECT").Should().Be(1);
        around.Select(s => s.OriginalId).Should().BeEquivalentTo(
            ["overlapping", "open-later", "phone-later-0", "phone-later-1", "phone-later-2"],
            "a history of later spans is read only as far as the first three of each observing source");
    }

    [Fact]
    public async Task GetStateSpansAroundAsync_OfFollowingSpansThatStartTogether_ReadsTheLowerIdFirst()
    {
        await using var store = await OpenAsync();
        var spans = Spans(store.Factory);
        await spans.BulkUpsertAsync(
        [
            Span("a", At(30), At(31), "together-a", "phone"),
            Span("b", At(30), At(31), "together-b", "phone"),
        ], WriteOrigin.Live);
        var lower = (await store.Context.StateSpans.AsNoTracking().ToListAsync())
            .MinBy(s => s.Id.ToString("D"), StringComparer.Ordinal)!.LegacyId;

        var around = await spans.GetStateSpansAroundAsync(
            StateSpanCategory.TemporaryTarget, from: At(10), through: At(20), followingSources: ["phone"], following: 1);

        around.Should().ContainSingle().Which.OriginalId.Should().Be(lower);
    }

    [Fact]
    public async Task GetStateSpansAroundAsync_ReadsDuplicateFlaggedSpans()
    {
        await using var store = await OpenAsync();
        var spans = Spans(store.Factory);
        await spans.BulkUpsertAsync(
        [
            Span("overlapping", At(5), At(15), "hidden-overlapping", "phone"),
            Span("later", At(30), At(31), "hidden-later", "phone"),
        ], WriteOrigin.Live);
        await store.Context.Database.ExecuteSqlAsync($"UPDATE state_spans SET is_duplicate = true");

        var around = await spans.GetStateSpansAroundAsync(
            StateSpanCategory.TemporaryTarget, from: At(10), through: At(20), followingSources: ["phone"], following: 1);

        around.Select(s => s.OriginalId).Should().BeEquivalentTo(
            ["hidden-overlapping", "hidden-later"], "a fold keys and covers by the spans the unique original-id index holds");
    }

    [Fact]
    public async Task GetStateSpansKeyedOrEndingAsync_ReadsTheSpansOfTheCategoryKeyedOrEndingAsAsked_InOneStatement()
    {
        await using var store = await OpenAsync();
        var spans = Spans(store.Factory);
        await spans.BulkUpsertAsync(
        [
            Span("asked", At(1), At(2), "asked"),
            Span("also-asked", At(500), null, "also-asked"),
            Span("not-asked", At(3), At(4), "not-asked"),
            Span("starts-before-the-ends", At(5), At(10), "starts-before-the-ends"),
            Span("ends-elsewhere", At(12), At(15), "ends-elsewhere"),
            Span("ends-as-asked", At(16), At(20), "ends-as-asked"),
        ], WriteOrigin.Live);
        await spans.BulkUpsertAsync(
        [
            new StateSpan
            {
                Category = StateSpanCategory.PumpMode, State = "Suspended", StartTimestamp = At(1), OriginalId = "other-category",
            },
        ], WriteOrigin.Live);
        store.Recorder.Clear();

        var read = await spans.GetStateSpansKeyedOrEndingAsync(
            StateSpanCategory.TemporaryTarget, ["asked", "also-asked", "other-category", "missing"], [At(10), At(20)], []);

        store.Recorder.Count("SELECT").Should().Be(1);
        read.Select(s => s.OriginalId).Should().BeEquivalentTo(
            ["asked", "also-asked", "ends-as-asked"],
            "a span ending as asked is read only when it starts no earlier than the first end");
    }

    /// <summary>
    /// Asked for the start of the open span dated ahead, the read follows the spans the store ended back to the
    /// first end asked. A span ended where a chain span starts by its own end, not by the store, is not read.
    /// </summary>
    [Fact]
    public async Task GetStateSpansKeyedOrEndingAsync_ReadsTheChainTheStoreEnded_InOneStatement()
    {
        await using var store = await OpenAsync();
        var spans = Spans(store.Factory);
        await SeedAheadChainAsync(spans);
        await spans.BulkUpsertAsync([Mode("ended-by-itself", "Suspended", At(110), At(120))], WriteOrigin.Live);
        store.Recorder.Clear();

        var read = await spans.GetStateSpansKeyedOrEndingAsync(StateSpanCategory.PumpMode, [], [At(10), At(160)], []);

        store.Recorder.Count("SELECT").Should().Be(1);
        read.Select(s => s.OriginalId).Should().BeEquivalentTo(
            ["ahead-0", "ahead-1", "ahead-2"],
            "the real span starts before the first end, and the suspension ended itself");
    }

    [Fact]
    public async Task GetStateSpansKeyedOrEndingAsync_StopsAtADeletedLink()
    {
        await using var store = await OpenAsync();
        var spans = Spans(store.Factory);
        await SeedAheadChainAsync(spans);
        await store.Context.Database.ExecuteSqlAsync($"UPDATE state_spans SET deleted_at = now() WHERE original_id = 'ahead-1'");

        var read = await spans.GetStateSpansKeyedOrEndingAsync(StateSpanCategory.PumpMode, [], [At(10), At(160)], []);

        read.Select(s => s.OriginalId).Should().BeEquivalentTo(["ahead-2"], "the span before the dead link is reached only through it");
    }

    [Fact]
    public async Task GetStateSpansKeyedOrEndingAsync_ReadsThroughADuplicateFlaggedLink()
    {
        await using var store = await OpenAsync();
        var spans = Spans(store.Factory);
        await SeedAheadChainAsync(spans);
        await store.Context.Database.ExecuteSqlAsync($"UPDATE state_spans SET is_duplicate = true WHERE original_id = 'ahead-1'");

        var read = await spans.GetStateSpansKeyedOrEndingAsync(StateSpanCategory.PumpMode, [], [At(10), At(160)], []);

        read.Select(s => s.OriginalId).Should().BeEquivalentTo(
            ["ahead-0", "ahead-1", "ahead-2"], "a duplicate-flagged span still holds its key and its place in the chain");
    }

    [Fact]
    public async Task GetStateSpansKeyedOrEndingAsync_FollowsTheChainFromAKeyedSpan_InOneStatement()
    {
        await using var store = await OpenAsync();
        var spans = Spans(store.Factory);
        await SeedAheadChainAsync(spans);
        store.Recorder.Clear();

        var read = await spans.GetStateSpansKeyedOrEndingAsync(StateSpanCategory.PumpMode, ["ahead-3"], [At(10)], []);

        store.Recorder.Count("SELECT").Should().Be(1);
        read.Select(s => s.OriginalId).Should().BeEquivalentTo(["ahead-0", "ahead-1", "ahead-2", "ahead-3"]);
    }

    [Fact]
    public async Task GetStateSpansKeyedOrEndingAsync_WithNoEndsAsked_ReadsOnlyTheKeyedSpans()
    {
        await using var store = await OpenAsync();
        var spans = Spans(store.Factory);
        await SeedAheadChainAsync(spans);

        var read = await spans.GetStateSpansKeyedOrEndingAsync(StateSpanCategory.PumpMode, ["ahead-3"], [], []);

        read.Select(s => s.OriginalId).Should().BeEquivalentTo(["ahead-3"], "a chain is bounded below by the first end asked");
    }

    /// <summary>
    /// Asked for the first suspension after a time, the read finds it past any number of other spans, ended or
    /// open, stored in any case, and only the first after each time, in one statement. A hidden copy, a deleted
    /// suspension and a span of another category in the state are not read.
    /// </summary>
    [Fact]
    public async Task GetStateSpansKeyedOrEndingAsync_ReadsTheFirstSuspensionAfterEachTime_InOneStatement()
    {
        await using var store = await OpenAsync();
        var spans = Spans(store.Factory);
        for (var i = 0; i < 12; i++)
            await spans.BulkUpsertAsync([Mode($"mode-{i}", i % 2 == 0 ? "Automatic" : "Manual", At(5 + 10 * i), At(15 + 10 * i))], WriteOrigin.Live);
        await spans.BulkUpsertAsync(
        [
            Mode("before", "Suspended", At(-20), At(-10)),
            Mode("hidden-copy", "Suspended", At(140), At(141)),
            Mode("deleted", "Suspended", At(142), At(143)),
            new StateSpan
            {
                Category = StateSpanCategory.TemporaryTarget,
                State = "Suspended",
                StartTimestamp = At(144),
                EndTimestamp = At(145),
                OriginalId = "other-category",
            },
            Mode("ended", "suspended", At(150), At(160)),
            Mode("later", "Suspended", At(170), At(180)),
            Mode("open", "Suspended", At(300)),
        ], WriteOrigin.Live);
        await store.Context.Database.ExecuteSqlAsync($"UPDATE state_spans SET is_duplicate = true WHERE original_id = 'hidden-copy'");
        await store.Context.Database.ExecuteSqlAsync($"UPDATE state_spans SET deleted_at = now() WHERE original_id = 'deleted'");
        store.Recorder.Clear();

        var read = await spans.GetStateSpansKeyedOrEndingAsync(StateSpanCategory.PumpMode, [], [], [At(0), At(200)]);

        store.Recorder.Count("SELECT").Should().Be(1);
        read.Select(s => s.OriginalId).Should().BeEquivalentTo(["ended", "open"]);
    }

    /// <summary>
    /// The first delivering snapshot after each time, strictly after it, other than a deleted one, one that does not say, those left
    /// out and those stored after the instant read, in one statement whatever the number of times.
    /// </summary>
    [Fact]
    public async Task GetFirstDeliveringAfterAsync_ReadsTheFirstDeliveringSnapshotAfterEachTime_InOneStatement()
    {
        await using var store = await OpenAsync();
        var suspended = Snapshot(store, At(5), suspended: true);
        var deleted = Snapshot(store, At(8), suspended: false);
        var left = Snapshot(store, At(9), suspended: false);
        var unset = Snapshot(store, At(7), suspended: null);
        var first = Snapshot(store, At(10), suspended: false);
        var storedLater = Snapshot(store, At(15), suspended: false);
        var second = Snapshot(store, At(20), suspended: false);
        store.Context.PumpSnapshots.AddRange(suspended, unset, deleted, left, first, storedLater, second);
        await store.Context.SaveChangesAsync();
        await store.Context.Database.ExecuteSqlAsync($"UPDATE pump_snapshots SET deleted_at = now() WHERE id = {deleted.Id}");
        await store.Context.Database.ExecuteSqlAsync(
            $"UPDATE pump_snapshots SET sys_created_at = now() + interval '1 hour' WHERE id = {storedLater.Id}");
        store.Recorder.Clear();

        var read = await Snapshots(store).GetFirstDeliveringAfterAsync(
            [At(0), At(10), At(10), At(30)], [left.Id], storedBy: DateTime.UtcNow.AddMinutes(1));

        store.Recorder.Count("SELECT").Should().Be(1);
        read.Select(s => s.Id).Should().BeEquivalentTo([first.Id, second.Id]);
    }

    [Fact]
    public async Task GetFirstDeliveringAfterAsync_OfSnapshotsDatedTogether_ReadsTheLowerId()
    {
        await using var store = await OpenAsync();
        var (lower, higher) = Ids();
        store.Context.PumpSnapshots.AddRange(
            Snapshot(store, At(10), suspended: false, higher), Snapshot(store, At(10), suspended: false, lower));
        await store.Context.SaveChangesAsync();

        var read = await Snapshots(store).GetFirstDeliveringAfterAsync([At(0)], []);

        read.Should().ContainSingle().Which.Id.Should().Be(lower);
    }

    /// <summary>
    /// The first resume after each time, strictly after it, of the events the suspension fold reads, other
    /// than a deleted one, those left out and those stored after the instant read, in one statement.
    /// </summary>
    [Fact]
    public async Task GetFirstKeyedAfterAsync_ReadsTheFirstKeyedResumeAfterEachTime_InOneStatement()
    {
        await using var store = await OpenAsync();
        var suspend = Event(store, At(5), DeviceEventType.PumpSuspend);
        var mirrored = Event(store, At(6), DeviceEventType.PumpResume);
        mirrored.DataSource = DataSources.NocturneRemoteConnector;
        var noLegacyId = Event(store, At(7), DeviceEventType.PumpResume, legacyId: "");
        var deleted = Event(store, At(8), DeviceEventType.PumpResume);
        var left = Event(store, At(9), DeviceEventType.PumpResume);
        var first = Event(store, At(10), DeviceEventType.PumpResume, correlated: false);
        var storedLater = Event(store, At(15), DeviceEventType.PumpResume);
        var second = Event(store, At(20), DeviceEventType.PumpResume);
        store.Context.DeviceEvents.AddRange(suspend, mirrored, noLegacyId, deleted, left, first, storedLater, second);
        await store.Context.SaveChangesAsync();
        await store.Context.Database.ExecuteSqlAsync($"UPDATE device_events SET deleted_at = now() WHERE id = {deleted.Id}");
        await store.Context.Database.ExecuteSqlAsync(
            $"UPDATE device_events SET sys_created_at = now() + interval '1 hour' WHERE id = {storedLater.Id}");
        store.Recorder.Clear();

        var read = await Events(store).GetFirstKeyedAfterAsync(
            DeviceEventType.PumpResume, [At(0), At(10), At(10), At(30)], [left.Id], storedBy: DateTime.UtcNow.AddMinutes(1));

        store.Recorder.Count("SELECT").Should().Be(1);
        read.Select(e => e.Id).Should().BeEquivalentTo([first.Id, second.Id]);
    }

    [Fact]
    public async Task GetFirstKeyedAfterAsync_OfResumesDatedTogether_ReadsTheLowerId()
    {
        await using var store = await OpenAsync();
        var (lower, higher) = Ids();
        store.Context.DeviceEvents.AddRange(
            Event(store, At(10), DeviceEventType.PumpResume, id: higher), Event(store, At(10), DeviceEventType.PumpResume, id: lower));
        await store.Context.SaveChangesAsync();

        var read = await Events(store).GetFirstKeyedAfterAsync(DeviceEventType.PumpResume, [At(0)], []);

        read.Should().ContainSingle().Which.Id.Should().Be(lower);
    }

    /// <summary>
    /// The ids each probe leaves out can be as many as a backfill's records, so a list long enough to hash has the
    /// probe planned for its arrays, and a shorter one does not.
    /// </summary>
    [Theory]
    [InlineData(9, 1)]
    [InlineData(8, 0)]
    public async Task TheFirstAfterReads_PlanALongListLeftOutForItsArrays(int leftOut, int planned)
    {
        await using var store = await OpenAsync();
        Guid[] except = [.. Enumerable.Range(0, leftOut).Select(_ => Guid.CreateVersion7())];
        store.Recorder.Clear();

        await Snapshots(store).GetFirstDeliveringAfterAsync([At(0)], except);
        await Events(store).GetFirstKeyedAfterAsync(DeviceEventType.PumpResume, [At(0)], except);

        store.Recorder.Count("SET LOCAL plan_cache_mode").Should().Be(2 * planned);
    }

    private static PumpSnapshotEntity Snapshot(Store store, DateTime at, bool? suspended, Guid? id = null) => new()
    {
        Id = id ?? Guid.CreateVersion7(),
        TenantId = store.Context.TenantId,
        Timestamp = at,
        Suspended = suspended,
        UtcOffset = 0,
    };

    private static DeviceEventEntity Event(
        Store store, DateTime at, DeviceEventType type, bool correlated = true, string? legacyId = null, Guid? id = null)
    {
        var eventId = id ?? Guid.CreateVersion7();
        return new DeviceEventEntity
        {
            Id = eventId,
            TenantId = store.Context.TenantId,
            Timestamp = at,
            EventType = type.ToString(),
            LegacyId = legacyId ?? eventId.ToString("N"),
            CorrelationId = correlated ? Guid.NewGuid() : null,
        };
    }

    private static PumpSnapshotRepository Snapshots(Store store) =>
        new(store.Factory, new SystemAuditContext(), NullLogger<PumpSnapshotRepository>.Instance);

    private static DeviceEventRepository Events(Store store) =>
        new(store.Factory, new Mock<IDuplicateLinker>().Object, new SystemAuditContext(), NullLogger<DeviceEventRepository>.Instance);

    /// <summary>A real Automatic span, then four spans dated ahead that the store ends each at the next one's start.</summary>
    private static async Task SeedAheadChainAsync(StateSpanRepository spans)
    {
        await spans.BulkUpsertAsync([Mode("real", "Automatic", At(0))], WriteOrigin.Live);
        for (var i = 0; i < 4; i++)
            await spans.BulkUpsertAsync([Mode($"ahead-{i}", i % 2 == 0 ? "Manual" : "Automatic", At(100 + 20 * i))], WriteOrigin.Live);
    }

    private static StateSpan Mode(string originalId, string state, DateTime start, DateTime? end = null) => new()
    {
        Category = StateSpanCategory.PumpMode, State = state, StartTimestamp = start, EndTimestamp = end, OriginalId = originalId,
    };

    private static Device Device(DeviceCategory category, string type, string serial) => new()
    {
        Id = Guid.CreateVersion7(), Category = category, Type = type, Serial = serial,
        FirstSeenTimestamp = Start, LastSeenTimestamp = Start,
    };

    private const string CareLinkDevice = "CareLink MiniMed 780G";
    private const string CareLinkSource = "carelink-connector";

    private static DeviceStatusExtras Extras(DateTime at, Dictionary<string, object?> extras) => new()
    {
        CorrelationId = Guid.CreateVersion7(), Timestamp = at, Extras = extras,
    };

    private static DateTime Later => DateTime.UtcNow.AddHours(1);

    /// <summary>Two fresh ids that differ only in their last digit, so PostgreSQL orders them as named.</summary>
    private static (Guid Lower, Guid Higher) Ids()
    {
        var stem = Guid.CreateVersion7().ToString("D")[..^1];
        return (Guid.Parse(stem + "1"), Guid.Parse(stem + "2"));
    }

    private static SensorStateReportRepository Reports(Store store) =>
        new(store.Factory, new SystemAuditContext(), NullLogger<SensorStateReportRepository>.Instance);

    private static SensorStateReport Report(
        DateTime at, SensorState? state = SensorState.WarmingUp, string dataSource = CareLinkSource, string device = CareLinkDevice,
        Guid? id = null) => new()
    {
        Id = id ?? Guid.Empty,
        CorrelationId = Guid.CreateVersion7(),
        Timestamp = at,
        State = state,
        ReportedField = SensorStateReport.CareLinkField,
        ReportedValue = state == SensorState.Ok ? "NO_ERROR_MESSAGE" : "WARM_UP",
        DataSource = dataSource,
        Device = device,
    };

    private static SensorStateReport Readings(
        DateTime at, int? battery = null, int? lifeLeft = null, string source = CareLinkSource) => new()
    {
        CorrelationId = Guid.CreateVersion7(),
        Timestamp = at,
        TransmitterBatteryPercent = battery,
        SensorLifeLeftMinutes = lifeLeft,
        DataSource = source,
        Device = CareLinkDevice,
    };

    private static StateSpan Span(string name, DateTime start, DateTime? end, string originalId, string? source = null) => new()
    {
        Category = StateSpanCategory.TemporaryTarget,
        State = "Custom",
        StartTimestamp = start,
        EndTimestamp = end,
        Source = source,
        OriginalId = originalId,
        Metadata = new() { ["name"] = name },
    };

    private static StateSpanRepository Spans(INocturneDbContextFactory factory) =>
        new(factory, new Mock<IDuplicateLinker>().Object, new SystemAuditContext(), NullLogger<StateSpanRepository>.Instance);

    private static async Task<Dictionary<DateTime, Guid>> SeedApsAsync(ApsSnapshotRepository aps, string device, int[] minutes)
    {
        var written = await aps.BulkCreateAsync(
            [.. minutes.Select(m => new ApsSnapshot { Timestamp = At(m), Device = device, AidAlgorithm = AidAlgorithm.Loop })],
            WriteOrigin.Backfill);
        return written.ToDictionary(a => a.Timestamp, a => a.Id);
    }

    private async Task<Store> OpenAsync()
    {
        var tenant = Guid.NewGuid();
        await using (var migrator = await fx.OpenMigratorConnectionAsync())
            await migrator.SeedTenantAsync(tenant, $"dsbr-{tenant:N}", "device-status-batch-reads");

        var conn = await fx.OpenAppConnectionAsync();
        await conn.PinTenantAsync(tenant);

        var recorder = new StatementRecorder();
        var context = TestContexts.ContextOver(conn, tenant, recorder);
        return new Store(conn, context, recorder);
    }

    private sealed class Store(NpgsqlConnection connection, NocturneDbContext context, StatementRecorder recorder) : IAsyncDisposable
    {
        public NocturneDbContext Context { get; } = context;
        public StatementRecorder Recorder { get; } = recorder;
        public INocturneDbContextFactory Factory { get; } = new TestNocturneDbContextFactory(context);
        public ApsSnapshotRepository Aps =>
            new(Factory, new SystemAuditContext(), NullLogger<ApsSnapshotRepository>.Instance);

        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
