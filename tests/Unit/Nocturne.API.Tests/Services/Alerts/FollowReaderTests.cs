using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Models.Responses;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

[Trait("Category", "Unit")]
public class FollowReaderTests
{
    private static readonly DateTime Now = new(2026, 3, 4, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string[] Follower = [.. RoleSeeds.Permissions[RoleSeeds.Follower]];

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Mock<INocturneDbContextFactory> _contexts = new();
    private readonly Mock<ISensorGlucoseRepository> _glucose = new();
    private readonly Mock<IAlertRepository> _rules = new();
    private readonly Mock<IDndWindowRepository> _windows = new();
    private readonly Mock<IUploaderSnapshotRepository> _uploaders = new();
    private readonly List<SensorGlucose> _stored = [];

    public FollowReaderTests()
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase($"follow_reader_tests_{Guid.NewGuid()}")
            .Options;
        _contexts.Setup(f => f.CreateAsync(It.IsAny<CancellationToken>()))
            .Returns(() => ValueTask.FromResult(new NocturneDbContext(options) { TenantId = _tenantId }));
        _glucose
            .Setup(g => g.GetTrustedAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<int>(), true,
                It.IsAny<CancellationToken>(), null, GlucoseStreams.Canonical))
            .ReturnsAsync((DateTime? from, DateTime? to, int limit, int offset, bool _, CancellationToken _, string? _, GlucoseStreams _) =>
                [.. _stored.Where(r => (from is null || r.Timestamp >= from) && (to is null || r.Timestamp <= to))
                    .OrderByDescending(r => r.Timestamp).Skip(offset).Take(limit)]);
        _rules.Setup(r => r.GetRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _windows.Setup(w => w.GetActiveAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync([]);
    }

    [Fact]
    public async Task Every_part_that_fails_is_named_and_the_others_are_still_answered()
    {
        Store(minutesAgo: 5);
        _contexts.Setup(f => f.CreateAsync(It.IsAny<CancellationToken>())).Throws(new InvalidOperationException("down"));
        _uploaders.Setup(u => u.GetNewestOfDeviceAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException());
        _rules.Setup(r => r.GetRulesAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());

        var answer = await ReadAsync(since: null, Follower);

        answer.Readings.Status.Should().Be(FollowPartStatus.Read);
        answer.Readings.Items.Should().ContainSingle();
        answer.DndWindows.Status.Should().Be(FollowPartStatus.Read);
        answer.OpenAlerts.Status.Should().Be(FollowPartStatus.Failed);
        answer.OpenAlerts.Items.Should().BeNull();
        answer.AlertRules.Status.Should().Be(FollowPartStatus.Failed);
        answer.AlertRules.Version.Should().BeNull();
        answer.CheckIn.Status.Should().Be(FollowPartStatus.Failed);
    }

    [Fact]
    public async Task Readings_that_fail_have_no_list_and_no_start()
    {
        _glucose.Reset();
        _glucose
            .Setup(g => g.GetTrustedAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<GlucoseStreams>()))
            .ThrowsAsync(new TimeoutException());

        var readings = (await ReadAsync(since: null, Follower)).Readings;

        readings.Should().BeEquivalentTo(new FollowReadings { Status = FollowPartStatus.Failed });
        readings.Items.Should().BeNull();
    }

