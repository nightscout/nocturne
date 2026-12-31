using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Models;
using System.Text.Json.Nodes;
using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Oura.Configurations;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.ClientDevices;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Connectors;

[Trait("Category", "Unit")]
public class ConnectionServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 16, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Viewer = Guid.NewGuid();
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly string SleepType = nameof(SyncDataType.Sleep);

    private readonly Mock<ISourceOwnedDataReader> _sourceData = new();
    private readonly Mock<IOAuthGrantRepository> _grants = new();
    private readonly Mock<IConnectorHealthService> _health = new();
    private readonly Mock<IDataSourceService> _dataSources = new();
    private readonly Mock<ITenantMembershipRepository> _members = new();
    private readonly Mock<ISubjectRepository> _subjects = new();
    private readonly Mock<IConnectorStateStore> _connectorState = new();
    private bool _viewerMayKeep;
    private bool _viewerManagesSiteTokens;
    private IReadOnlyCollection<Guid> _listedSubjects = [];
    private readonly List<WriterBucket> _buckets = [];
    private readonly Dictionary<string, Dictionary<string, long>> _importCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<OAuthGrantRecord> _grantRecords = [];
    private readonly List<ConnectorStatusDto> _statuses = [];
    private readonly List<ApsDeviceLastSeen> _apsDevices = [];
    private IReadOnlyList<OAuthGrantRecord> _installs = [];

    private Task<ConnectionsOverview> ListAsync(IConnectorHealthService? health = null)
    {
        _sourceData
            .Setup(s => s.WriterBucketsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_buckets);
        _dataSources
            .Setup(d => d.ConnectorHoldsDataAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => _importCounts.ContainsKey(id));
        _dataSources
            .Setup(d => d.GetConnectorDataSummaryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => new ConnectorDataSummary
            {
                ConnectorId = id,
                RecordCounts = _importCounts.GetValueOrDefault(id) ?? [],
            });
        _sourceData
            .Setup(s => s.ApsSnapshotDevicesAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_apsDevices);
        _grants
            .Setup(g => g.ListForConnectionsAsync(
                It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyCollection<Guid> listed, IReadOnlyCollection<Guid> _, CancellationToken _) => _listedSubjects = listed)
            .ReturnsAsync(_grantRecords);
        _health.Setup(h => h.GetConnectorStatusesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(_statuses);
        InstallsOf([.. _installs]);

        var devices = new Mock<IClientDeviceService>();
        devices
            .Setup(d => d.GetDeviceCountsByGrantAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, int>());

        return new ConnectionService(
                _sourceData.Object, _grants.Object, health ?? _health.Object, devices.Object, _dataSources.Object,
                _members.Object, _subjects.Object, Tenant(), _connectorState.Object, new FakeTimeProvider(Now))
            .GetConnectionsAsync(Viewer, _viewerMayKeep, _viewerManagesSiteTokens);
    }

    private static OAuthGrantRecord Grant(
        string type,
        string? label = null,
        OAuthGrantClient? client = null,
        Guid? clientEntityId = null,
        Guid? subject = null,
        DateTime? revokedAt = null,
        DateTime? lastUsedAt = null,
        OAuthClientIdentity identity = OAuthClientIdentity.Claimed) =>
        new(
            Guid.NewGuid(), Guid.NewGuid(), clientEntityId, client, identity,
            subject ?? Viewer, null, type, ["*"], label, Now.UtcDateTime.AddDays(-10), lastUsedAt, null, null,
            revokedAt, null, null, null, null, null, false, false);

    private static OAuthGrantRecord DeviceCredential(Guid maker, DateTime? stopsAt) =>
        Grant(OAuthGrantTypes.Direct, "Camp uploader", subject: Guid.NewGuid())
            with { CreatedBySubjectId = maker, ExpiresAt = stopsAt };

    private void Named(Guid subjectId, string name) =>
        _members.Setup(m => m.ListPeopleAsync(TenantId, It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new TenantMemberRecord(
                Guid.NewGuid(), TenantId, subjectId, name, null, true, false, false, Nocturne.Core.Models.Authorization.SubjectKind.Local, null, false, true, [], null,
                null, null, false, Now.UtcDateTime.AddDays(5), null, null, Now.UtcDateTime.AddDays(-30), []),
        ]);

    private static WriterBucket Bucket(
        string type, Guid? writer, string? dataSource, string? device, long count, int minutesAgo = 1) =>
        new(type, writer, dataSource, device, count, (int)count,
            Now.UtcDateTime.AddMinutes(-minutesAgo), Now.UtcDateTime.AddDays(-20));

    [Fact]
    public async Task OneTokenIsOneConnectionHoweverManyDeviceStringsItsRecordsCarry()
    {
        var token = Grant(OAuthGrantTypes.Direct, "AAPS");
        _grantRecords.Add(token);
        _buckets.AddRange(
        [
            Bucket(SourceDataTypes.DeviceStatus, token.Id, null, "openaps://phone", 100),
            Bucket(SourceDataTypes.Notes, token.Id, null, "AAPS", 10),
            Bucket(SourceDataTypes.DeviceEvents, token.Id, null, "AndroidAPS", 5),
            Bucket(SourceDataTypes.Boluses, token.Id, null, null, 60),
            Bucket(SourceDataTypes.Glucose, token.Id, null, "Unknown", 500),
        ]);

        var overview = await ListAsync();

        var connection = overview.Connections.Should().ContainSingle().Subject;
        connection.Kind.Should().Be(ConnectionKind.Token);
        connection.Name.Should().Be("AAPS");
        connection.Direction.Should().Be(ConnectionDirection.Sends);
        connection.Status.Should().Be(ConnectionStatus.Active);
        connection.TotalRecords.Should().Be(675);
        connection.Streams.Should().HaveCount(5);
        connection.RecordCounts[SourceDataTypes.Boluses].Should().Be(60);
        overview.OtherSources.Should().BeEmpty();
    }

    [Theory]
    [InlineData("AndroidAps", "AndroidAPS")]
    [InlineData("OpenAps", "OpenAPS")]
    public async Task ALoopStatusStreamIsNamedByItsNewestSnapshotsAlgorithm(string aidAlgorithm, string name)
    {
        var token = Grant(OAuthGrantTypes.Direct, "AAPS");
        _grantRecords.Add(token);
        _buckets.Add(Bucket(SourceDataTypes.DeviceStatus, token.Id, null, "openaps://phone", 100));
        _apsDevices.Add(new ApsDeviceLastSeen("openaps://phone", null, Now.UtcDateTime, aidAlgorithm));

        var overview = await ListAsync();

        var stream = overview.Connections.Should().ContainSingle().Subject.Streams.Should().ContainSingle().Subject;
        stream.Name.Should().Be(name);
    }

    [Fact]
    public async Task TwoWritersOfTheSameDeviceStringStayApart()
    {
        var token = Grant(OAuthGrantTypes.Direct, "AAPS");
        var app = Grant(OAuthGrantTypes.App, client: new OAuthGrantClient("c1", "Prelude", null, null, "dev.prelude"));
        _grantRecords.AddRange([token, app]);
        _buckets.AddRange(
        [
            Bucket(SourceDataTypes.Glucose, token.Id, null, "Unknown", 300),
            Bucket(SourceDataTypes.Glucose, app.Id, "prelude:companion", "Unknown", 200),
        ]);

        var overview = await ListAsync();

        overview.Connections.Should().HaveCount(2);
        overview.Connections.Single(c => c.Kind == ConnectionKind.Token).TotalRecords.Should().Be(300);
        overview.Connections.Single(c => c.Kind == ConnectionKind.App).TotalRecords.Should().Be(200);
    }

    [Fact]
    public async Task ARockitStreamWithNoDeviceIsNamedByItsDataSource()
    {
        var app = Grant(OAuthGrantTypes.App, client: new OAuthGrantClient("c1", "Rockit", null, null, "app.rockit.aid"));
        _grantRecords.Add(app);
        _buckets.Add(Bucket(SourceDataTypes.TempBasals, app.Id, DataSources.Rockit, null, 40));

        var overview = await ListAsync();

        var stream = overview.Connections.Should().ContainSingle().Subject.Streams.Should().ContainSingle().Subject;
        stream.Key.Should().Be(DataSources.Rockit);
        stream.Name.Should().Be("Rockit");
        stream.SourceType.Should().Be("rockit");
        stream.Icon.Should().Be("device");
    }

    [Fact]
    public async Task GrantsOfOneSoftwareIdAreOneConnectionAcrossClientRegistrations()
    {
        var revoked = Grant(
            OAuthGrantTypes.App, client: new OAuthGrantClient("c1", "Prelude", null, null, "dev.prelude"),
            clientEntityId: Guid.NewGuid(), revokedAt: Now.UtcDateTime.AddDays(-5));
        var live = Grant(
            OAuthGrantTypes.App, client: new OAuthGrantClient("c2", "Prelude", null, null, "dev.prelude"),
            clientEntityId: Guid.NewGuid());
        _grantRecords.AddRange([live, revoked]);
        _buckets.AddRange(
        [
            Bucket(SourceDataTypes.Glucose, revoked.Id, "prelude", "companion", 40, minutesAgo: 60 * 24 * 6),
            Bucket(SourceDataTypes.Glucose, live.Id, "prelude:libre3:X", "libre3 (X)", 90),
        ]);

        var overview = await ListAsync();

        var connection = overview.Connections.Should().ContainSingle().Subject;
        connection.Name.Should().Be("Prelude");
        connection.Credentials.Should().HaveCount(2);
        connection.Status.Should().Be(ConnectionStatus.Active);
        connection.Streams.Should().HaveCount(2);
    }

    [Fact]
    public async Task AnUnverifiedClientIsNotFoldedIntoTheAppWhoseSoftwareIdItClaims()
    {
        _grantRecords.AddRange(
        [
            Grant(OAuthGrantTypes.App, client: new OAuthGrantClient("real", "AndroidAPS", null, null, "info.aaps"),
                clientEntityId: Guid.NewGuid()),
            Grant(OAuthGrantTypes.App, client: new OAuthGrantClient("fake", "AndroidAPS", null, null, "info.aaps"),
                clientEntityId: Guid.NewGuid(), identity: OAuthClientIdentity.SelfRegistered),
        ]);

        var overview = await ListAsync();

        overview.Connections.Should().HaveCount(2);
        overview.Connections.Should().OnlyContain(c => c.Credentials.Count == 1);
    }

    [Fact]
    public async Task ASourceThatSharesAHandleWithACredentialCannotBeDeletedByIt()
    {
        var token = Grant(OAuthGrantTypes.Direct, "xDrip");
        _grantRecords.Add(token);
        _buckets.AddRange(
        [
            Bucket(SourceDataTypes.Glucose, token.Id, null, "xDrip-DexcomG6", 30),
            Bucket(SourceDataTypes.Glucose, null, null, "xDrip-DexcomG6", 400),
            Bucket(SourceDataTypes.Glucose, null, null, "Spike", 20),
        ]);

        var overview = await ListAsync();

        overview.OtherSources.Single(s => s.Key == "xDrip-DexcomG6").CanDelete.Should().BeFalse();
        overview.OtherSources.Single(s => s.Key == "Spike").CanDelete.Should().BeTrue();
        overview.Connections.Single().Streams.Should().OnlyContain(s => !s.CanDelete);
    }

    [Fact]
    public async Task AConnectorThatIsNoLongerConfiguredIsListedWhileItsRecordsRemain()
    {
        _statuses.Add(new ConnectorStatusDto { Id = "glooko", Name = "glooko", Status = ConnectionStatus.Disabled });
        _buckets.Add(Bucket(SourceDataTypes.Glucose, null, "glooko-connector", "glooko-connector", 70, minutesAgo: 600));

        var overview = await ListAsync();

        var connector = overview.Connections.Should().ContainSingle().Subject;
        connector.Status.Should().Be(ConnectionStatus.Disabled);
        connector.Streams.Should().ContainSingle().Which.CanDelete.Should().BeTrue();
        overview.OtherSources.Should().BeEmpty();
    }

    [Fact]
    public async Task AnImportIsListedWithTheCountsTheDetailDialogShows_WhateverTheAgeOfItsRecords()
    {
        _ = typeof(OuraConnectorConfiguration);
        _importCounts["oura"] = new()
        {
            [SourceDataTypes.HeartRate] = 500, [SourceDataTypes.Steps] = 40, [SleepType] = 12,
        };

        var overview = await ListAsync();

        var connector = overview.Connections.Should().ContainSingle().Subject;
        connector.Id.Should().Be("connector:oura");
        connector.Status.Should().Be(ConnectionStatus.Imported);
        connector.Direction.Should().Be(ConnectionDirection.Imports);
        connector.LastSyncAt.Should().BeNull();
        connector.TotalRecords.Should().Be(552);
        connector.RecordCounts.Should().BeEquivalentTo(_importCounts["oura"]);
    }

    [Fact]
    public async Task AnImportWithOnlySleepSessionsIsListed()
    {
        _ = typeof(OuraConnectorConfiguration);
        _importCounts["oura"] = new() { [SleepType] = 3 };

        var overview = await ListAsync();

        overview.Connections.Should().ContainSingle().Which.TotalRecords.Should().Be(3);
    }

    [Fact]
    public async Task AnImportIsListedOnceWhateverTheHealthServiceReportsOfIt()
    {
        _ = typeof(OuraConnectorConfiguration);
        _statuses.Add(new ConnectorStatusDto
        {
            Id = "oura", Name = "oura", Status = ConnectionStatus.Active, IsEnabled = true,
            LastSuccessfulSync = Now.UtcDateTime.AddDays(-3),
        });
        _importCounts["oura"] = new() { [SourceDataTypes.HeartRate] = 500 };

        var overview = await ListAsync();

        overview.Connections.Should().ContainSingle().Which.Direction.Should().Be(ConnectionDirection.Imports);
    }

    [Fact]
    public async Task AnImportTheRealHealthServiceDropsIsStillListed()
    {
        _ = typeof(OuraConnectorConfiguration);
        _importCounts["oura"] = new() { [SourceDataTypes.HeartRate] = 500, [SleepType] = 12 };
        var configurations = new Mock<IConnectorConfigurationService>();
        configurations
            .Setup(c => c.GetAllConnectorStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        configurations
            .Setup(c => c.GetConfigurationAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectorConfigurationResponse?)null);
        _dataSources
            .Setup(d => d.GetDataSourceStatsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> asked, CancellationToken _) =>
                asked.ToDictionary(dataSource => dataSource, dataSource => DataSourceStats.Empty(dataSource) with
                {
                    TypeBreakdown = dataSource == DataSources.OuraConnector ? new() { [SourceDataTypes.HeartRate] = 500 } : [],
                }));
        _dataSources
            .Setup(d => d.ConnectorsWithRecordsSinceAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string>());
        var health = new ConnectorHealthService(
            new ConfigurationBuilder().Build(), _dataSources.Object, configurations.Object,
            [],
            NoUnreadRecords.Instance,
            Mock.Of<ITenantAccessor>(),
            NullLogger<ConnectorHealthService>.Instance, new FakeTimeProvider(Now));

        (await health.GetConnectorStatusesAsync()).Should().NotContain(s => s.Id == "oura");

        var overview = await ListAsync(health);

        overview.Connections.Should().ContainSingle().Which.TotalRecords.Should().Be(512);
    }

    [Fact]
    public async Task ATenantThatNeverImportedRunsNoSummary()
    {
        _ = typeof(OuraConnectorConfiguration);

        var overview = await ListAsync();

        overview.Connections.Should().BeEmpty();
        _dataSources.Verify(
            d => d.ConnectorHoldsDataAsync("Oura", It.IsAny<CancellationToken>()), Times.Once);
        _dataSources.Verify(
            d => d.GetConnectorDataSummaryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AConnectionWithAnErrorCarriesTheEndOfItsSource()
    {
        _statuses.Add(new ConnectorStatusDto
        {
            Id = "mylife", Name = "mylife", Status = ConnectionStatus.Error, IsEnabled = true, HasDatabaseConfig = true,
            LastSuccessfulSync = Now.UtcDateTime.AddDays(-3),
            StateReason = ConnectorSyncReason.SignInUnavailable, SourceEnd = ConnectorSourceEnd.MyLifeCloud,
        });

        var overview = await ListAsync();

        var connection = overview.Connections.Should().ContainSingle().Subject;
        connection.ErrorReason.Should().Be(ConnectorSyncReason.SignInUnavailable);
        connection.SourceEnd.Should().Be(ConnectorSourceEnd.MyLifeCloud);
    }

    [Fact]
    public async Task AFetchingConnectorOlderThanTheWindowIsStillNotListed_AndIsNotReadForItsWholeHistory()
    {
        _statuses.Add(new ConnectorStatusDto { Id = "dexcom", Name = "dexcom", Status = ConnectionStatus.Disabled });

        var overview = await ListAsync();

        overview.Connections.Should().BeEmpty();
        _dataSources.Verify(
            d => d.GetConnectorDataSummaryAsync("dexcom", It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AConnectorWithNoSyncAndNoRecordsIsNotListed_EvenWithAConfigurationRow()
    {
        _ = typeof(OuraConnectorConfiguration);
        _statuses.Add(new ConnectorStatusDto
        {
            Id = "oura", Name = "oura", Status = ConnectionStatus.Disabled, HasDatabaseConfig = true,
        });

        var overview = await ListAsync();

        overview.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task AppsWithoutASoftwareIdAreSeparateConnectionsPerClient()
    {
        _grantRecords.AddRange(
        [
            Grant(OAuthGrantTypes.App, client: new OAuthGrantClient("a", "Home Assistant", null, null), clientEntityId: Guid.NewGuid()),
            Grant(OAuthGrantTypes.App, client: new OAuthGrantClient("b", "Home Assistant", null, null), clientEntityId: Guid.NewGuid()),
        ]);

        var overview = await ListAsync();

        overview.Connections.Should().HaveCount(2);
        overview.Connections.Should().OnlyContain(c => c.Direction == ConnectionDirection.NoRecords);
    }

    [Fact]
    public async Task ACredentialThatOnlyReadsIsActiveWhileItIsInUse()
    {
        _grantRecords.Add(Grant(OAuthGrantTypes.Direct, "Reader", lastUsedAt: Now.UtcDateTime.AddHours(-2)));
        _grantRecords.Add(Grant(OAuthGrantTypes.Direct, "Idle", lastUsedAt: Now.UtcDateTime.AddDays(-3)));

        var overview = await ListAsync();

        overview.Connections.Single(c => c.Name == "Reader").Status.Should().Be(ConnectionStatus.Active);
        overview.Connections.Single(c => c.Name == "Idle").Status.Should().Be(ConnectionStatus.Quiet);
    }

    [Fact]
    public async Task AnActiveSenderIsListedAheadOfAnActiveReader()
    {
        var sender = Grant(OAuthGrantTypes.Direct, "Sender");
        _grantRecords.Add(Grant(OAuthGrantTypes.Direct, "Reader", lastUsedAt: Now.UtcDateTime));
        _grantRecords.Add(sender);
        _buckets.Add(Bucket(SourceDataTypes.Glucose, sender.Id, null, "xDrip", 12, minutesAgo: 5));

        var overview = await ListAsync();

        overview.Connections.Select(c => c.Name).Should().Equal("Sender", "Reader");
    }

    [Fact]
    public async Task AnUploaderOfContinuousDataThatWentSilentIsStopped()
    {
        var uploader = Grant(OAuthGrantTypes.Direct, "Phone");
        _grantRecords.Add(uploader);
        _buckets.Add(Bucket(SourceDataTypes.Glucose, uploader.Id, null, "xDrip", 12, minutesAgo: 20));

        var overview = await ListAsync();

        overview.Connections.Single().Status.Should().Be(ConnectionStatus.Stopped);
    }

    [Fact]
    public async Task TheActiveThresholdTheOverviewStatesIsTheOneStatusUses()
    {
        var uploader = Grant(OAuthGrantTypes.Direct, "Phone");
        _grantRecords.Add(uploader);
        var minutes = (await ListAsync()).ActiveWithinMinutes;
        _buckets.Add(Bucket(SourceDataTypes.Glucose, uploader.Id, null, "xDrip", 12, minutesAgo: minutes - 1));
        (await ListAsync()).Connections.Single().Status.Should().Be(ConnectionStatus.Active);

        _buckets.Clear();
        _buckets.Add(Bucket(SourceDataTypes.Glucose, uploader.Id, null, "xDrip", 12, minutesAgo: minutes + 1));
        (await ListAsync()).Connections.Single().Status.Should().Be(ConnectionStatus.Stopped);
    }

    [Fact]
    public async Task ASenderOfOccasionalRecordsIsQuietBetweenThem()
    {
        var logger = Grant(OAuthGrantTypes.Direct, "Meal logger");
        _grantRecords.Add(logger);
        _buckets.Add(Bucket(SourceDataTypes.CarbIntake, logger.Id, null, "Meals", 3, minutesAgo: 600));

        var overview = await ListAsync();

        overview.Connections.Single().Status.Should().Be(ConnectionStatus.Quiet);
    }

    [Fact]
    public async Task ACredentialNotUsedYetIsWaiting()
    {
        _grantRecords.Add(Grant(OAuthGrantTypes.Direct, "New"));

        var overview = await ListAsync();

        overview.Connections.Single().Status.Should().Be(ConnectionStatus.Waiting);
    }

    [Fact]
    public async Task ARevokedCredentialWithRecordsIsListedAsRevoked()
    {
        var revoked = Grant(OAuthGrantTypes.Direct, "Old", revokedAt: Now.UtcDateTime.AddDays(-1));
        _grantRecords.Add(revoked);
        _buckets.Add(Bucket(SourceDataTypes.Glucose, revoked.Id, null, "xDrip", 12, minutesAgo: 60 * 30));

        var overview = await ListAsync();

        overview.Connections.Should().ContainSingle().Which.Status.Should().Be(ConnectionStatus.Revoked);
    }

    [Fact]
    public async Task AnotherMembersCredentialIsNotTheViewersToRevoke()
    {
        var theirs = Grant(
            OAuthGrantTypes.Direct, "Theirs", subject: Guid.NewGuid(), lastUsedAt: Now.UtcDateTime.AddMinutes(-3));
        _grantRecords.Add(theirs);
        _buckets.Add(Bucket(SourceDataTypes.Glucose, theirs.Id, null, "xDrip", 12));

        var overview = await ListAsync();

        var credential = overview.Connections.Single().Credentials.Single();
        credential.HasDetails.Should().BeFalse();
        credential.CanRevoke.Should().BeFalse();
        credential.IsSiteToken.Should().BeFalse();
        credential.Scopes.Should().BeEmpty();
        credential.LastUsedAt.Should().BeNull();
        overview.Connections.Single().LastUsedAt.Should().BeNull();
    }

    private OAuthGrantRecord SiteToken(DateTime? revokedAt = null)
    {
        var holder = Guid.NewGuid();
        _subjects.Setup(s => s.FindDeviceSubjectAsync(It.IsAny<CancellationToken>())).ReturnsAsync(holder);
        var token = Grant(
            OAuthGrantTypes.Direct, "LoopFollow", subject: holder, revokedAt: revokedAt,
            lastUsedAt: Now.UtcDateTime.AddMinutes(-3));
        _grantRecords.Add(token);
        return token;
    }

    [Fact]
    public async Task ASiteTokenThatOnlyReadsIsListedInFullForWhoManagesIt()
    {
        var token = SiteToken();
        _viewerManagesSiteTokens = true;

        var connection = (await ListAsync()).Connections.Should().ContainSingle().Subject;

        _listedSubjects.Should().BeEquivalentTo([Viewer, token.SubjectId]);
        connection.Name.Should().Be("LoopFollow");
        connection.Status.Should().Be(ConnectionStatus.Active);
        connection.LastUsedAt.Should().Be(Now.AddMinutes(-3));
        connection.CanDeleteRecords.Should().BeFalse("its records are not the viewer's");
        var credential = connection.Credentials.Should().ContainSingle().Subject;
        credential.IsSiteToken.Should().BeTrue();
        credential.HasDetails.Should().BeTrue();
        credential.CanRevoke.Should().BeTrue();
        credential.Scopes.Should().NotBeEmpty();
        credential.LastUsedAt.Should().Be(Now.UtcDateTime.AddMinutes(-3));
    }

    [Fact]
    public async Task ASiteTokenShowsAViewerWhoDoesNotManageItOnlyThatItWroteRecords()
    {
        var token = SiteToken();
        _buckets.Add(Bucket(SourceDataTypes.Glucose, token.Id, null, "xDrip", 12));

        var connection = (await ListAsync()).Connections.Should().ContainSingle().Subject;

        _listedSubjects.Should().Equal(Viewer);
        connection.LastUsedAt.Should().BeNull();
        var credential = connection.Credentials.Should().ContainSingle().Subject;
        credential.IsSiteToken.Should().BeTrue();
        credential.HasDetails.Should().BeFalse();
        credential.CanRevoke.Should().BeFalse();
        credential.Scopes.Should().BeEmpty();
        credential.LastUsedAt.Should().BeNull();
    }

    [Fact]
    public async Task ManagingSiteTokensGivesNothingOverAnotherMembersCredential()
    {
        SiteToken();
        var theirs = Grant(OAuthGrantTypes.Direct, "Theirs", subject: Guid.NewGuid());
        _grantRecords.Add(theirs);
        _buckets.Add(Bucket(SourceDataTypes.Glucose, theirs.Id, null, "xDrip", 12));
        _viewerManagesSiteTokens = true;

        var credential = (await ListAsync()).Connections.Single(c => c.Name == "Theirs").Credentials.Single();

        credential.HasDetails.Should().BeFalse();
        credential.CanRevoke.Should().BeFalse();
        credential.IsSiteToken.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARevokedCredentialIsNotToRevokeAgain(bool siteToken)
    {
        var revokedAt = Now.UtcDateTime.AddDays(-1);
        if (siteToken)
            SiteToken(revokedAt);
        else
            _grantRecords.Add(Grant(OAuthGrantTypes.Direct, "Old", revokedAt: revokedAt));
        _viewerManagesSiteTokens = true;

        var credential = (await ListAsync()).Connections.Single().Credentials.Single();

        credential.HasDetails.Should().BeTrue();
        credential.CanRevoke.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADeviceCredentialAMemberSetUpSaysWhenItStopsAndWhoSetItUp(bool viewerMayKeep)
    {
        var maker = Guid.NewGuid();
        var stopsAt = Now.UtcDateTime.AddDays(5);
        var camp = DeviceCredential(maker, stopsAt);
        _grantRecords.Add(camp);
        _buckets.Add(Bucket(SourceDataTypes.Glucose, camp.Id, null, "xDrip", 12));
        Named(maker, "Camp nurse");
        _viewerMayKeep = viewerMayKeep;

        var credential = (await ListAsync()).Connections.Single().Credentials.Single();

        credential.StopsAt.Should().Be(stopsAt);
        credential.HasStopped.Should().BeFalse();
        credential.SetUpByName.Should().Be("Camp nurse");
        credential.CanKeep.Should().Be(viewerMayKeep);
    }

    [Fact]
    public async Task ADeviceCredentialPastItsStopSaysItStopped()
    {
        var maker = Guid.NewGuid();
        var camp = DeviceCredential(maker, Now.UtcDateTime.AddDays(-1));
        _grantRecords.Add(camp);
        _buckets.Add(Bucket(SourceDataTypes.Glucose, camp.Id, null, "xDrip", 12, minutesAgo: 60 * 30));
        Named(maker, "Camp nurse");

        var credential = (await ListAsync()).Connections.Single().Credentials.Single();

        credential.StopsAt.Should().Be(Now.UtcDateTime.AddDays(-1));
        credential.HasStopped.Should().BeTrue();
    }

    [Fact]
    public async Task OnlyADeviceCredentialAMemberSetUpWithAnExpiryCarriesAStop()
    {
        var open = DeviceCredential(Guid.NewGuid(), stopsAt: null);
        var ownExpiring = Grant(OAuthGrantTypes.Direct, "Mine") with { ExpiresAt = Now.UtcDateTime.AddDays(2) };
        var revoked = DeviceCredential(Guid.NewGuid(), Now.UtcDateTime.AddDays(2)) with { RevokedAt = Now.UtcDateTime };
        _grantRecords.AddRange([open, ownExpiring, revoked]);
        _buckets.AddRange(
        [
            Bucket(SourceDataTypes.Glucose, open.Id, null, "a", 1),
            Bucket(SourceDataTypes.Glucose, ownExpiring.Id, null, "b", 1),
            Bucket(SourceDataTypes.Glucose, revoked.Id, null, "c", 1),
        ]);
        _viewerMayKeep = true;

        var credentials = (await ListAsync()).Connections.SelectMany(c => c.Credentials).ToList();

        credentials.Should().HaveCount(3).And.OnlyContain(c => c.StopsAt == null && !c.CanKeep && c.SetUpByName == null);
    }

    [Fact]
    public async Task RecordsWithNoWriterGoToTheirConnectorOrToOtherSources()
    {
        _statuses.Add(new ConnectorStatusDto
        {
            Id = "glooko", Name = "glooko", Status = ConnectionStatus.Active, IsEnabled = true,
            HasDatabaseConfig = true, LastSuccessfulSync = Now.UtcDateTime.AddMinutes(-1),
        });
        _statuses.Add(new ConnectorStatusDto { Id = "dexcom", Name = "dexcom", Status = ConnectionStatus.Disabled });
        _buckets.AddRange(
        [
            Bucket(SourceDataTypes.Glucose, null, "glooko-connector", "glooko-connector", 70, minutesAgo: 60 * 24 * 3),
            Bucket(SourceDataTypes.StateSpans, null, null, "glooko-connector", 4, minutesAgo: 60 * 24 * 3),
            Bucket(SourceDataTypes.Glucose, null, null, "xDrip-DexcomG6", 30),
            Bucket(SourceDataTypes.Boluses, null, null, null, 9),
        ]);

        var overview = await ListAsync();

        var connector = overview.Connections.Should().ContainSingle().Subject;
        connector.Kind.Should().Be(ConnectionKind.Connector);
        connector.ConnectorId.Should().Be("glooko");
        connector.Direction.Should().Be(ConnectionDirection.Fetches);
        connector.Status.Should().Be(ConnectionStatus.Active);
        connector.TotalRecords.Should().Be(74);
        connector.LastSyncAt.Should().Be(Now.AddMinutes(-1));

        var other = overview.OtherSources.Should().ContainSingle().Subject;
        other.Key.Should().Be("xDrip-DexcomG6");
        other.TotalRecords.Should().Be(30);
    }

    [Fact]
    public async Task AConnectorShowsTheZoneItLastReadItsSourceIn()
    {
        _statuses.Add(new ConnectorStatusDto
        {
            Id = "tandem", Name = "tandem", Status = ConnectionStatus.Active, IsEnabled = true,
            HasDatabaseConfig = true, LastSuccessfulSync = Now.UtcDateTime.AddMinutes(-1),
        });
        _connectorState
            .Setup(c => c.VendorAsync(
                DataSources.TConnectSyncConnector, ConnectorTimeZone.VendorStateKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(JsonNode.Parse("""{"id":"America/Denver","source":"tenantZone"}"""));

        var overview = await ListAsync();

        var zone = overview.Connections.Should().ContainSingle().Which.TimeZone;
        zone.Should().NotBeNull();
        zone!.Id.Should().Be("America/Denver");
        zone.Source.Should().Be(ConnectorTimeZoneSource.TenantZone);
    }

    [Theory]
    [InlineData("""["HeartRate","Sleep"]""", "HeartRate", "Sleep")]
    [InlineData("""{"not":"a list"}""")]
    [InlineData(null)]
    public async Task AConnectorNamesTheTypesItsTokenHasNoRightToRead(string? stored, params string[] shown)
    {
        _statuses.Add(new ConnectorStatusDto
        {
            Id = "nocturneremote", Name = "nocturneremote", Status = ConnectionStatus.Active, IsEnabled = true,
            HasDatabaseConfig = true, LastSuccessfulSync = Now.UtcDateTime.AddMinutes(-1),
        });
        _connectorState
            .Setup(c => c.VendorAsync(
                DataSources.NocturneRemoteConnector, ConnectorTypesNotPermitted.VendorStateKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored is null ? null : JsonNode.Parse(stored));

        var overview = await ListAsync();

        overview.Connections.Should().ContainSingle().Which.TypesNotPermitted.Should().Equal(shown);
    }

    [Theory]
    [InlineData("""{"site":"a","notPermitted":"TokenRefused"}""", ConnectionStatus.Active, AapsSettingsNotPermitted.TokenRefused)]
    [InlineData("""{"site":"a","notPermitted":"TokenRefused"}""", ConnectionStatus.Error, null)]
    [InlineData("""{"site":"a"}""", ConnectionStatus.Active, null)]
    [InlineData("""{"site":"a","notPermitted":"SomethingElse"}""", ConnectionStatus.Active, null)]
    [InlineData(null, ConnectionStatus.Active, null)]
    public async Task AConnectorShowsWhyItsSiteDoesNotGiveTheSettingsOfAaps(
        string? stored, ConnectionStatus status, AapsSettingsNotPermitted? expected)
    {
        _statuses.Add(new ConnectorStatusDto
        {
            Id = "nightscout", Name = "nightscout", Status = status, IsEnabled = true,
            HasDatabaseConfig = true, LastSuccessfulSync = Now.UtcDateTime.AddMinutes(-1),
        });
        _connectorState
            .Setup(c => c.VendorAsync(
                DataSources.NightscoutConnector, ConnectorAapsSettings.VendorStateKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored is null ? null : JsonNode.Parse(stored));

        var overview = await ListAsync();

        overview.Connections.Should().ContainSingle().Which.AapsSettingsNotPermitted.Should().Be(expected);
    }

    [Theory]
    [InlineData("""{"uploadedAt":1767258000000,"seenAt":1767258100000,"pumpTime":"x"}""", 1767258000000)]
    [InlineData("""{"uploadedAt":0}""", null)]
    [InlineData("""{"uploadedAt":-5}""", null)]
    [InlineData("""{"uploadedAt":9223372036854775807}""", null)]
    [InlineData("""{"uploadedAt":"soon"}""", null)]
    [InlineData("1767258000000", null)]
    [InlineData(null, null)]
    public async Task AConnectorShowsWhenThePumpLastUploaded(string? stored, long? expected)
    {
        _statuses.Add(new ConnectorStatusDto
        {
            Id = "carelink", Name = "carelink", Status = ConnectionStatus.Active, IsEnabled = true,
            HasDatabaseConfig = true, LastSuccessfulSync = Now.UtcDateTime.AddMinutes(-1),
        });
        _connectorState
            .Setup(c => c.VendorAsync(
                DataSources.CareLinkConnector, ConnectorLastUpload.VendorStateKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored is null ? null : JsonNode.Parse(stored));

        var overview = await ListAsync();

        var shown = overview.Connections.Should().ContainSingle().Which.LastPumpUploadAt;
        (shown?.ToUnixTimeMilliseconds()).Should().Be(expected);
    }

    [Fact]
    public async Task AConnectorThatRecordedNoZoneShowsNone()
    {
        _statuses.Add(new ConnectorStatusDto
        {
            Id = "tandem", Name = "tandem", Status = ConnectionStatus.Active, IsEnabled = true,
            HasDatabaseConfig = true, LastSuccessfulSync = Now.UtcDateTime.AddMinutes(-1),
        });
        _connectorState
            .Setup(c => c.VendorAsync(
                DataSources.TConnectSyncConnector, ConnectorTimeZone.VendorStateKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(JsonNode.Parse("""{"source":"nowhere"}"""));

        var overview = await ListAsync();

        overview.Connections.Should().ContainSingle().Which.TimeZone.Should().BeNull();
    }

    [Theory]
    [InlineData(ConnectorSyncReason.OtherPersonListed, "Bob")]
    [InlineData(ConnectorSyncReason.RateLimited, null)]
    public async Task AConnectorThatWaitsForAnAnswerNamesTheOtherPerson(ConnectorSyncReason reason, string? expected)
    {
        _statuses.Add(new ConnectorStatusDto
        {
            Id = "eversense", Name = "eversense", Status = ConnectionStatus.Error, IsEnabled = true,
            HasDatabaseConfig = true, StateReason = reason,
        });
        _connectorState
            .Setup(c => c.VendorAsync(It.IsAny<string>(), FollowedPerson.VendorStateKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(JsonNode.Parse("""{"person":{"id":"1","name":"Ann"},"other":{"id":"2","name":"Bob"}}"""));

        var overview = await ListAsync();

        overview.Connections.Should().ContainSingle().Which.OtherPerson?.Name.Should().Be(expected);
    }

    [Fact]
    public async Task AConnectorNoRegistrationNamesReadsNoZone()
    {
        _statuses.Add(new ConnectorStatusDto
        {
            Id = "retiredconnector", Name = "retiredconnector", Status = ConnectionStatus.Active,
            IsEnabled = true, HasDatabaseConfig = true, LastSuccessfulSync = Now.UtcDateTime.AddMinutes(-1),
        });

        var overview = await ListAsync();

        overview.Connections.Should().ContainSingle().Which.TimeZone.Should().BeNull();
        _connectorState.Verify(
            c => c.VendorAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AConnectorErrorCarriesItsReason()
    {
        _statuses.Add(new ConnectorStatusDto
        {
            Id = "myfitnesspal", Name = "myfitnesspal", Status = ConnectionStatus.Error, IsEnabled = true,
            HasDatabaseConfig = true,
            StateReason = ConnectorSyncReason.SignInFailed,
            StateRead = new ConnectorFailedRead(ConnectorRead.Profiles, 400),
        });

        var overview = await ListAsync();

        var connector = overview.Connections.Single();
        connector.Status.Should().Be(ConnectionStatus.Error);
        connector.ErrorReason.Should().Be(ConnectorSyncReason.SignInFailed);
        connector.ErrorRead.Should().Be(new ConnectorFailedRead(ConnectorRead.Profiles, 400));
    }

    [Fact]
    public async Task AStalledConnectorIsStopped_NotActive()
    {
        _statuses.Add(new ConnectorStatusDto
        {
            Id = "dexcom", Name = "dexcom", Status = ConnectionStatus.Stopped, IsEnabled = true,
            HasDatabaseConfig = true,
            StateReason = ConnectorSyncReason.Stalled,
            StateRead = new ConnectorFailedRead(ConnectorRead.Profiles, 400),
        });

        var connector = (await ListAsync()).Connections.Single();

        connector.Status.Should().Be(ConnectionStatus.Stopped);
        connector.ErrorReason.Should().BeNull();
        connector.ErrorRead.Should().BeNull();
    }

    private ConnectionService Service() =>
        new(_sourceData.Object, _grants.Object, _health.Object, Mock.Of<IClientDeviceService>(), _dataSources.Object,
            _members.Object, _subjects.Object, Tenant(), _connectorState.Object, new FakeTimeProvider(Now));

    private static ITenantAccessor Tenant() => SettableTenantAccessor.Resolved(TenantId);

    private void Owns(OAuthGrantRecord grant) =>
        _grants.Setup(g => g.FindOfSubjectAsync(grant.Id, Viewer, It.IsAny<CancellationToken>())).ReturnsAsync(grant);

    private static readonly OAuthGrantClient Companion = new("companion", "Companion", null, null, "org.example.companion");

    /// <summary>The app grants the store holds of the clients asked about, listed or not.</summary>
    private void InstallsOf(params OAuthGrantRecord[] installs)
    {
        _installs = installs;
        _grants
            .Setup(g => g.ListAppGrantsOfClientsAsync(
                It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(installs);
    }

    private void Verify(params Guid[] deleted) =>
        _dataSources.Verify(d => d.DeleteWrittenDataAsync(
            It.Is<IReadOnlyCollection<Guid>>(ids => ids.ToHashSet().SetEquals(deleted)), It.IsAny<bool>(),
            It.IsAny<CancellationToken>()), Times.Once);

    private void VerifyNothingDeleted() =>
        _dataSources.Verify(d => d.DeleteWrittenDataAsync(
            It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);

    [Fact]
    public async Task CanDeleteRecords_ForAnAppWhoseEveryInstallIsTheViewers_RevokedIncluded()
    {
        var shown = Grant(OAuthGrantTypes.App, client: Companion, clientEntityId: Guid.NewGuid());
        var revoked = Grant(OAuthGrantTypes.App, client: Companion, clientEntityId: Guid.NewGuid(),
            revokedAt: Now.UtcDateTime.AddDays(-400));
        _grantRecords.Add(shown);
        InstallsOf(shown, revoked);

        (await ListAsync()).Connections.Single().CanDeleteRecords.Should().BeTrue();
    }

    [Fact]
    public async Task CannotDeleteRecords_WhenAnotherMembersUnlistedInstallFoldsIntoTheApp()
    {
        var shown = Grant(OAuthGrantTypes.App, client: Companion, clientEntityId: Guid.NewGuid());
        var theirs = Grant(OAuthGrantTypes.App, client: Companion, clientEntityId: Guid.NewGuid(),
            subject: Guid.NewGuid(), revokedAt: Now.UtcDateTime.AddDays(-400));
        _grantRecords.Add(shown);
        InstallsOf(shown, theirs);

        var connection = (await ListAsync()).Connections.Single();

        connection.Credentials.Should().ContainSingle().Which.HasDetails.Should().BeTrue(
            "the other member's install wrote nothing inside the window, so the list does not show it");
        connection.CanDeleteRecords.Should().BeFalse();
    }

    [Fact]
    public async Task CanDeleteRecords_ForTheViewersOwnTokenOnly()
    {
        var own = Grant(OAuthGrantTypes.Direct, label: "mine");
        var theirs = Grant(OAuthGrantTypes.Direct, label: "theirs", subject: Guid.NewGuid());
        _grantRecords.AddRange([own, theirs]);
        _buckets.Add(Bucket(SourceDataTypes.Glucose, theirs.Id, null, "Unknown", 3));

        var connections = (await ListAsync()).Connections;

        connections.Single(c => c.Name == "mine").CanDeleteRecords.Should().BeTrue();
        connections.Single(c => c.Name == "theirs").CanDeleteRecords.Should().BeFalse();
    }

    [Fact]
    public async Task DeleteRecords_OfAVerifiedApp_CoversEveryOwnInstallItFoldsTogether_RevokedIncluded()
    {
        var shown = Grant(OAuthGrantTypes.App, client: Companion, clientEntityId: Guid.NewGuid());
        var revoked = Grant(OAuthGrantTypes.App, client: Companion, clientEntityId: Guid.NewGuid(),
            revokedAt: Now.UtcDateTime.AddDays(-90));
        var unverified = Grant(OAuthGrantTypes.App, client: Companion, clientEntityId: shown.ClientEntityId,
            identity: OAuthClientIdentity.Unverified);
        Owns(shown);
        InstallsOf(shown, revoked, unverified);
        var deleted = new DataSourceDeleteResult { Success = true };
        _dataSources
            .Setup(d => d.DeleteWrittenDataAsync(It.IsAny<IReadOnlyCollection<Guid>>(), true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(deleted);

        (await Service().DeleteRecordsAsync(Viewer, [shown.Id], allowReimport: true)).Should().BeSameAs(deleted);

        Verify(shown.Id, revoked.Id);
    }

    [Fact]
    public async Task DeleteRecords_OfAToken_CoversThatTokenOnly()
    {
        var token = Grant(OAuthGrantTypes.Direct);
        Owns(token);

        await Service().DeleteRecordsAsync(Viewer, [token.Id], allowReimport: false);

        Verify(token.Id);
    }

    [Fact]
    public async Task DeleteRecords_OfAnAppAnotherMemberAlsoInstalled_DeletesNothing()
    {
        var own = Grant(OAuthGrantTypes.App, client: Companion, clientEntityId: Guid.NewGuid());
        var theirs = Grant(OAuthGrantTypes.App, client: Companion, clientEntityId: Guid.NewGuid(), subject: Guid.NewGuid());
        Owns(own);
        InstallsOf(own, theirs);

        var result = await Service().DeleteRecordsAsync(Viewer, [own.Id], allowReimport: false);

        result.ErrorCode.Should().Be(DataSourceDeleteError.NotFound);
        VerifyNothingDeleted();
    }

    [Fact]
    public async Task DeleteRecords_NamingTwoConnections_DeletesNothing()
    {
        var app = Grant(OAuthGrantTypes.App, client: Companion, clientEntityId: Guid.NewGuid());
        var token = Grant(OAuthGrantTypes.Direct);
        Owns(app);
        Owns(token);
        InstallsOf(app);

        (await Service().DeleteRecordsAsync(Viewer, [app.Id, token.Id], allowReimport: false)).ErrorCode
            .Should().Be(DataSourceDeleteError.NotFound);
        VerifyNothingDeleted();
    }

    [Fact]
    public async Task DeleteRecords_NamingAGrantOfAnotherMember_DeletesNothing()
    {
        var own = Grant(OAuthGrantTypes.App);
        Owns(own);
        var othersGrant = Guid.NewGuid();

        var result = await Service().DeleteRecordsAsync(Viewer, [own.Id, othersGrant], allowReimport: false);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(DataSourceDeleteError.NotFound);
        _dataSources.Verify(d => d.DeleteWrittenDataAsync(
            It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(OAuthGrantTypes.Guest)]
    [InlineData(OAuthGrantTypes.Follower)]
    public async Task DeleteRecords_OfACredentialTheListShowsNoConnectionFor_DeletesNothing(string grantType)
    {
        var grant = Grant(grantType);
        Owns(grant);

        var result = await Service().DeleteRecordsAsync(Viewer, [grant.Id], allowReimport: false);

        result.ErrorCode.Should().Be(DataSourceDeleteError.NotFound);
        _dataSources.Verify(d => d.DeleteWrittenDataAsync(
            It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DeleteRecords_OfNoGrant_DeletesNothing()
    {
        (await Service().DeleteRecordsAsync(Viewer, [], allowReimport: false)).ErrorCode
            .Should().Be(DataSourceDeleteError.NotFound);
        _dataSources.Verify(d => d.DeleteWrittenDataAsync(
            It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ASourceWithNoConnectionNamesTheKeyItsLatestRecordsAreReadBy()
    {
        var token = Grant(OAuthGrantTypes.Direct, "AAPS");
        _grantRecords.Add(token);
        _buckets.AddRange(
        [
            Bucket(SourceDataTypes.Glucose, null, null, "loop://iPhone", 5),
            Bucket(SourceDataTypes.Glucose, token.Id, null, "AAPS", 5),
        ]);

        var overview = await ListAsync();

        overview.OtherSources.Should().ContainSingle().Which.RecordsKey.Should().Be("source:loop://iPhone");
        overview.Connections.Should().ContainSingle().Which.Streams.Should().ContainSingle().Which.RecordsKey.Should().BeNull();
    }
}
