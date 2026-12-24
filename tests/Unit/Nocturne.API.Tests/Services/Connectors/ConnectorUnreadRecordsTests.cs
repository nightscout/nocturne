using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>Who is told of what a connector could not read, and when the note and the notification end.</summary>
[Trait("Category", "Unit")]
public class ConnectorUnreadRecordsTests
{
    private const string Source = "glooko-connector";
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly DateTimeOffset Start = new(2026, 9, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Start);
    private readonly Store _store;
    private readonly List<string> _owners = ["parent-1", "parent-2"];
    private readonly Dictionary<(string Owner, string SourceId), Dictionary<string, object>> _standing = [];
    private readonly List<(string Owner, string SourceId, string Title)> _created = [];
    private readonly Mock<IInAppNotificationService> _notifications = new();

    public ConnectorUnreadRecordsTests()
    {
        _store = new Store(_clock);
        _notifications.Setup(n => n.CreateNotificationUnlessActiveAsync(
                It.IsAny<string>(), InAppNotificationType.ConnectorInsulinUnread, It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<NotificationCategory?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string owner, InAppNotificationType _, string title, string sourceId, NotificationCategory? _, string? _,
                string? _, Dictionary<string, object>? metadata, CancellationToken _) =>
            {
                if (!_standing.TryAdd((owner, sourceId), metadata!))
                    return false;
                _created.Add((owner, sourceId, title));
                return true;
            });
        _notifications.Setup(n => n.ReplaceMetadataBySourceAsync(
                It.IsAny<string>(), InAppNotificationType.ConnectorInsulinUnread, It.IsAny<string>(),
                It.IsAny<Dictionary<string, object>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string owner, InAppNotificationType _, string sourceId, Dictionary<string, object> metadata, CancellationToken _) =>
            {
                if (!_standing.ContainsKey((owner, sourceId)))
                    return false;
                _standing[(owner, sourceId)] = metadata;
                return true;
            });
        _notifications.Setup(n => n.ArchiveBySourceAsync(
                It.IsAny<string>(), InAppNotificationType.ConnectorInsulinUnread, It.IsAny<string>(),
                NotificationArchiveReason.ConditionMet, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string owner, InAppNotificationType _, string sourceId, NotificationArchiveReason _, CancellationToken _) =>
                _standing.Remove((owner, sourceId)));
    }