    [Fact]
    public async Task A_caller_that_gives_up_is_not_answered_as_a_failure()
    {
        using var gone = new CancellationTokenSource();
        await gone.CancelAsync();
        _rules.Setup(r => r.GetRulesAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new OperationCanceledException(gone.Token));

        var read = () => Reader().ReadAsync(null, Viewer([Scope.AlertsRead, Scope.GlucoseRead]), gone.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_part_the_caller_may_not_see_is_not_read_at_all()
    {
        var answer = await ReadAsync(since: null, [Scope.AlertsRead]);

        answer.Readings.Should().BeEquivalentTo(new FollowReadings { Status = FollowPartStatus.NotPermitted });
        answer.CheckIn.Status.Should().Be(FollowPartStatus.NotPermitted);
        answer.OpenAlerts.Items.Should().BeEmpty();
        _glucose.VerifyNoOtherCalls();
        _uploaders.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task The_phones_time_is_where_the_readings_start()
    {
        Store(minutesAgo: 31);
        Store(minutesAgo: 30);
        Store(minutesAgo: 1);

        var readings = (await ReadAsync(Now.AddMinutes(-30), Follower)).Readings;

        readings.Items!.Select(r => r.Timestamp).Should().Equal(Now.AddMinutes(-1), Now.AddMinutes(-30));
        readings.From.Should().Be(Now.AddMinutes(-30));
        readings.Truncated.Should().BeFalse();
        readings.DatedAhead.Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(120)]
    public async Task Without_a_time_that_has_come_the_last_three_hours_are_given(int? minutesAhead)
    {
        Store(minutesAgo: 10);

        var readings = (await ReadAsync(minutesAhead is { } ahead ? Now.AddMinutes(ahead) : null, Follower)).Readings;

        readings.Items.Should().ContainSingle();
        readings.From.Should().Be(Now.AddHours(-3));
        readings.Truncated.Should().BeFalse();
    }

    [Fact]
    public async Task A_time_too_long_ago_is_cut_and_the_answer_says_so()
    {
        Store(minutesAgo: 25 * 60);
        Store(minutesAgo: 23 * 60);

        var readings = (await ReadAsync(Now.AddDays(-30), Follower)).Readings;

        readings.Items.Should().ContainSingle();
        readings.From.Should().Be(Now.AddHours(-24));
        readings.Truncated.Should().BeTrue();
    }

    [Fact]
    public async Task Too_many_readings_are_cut_to_the_newest_and_the_start_moves_past_what_was_left_out()
    {
        for (var i = 0; i < FollowReader.MaxReadings - 1; i++)
            Store(at: Now.AddMinutes(-i));
        var leftOut = Now.AddMinutes(-FollowReader.MaxReadings);
        Store(at: leftOut);
        Store(at: leftOut);

        var readings = (await ReadAsync(Now.AddHours(-20), Follower)).Readings;

        readings.Items.Should().HaveCount(FollowReader.MaxReadings - 1);
        readings.Truncated.Should().BeTrue();
        readings.From.Should().BeAfter(leftOut);
        readings.Items!.Should().OnlyContain(r => r.Timestamp >= readings.From);
    }

    [Fact]
    public async Task As_many_readings_as_fit_are_not_called_cut()
    {
        for (var i = 0; i < FollowReader.MaxReadings; i++)
            Store(at: Now.AddMinutes(-i));

        var readings = (await ReadAsync(Now.AddHours(-20), Follower)).Readings;

        readings.Items.Should().HaveCount(FollowReader.MaxReadings);
        readings.Truncated.Should().BeFalse();
    }

    [Fact]
    public async Task A_reading_dated_further_ahead_than_a_clock_may_run_is_named_and_left_out()
    {
        Store(minutesAgo: -5);
        Store(minutesAgo: -60);

        var readings = (await ReadAsync(since: null, Follower)).Readings;

        readings.Items!.Select(r => r.Timestamp).Should().Equal(Now.AddMinutes(5));
        readings.DatedAhead.Should().Be(Now.AddMinutes(60));
    }

    [Fact]
    public void A_version_follows_every_set_field_and_neither_the_order_nor_a_secrets_ciphertext()
    {
        var channel = new AlertRuleChannelSnapshot(Guid.NewGuid(), Guid.NewGuid(), ChannelType.Webhook, "https://example.org", null, 0, Secret: "one");
        var rule = new AlertRuleRecord(
            new AlertRuleSnapshot(Guid.NewGuid(), _tenantId, "Low", AlertConditionType.Threshold, "{}", AlertRuleSeverity.Critical, "{}", 0, false, null),
            null, true, null, null, [channel]);
        var other = rule with { Rule = rule.Rule with { Id = Guid.NewGuid() } };
        var version = FollowReader.VersionOf([rule, other]);

        FollowReader.VersionOf([other, rule]).Should().Be(version);
        FollowReader.VersionOf([rule with { Channels = [channel with { Secret = "two" }] }, other]).Should().Be(version);
        FollowReader.VersionOf([rule with { IsEnabled = false }, other]).Should().NotBe(version);
        FollowReader.VersionOf([rule with { Rule = rule.Rule with { ConditionParams = """{"value":70}""" } }, other]).Should().NotBe(version);
        FollowReader.VersionOf([rule with { Channels = [channel with { FromLevel = 1 }] }, other]).Should().NotBe(version);
        FollowReader.VersionOf([rule with { Channels = [] }, other]).Should().NotBe(version);
        FollowReader.VersionOf([rule]).Should().NotBe(version);
    }

    private void Store(int minutesAgo) => Store(Now.AddMinutes(-minutesAgo));

    private void Store(DateTime at) => _stored.Add(new SensorGlucose { Id = Guid.NewGuid(), Timestamp = at, Mgdl = 100 });

    private static OpenAlertViewer Viewer(IEnumerable<string> scopes) =>
        new(new AlertAcknowledgementAuthority(Guid.NewGuid(), scopes.ToHashSet()), NamesMembers: true, ReceiptsOnlyFor: null);

    private FollowReader Reader()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(Now));
        var openAlerts = new OpenAlertReader(
            _contexts.Object, Mock.Of<IAlertAcknowledgementService>(), SettableTenantAccessor.Resolved(_tenantId), time);
        return new FollowReader(
            _glucose.Object, openAlerts, _rules.Object, _windows.Object, _uploaders.Object, time, NullLogger<FollowReader>.Instance);
    }

    private Task<FollowResponse> ReadAsync(DateTime? since, IEnumerable<string> scopes) =>
        Reader().ReadAsync(since, Viewer(scopes), CancellationToken.None);
}
