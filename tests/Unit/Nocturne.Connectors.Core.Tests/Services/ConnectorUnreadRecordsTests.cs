using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models.Connectors;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>What a run could not read is counted in its result and kept, however the run ends.</summary>
[Trait("Category", "Unit")]
public class ConnectorUnreadRecordsTests
{
    private static readonly UnreadRecord Dose = new(UnreadRecordKind.Insulin, "dose", new DateTime(2026, 9, 1, 8, 0, 0, DateTimeKind.Utc));

    [ConnectorRegistration("Probe", "probe", "PROBE", "Probe", Manufacturer = null, Relay = false)]
    private sealed class TestConfig : BaseConnectorConfiguration;

    private sealed class Probe(IConnectorPublisher publisher, Action<UnreadRecordLog> read) : BaseConnectorService<TestConfig>(
        new HttpClient(),
        new ConnectorServerResolver<TestConfig>(null, null, null),
        NullLogger<Probe>.Instance,
        new RecordingRetryDelayStrategy(),
        TimeProvider.System,
        publisher)
    {
        protected override string ConnectorSource => "probe-source";
        public override string ServiceName => "Probe";

        protected override Task<SyncResult> PerformSyncInternalAsync(
            SyncRequest request, TestConfig config, CancellationToken cancellationToken)
        {
            read(Unread);
            return Task.FromResult(new SyncResult { Success = true });
        }
    }

    private readonly Mock<IUnreadRecordKeeper> _keeper = new();
    private readonly List<(UnreadRecord[] LeftOut, string[] Read, bool Cancellable)> _kept = [];

    public ConnectorUnreadRecordsTests()
    {
        _keeper.Setup(k => k.StandingAsync("probe-source", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, UnreadRecordKind> { ["standing"] = UnreadRecordKind.Insulin });
        _keeper.Setup(k => k.KeepAsync(
                "probe-source", It.IsAny<IReadOnlyCollection<UnreadRecord>>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .Callback((string _, IReadOnlyCollection<UnreadRecord> leftOut, IReadOnlyCollection<string> read, CancellationToken ct) =>
                _kept.Add(([.. leftOut], [.. read], ct.CanBeCanceled)))
            .Returns(Task.CompletedTask);
    }

    private Task<SyncResult> RunAsync(Action<UnreadRecordLog> read, CancellationToken ct = default)
    {
        var publisher = new Mock<IConnectorPublisher>();
        publisher.SetupGet(p => p.IsAvailable).Returns(true);
        publisher.SetupGet(p => p.Unread).Returns(_keeper.Object);
        return new Probe(publisher.Object, read).SyncDataAsync(new TestConfig { Enabled = true }, ct);
    }

    [Fact]
    public async Task TheResultCountsEachKind()
    {
        var result = await RunAsync(log =>
        {
            log.AddLeftOut(Dose);
            log.AddLeftOut(new(UnreadRecordKind.Carbs, "carbs", null));
            log.AddLeftOut(new(UnreadRecordKind.Record, "record", null));
            log.AddLeftOut(new(UnreadRecordKind.BasalProgram, "program", null) { Name = "Day", IsActive = true });
        });

        result.DosesUnreadable.Should().Be(2);
        result.ItemsUnreadable.Should().Be(1);
        result.UnreadableBasalPrograms.Should().Equal(new UnreadableBasalProgram("Day", KeepsEarlierVersion: false, IsActive: true));
    }

    [Fact]
    public async Task WhatTheRunLeftOutAndReadIsKept()
    {
        await RunAsync(log =>
        {
            log.AddLeftOut(Dose);
            log.AddRead("standing");
        });

        var kept = _kept.Should().ContainSingle().Subject;
        kept.LeftOut.Should().Equal(Dose);
        kept.Read.Should().Equal("standing");
    }

    [Fact]
    public async Task ARunWithNothingToKeepStillCallsTheKeeper_WhichRepairsAnEarlierNotification()
    {
        await RunAsync(log => log.AddRead("other"));

        var kept = _kept.Should().ContainSingle().Subject;
        kept.LeftOut.Should().BeEmpty();
        kept.Read.Should().BeEmpty();
    }

    [Fact]
    public async Task ARunThatFailsAfterwardsStillKeepsWhatItLeftOut()
    {
        var result = await RunAsync(log =>
        {
            log.AddLeftOut(Dose);
            throw new InvalidOperationException("defect");
        });

        result.Success.Should().BeFalse();
        _kept.Should().ContainSingle().Which.LeftOut.Should().Equal(Dose);
    }

    [Fact]
    public async Task ACancelledRunKeepsItWithATokenThatIsNotCancelled()
    {
        using var stop = new CancellationTokenSource();
        var run = () => RunAsync(log =>
        {
            log.AddLeftOut(Dose);
            stop.Cancel();
            stop.Token.ThrowIfCancellationRequested();
        }, stop.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
        _kept.Should().ContainSingle().Which.Cancellable.Should().BeFalse();
    }

    [Fact]
    public async Task AStoreThatDoesNotAnswerDoesNotFailTheRun()
    {
        var down = new ConnectorStoreUnavailableException("down", new TimeoutException());
        _keeper.Setup(k => k.StandingAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(down);
        _keeper.Setup(k => k.KeepAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyCollection<UnreadRecord>>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(down);

        var result = await RunAsync(log => log.AddLeftOut(Dose));

        result.Success.Should().BeTrue();
        result.DosesUnreadable.Should().Be(1);
    }

    [Fact]
    public async Task ASecondRunOfOneServiceStartsEmpty()
    {
        var publisher = new Mock<IConnectorPublisher>();
        publisher.SetupGet(p => p.IsAvailable).Returns(true);
        publisher.SetupGet(p => p.Unread).Returns(_keeper.Object);
        var runs = 0;
        var probe = new Probe(publisher.Object, log =>
        {
            if (runs++ == 0)
                log.AddLeftOut(Dose);
        });

        await probe.SyncDataAsync(new TestConfig { Enabled = true });
        var second = await probe.SyncDataAsync(new TestConfig { Enabled = true });

        second.DosesUnreadable.Should().Be(0);
        _kept.Select(run => run.LeftOut.Length).Should().Equal(1, 0);
    }
}