    private ConnectorUnreadRecords Records()
    {
        var owners = new Mock<ITenantOwnerResolver>();
        owners.Setup(o => o.GetOwnerSubjectIdsAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync(() => [.. _owners]);
        return new ConnectorUnreadRecords(
            _store, _notifications.Object, owners.Object, SettableTenantAccessor.Resolved(Tenant), _clock,
            NullLogger<ConnectorUnreadRecords>.Instance);
    }

    private Task SyncAsync(IReadOnlyCollection<UnreadRecord> leftOut, params string[] read) =>
        Records().KeepAsync(Source, leftOut, read);

    private UnreadRecord Dose(string key, double hoursAgo = 1) =>
        new(UnreadRecordKind.Insulin, key, _clock.GetUtcNow().UtcDateTime.AddHours(-hoursAgo));

    private static UnreadRecord Program(string key, bool isActive = true, bool keepsEarlier = false) =>
        new(UnreadRecordKind.BasalProgram, key, Start.UtcDateTime.AddDays(-90))
        {
            Name = "Day", IsActive = isActive, KeepsEarlierVersion = keepsEarlier,
        };

    private object Count(string owner) => _standing[(owner, "glooko:doses")][NotificationParameters.UnreadCount];

    [Fact]
    public async Task EveryOwnerIsToldOfADoseOnce_AndLaterOnesRaiseItsNumber()
    {
        await SyncAsync([Dose("a")]);
        await SyncAsync([Dose("a"), Dose("b")]);
        await SyncAsync([Dose("a"), Dose("b")]);

        _created.Select(c => (c.Owner, c.SourceId, c.Title)).Should().BeEquivalentTo(
        [
            ("parent-1", "glooko:doses", "doses_unread"),
            ("parent-2", "glooko:doses", "doses_unread"),
        ]);
        Count("parent-1").Should().Be(2);
        Count("parent-2").Should().Be(2);
        _standing[("parent-1", "glooko:doses")][NotificationParameters.ConnectorName].Should().Be("Glooko");
    }

    [Fact]
    public async Task AnOwnerWhoDismissedItIsToldAgainOnlyForANewDose()
    {
        await SyncAsync([Dose("a")]);
        _standing.Remove(("parent-1", "glooko:doses"));

        await SyncAsync([Dose("a")]);
        _standing.Should().NotContainKey(("parent-1", "glooko:doses"));

        await SyncAsync([Dose("a"), Dose("b")]);
        Count("parent-1").Should().Be(2);
        _created.Count(c => c.Owner == "parent-2").Should().Be(1);
    }

    [Theory]
    [InlineData(23.9, true)]
    [InlineData(24.1, false)]
    public async Task OnlyADoseOfTheLast24HoursIsTold(double hoursAgo, bool told)
    {
        await SyncAsync([Dose("a", hoursAgo)]);

        _created.Any().Should().Be(told);
        (await Records().GetNotesAsync())["glooko"].Doses.Should().Be(1);
    }

    [Fact]
    public async Task ADoseWithNoKnownTimeIsOnlyOnTheConnector()
    {
        await SyncAsync([new(UnreadRecordKind.Insulin, "a", null)]);

        _created.Should().BeEmpty();
        (await Records().GetNotesAsync())["glooko"].Doses.Should().Be(1);
    }

    [Theory]
    [InlineData(UnreadRecordKind.Record)]
    [InlineData(UnreadRecordKind.Carbs)]
    public async Task WhatIsNoInsulinIsOnlyOnTheConnector(UnreadRecordKind kind)
    {
        await SyncAsync([Dose("a") with { Kind = kind }]);

        _created.Should().BeEmpty();
        (await Records().GetNotesAsync()).Should().ContainKey("glooko");
    }

    [Fact]
    public async Task TheNotificationStaysWhileADoseItToldOfStands_AlsoOnceThatIsOld()
    {
        await SyncAsync([Dose("a"), Dose("b")]);
        _clock.Advance(TimeSpan.FromDays(3));

        await SyncAsync([], "a");
        Count("parent-1").Should().Be(1);

        await SyncAsync([], "b");
        _standing.Should().BeEmpty();
        (await Records().GetNotesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task TheActiveProgramIsToldWhateverItsAge_WithWhatStaysInUse()
    {
        await SyncAsync([Program("active", keepsEarlier: true), Program("other", isActive: false)]);

        _created.Select(c => (c.SourceId, c.Title)).Distinct().Should().Equal(("glooko:basal-program", "basal_program_unread"));
        var told = _standing[("parent-1", "glooko:basal-program")];
        told[NotificationParameters.BasalProgramName].Should().Be("Day");
        told[NotificationParameters.KeepsEarlierVersion].Should().Be(true);
        told[NotificationParameters.UnreadCount].Should().Be(1);
    }

    [Fact]
    public async Task AProgramThePumpDoesNotRunIsOnlyOnTheConnector()
    {
        await SyncAsync([Program("other", isActive: false)]);

        _created.Should().BeEmpty();
        (await Records().GetNotesAsync())["glooko"].BasalPrograms.Should().Equal(new UnreadableBasalProgram("Day", false, false));
    }

    [Fact]
    public async Task DismissingTheNoteEndsItAndTheNotifications_AndTheSameDoseDoesNotBringThemBack()
    {
        await SyncAsync([Dose("a")]);
        var note = (await Records().GetNotesAsync())["glooko"];

        await Records().DismissAsync("Glooko", note.Through);

        _standing.Should().BeEmpty();
        await SyncAsync([Dose("a")]);
        _standing.Should().BeEmpty();
        (await Records().GetNotesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task TheNotificationsEndWithTheConfigurationOfTheConnector()
    {
        await SyncAsync([Dose("a")]);
        await _store.ApplyAsync("glooko", [], ["a"]);

        await Records().UpdateNotificationsAsync("Glooko");

        _standing.Should().BeEmpty();
    }

    [Fact]
    public async Task ADoseIsToldOnceTheTenantHasAnOwner()
    {
        _owners.Clear();
        await SyncAsync([Dose("a")]);
        _owners.Add("parent-1");

        await SyncAsync([Dose("a")]);

        _created.Should().ContainSingle().Which.Owner.Should().Be("parent-1");
    }

    [Fact]
    public async Task ADoseIsToldByTheNextSyncWhenTheFirstNotificationFailed()
    {
        _notifications.SetupSequence(n => n.CreateNotificationUnlessActiveAsync(
                "parent-1", InAppNotificationType.ConnectorInsulinUnread, It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<NotificationCategory?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("down"))
            .ReturnsAsync(true);

        await FluentActions.Awaiting(() => SyncAsync([Dose("a")])).Should().ThrowAsync<InvalidOperationException>();
        await SyncAsync([Dose("a")]);

        _created.Should().ContainSingle().Which.Owner.Should().Be("parent-2");
        _notifications.Verify(n => n.CreateNotificationUnlessActiveAsync(
            "parent-1", InAppNotificationType.ConnectorInsulinUnread, It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<NotificationCategory?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task TheNoteCountsEachKindAndNamesTheNewestDose()
    {
        var newest = Dose("b", hoursAgo: 2);
        await SyncAsync([Dose("a", hoursAgo: 60), newest, Dose("c", hoursAgo: 90) with { Kind = UnreadRecordKind.Carbs },
            Dose("d", hoursAgo: 0) with { Kind = UnreadRecordKind.Record }]);

        var note = (await Records().GetNotesAsync())["glooko"];

        (note.Doses, note.Records, note.NewestDoseAt, note.Through).Should().Be((3, 1, newest.At, Start.UtcDateTime));
    }

    [Fact]
    public async Task ARunIsGivenTheDismissedRecordsToo_SoItCanEndThem()
    {
        await SyncAsync([Dose("a")]);
        await Records().DismissAsync("glooko", Start.UtcDateTime);

        (await Records().StandingAsync(Source)).Should().Equal(
            new Dictionary<string, UnreadRecordKind> { ["a"] = UnreadRecordKind.Insulin });
    }

    /// <summary>The rows as <c>UnreadRecordRepositoryPostgresTests</c> pins them.</summary>
    private sealed class Store(TimeProvider clock) : IUnreadRecordRepository
    {
        private List<StandingUnreadRecord> _rows = [];

        private DateTime Now => clock.GetUtcNow().UtcDateTime;

        public Task<IReadOnlyList<StandingUnreadRecord>> GetAsync(string connectorName, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<StandingUnreadRecord>>([.. _rows.Where(r => r.ConnectorName == connectorName)]);

        public Task<IReadOnlyList<StandingUnreadRecord>> GetShownAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<StandingUnreadRecord>>([.. _rows.Where(r => r.DismissedAt is null)]);

        public Task<bool> ApplyAsync(
            string connectorName, IReadOnlyCollection<UnreadRecord> leftOut, IReadOnlyCollection<string> read, CancellationToken ct = default)
        {
            _rows.RemoveAll(r => read.Contains(r.Record.Key));
            _rows.AddRange(leftOut.Where(l => _rows.All(r => r.Record.Key != l.Key))
                .Select(l => new StandingUnreadRecord(Guid.NewGuid(), connectorName, l, Now, null, null)));
            return Task.FromResult(true);
        }

        public Task MarkAnnouncedAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
        {
            _rows = [.. _rows.Select(r => ids.Contains(r.Id) ? r with { AnnouncedAt = Now } : r)];
            return Task.CompletedTask;
        }

        public Task<int> DismissAsync(string connectorName, DateTime through, CancellationToken ct = default)
        {
            var name = ConnectorNames.Canonical(connectorName);
            bool Ends(StandingUnreadRecord r) => r.ConnectorName == name && r.DismissedAt is null && r.FirstLeftOutAt <= through;
            var ended = _rows.Count(Ends);
            _rows = [.. _rows.Select(r => Ends(r) ? r with { DismissedAt = Now } : r)];
            return Task.FromResult(ended);
        }
    }
}
