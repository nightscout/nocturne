using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Models;
using Nocturne.API.Services.Connectors;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Connectors;

[Trait("Category", "Unit")]
public class LatestRecordsServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly HashSet<string> Everything = [.. RoleSeeds.Permissions[RoleSeeds.Owner]];

    private readonly Mock<ISourceOwnedDataReader> _data = new();
    private readonly Mock<IOAuthGrantRepository> _grants = new();
    private readonly Mock<IRejectedUploadStore> _rejected = new();
    private readonly List<OAuthGrantRecord> _stored = [];
    private readonly List<ArrivedRecords> _arrivals = [];
    private RecordOrigin? _origin;
    private ReadableRecords? _readable;
    private DateTime _since;
    private IReadOnlyCollection<string>? _names;

    private Task<LatestRecords?> ReadAsync(string source, HashSet<string>? scopes = null, bool clamped = false)
    {
        _data.Setup(d => d.ApsSnapshotDevicesAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ApsDeviceLastSeen("Pixel 9", null, Now.UtcDateTime, nameof(AidAlgorithm.AndroidAps))]);
        _data.Setup(d => d.LatestArrivalsAsync(
                It.IsAny<RecordOrigin>(), It.IsAny<ReadableRecords>(), It.IsAny<DateTime>(), 20, It.IsAny<CancellationToken>()))
            .Callback((RecordOrigin origin, ReadableRecords readable, DateTime since, int _, CancellationToken _) =>
                (_origin, _readable, _since) = (origin, readable, since))
            .ReturnsAsync(_arrivals);
        _grants.Setup(g => g.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) => _stored.SingleOrDefault(g => g.Id == id));
        _grants.Setup(g => g.ListAppGrantsOfClientsAsync(
                It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> clients, IReadOnlyCollection<string> software, CancellationToken _) =>
            [
                .. _stored.Where(g => g.GrantType == OAuthGrantTypes.App
                    && ((g.ClientEntityId is { } client && clients.Contains(client))
                        || (g.Client?.SoftwareId is { } id && software.Contains(id)))),
            ]);
        _rejected.Setup(r => r.CountNamingAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyCollection<string> names, CancellationToken _) => _names = names)
            .ReturnsAsync(3);

        return new LatestRecordsService(_data.Object, _grants.Object, _rejected.Object, new FakeTimeProvider(Now))
            .GetAsync(source, scopes ?? Everything, clamped);
    }

    private OAuthGrantRecord Grant(
        string type, string? label = null, OAuthGrantClient? client = null, Guid? clientEntityId = null,
        DateTime? revokedAt = null, OAuthClientIdentity identity = OAuthClientIdentity.Claimed)
    {
        var grant = new OAuthGrantRecord(
            Guid.NewGuid(), Guid.NewGuid(), clientEntityId, client, identity, Guid.NewGuid(), null, type, ["*"], label,
            Now.UtcDateTime.AddDays(-10), null, null, null, revokedAt, null, null, null, null, null, false, false);
        _stored.Add(grant);
        return grant;
    }

    private static OAuthGrantClient Client(string software, string name = "Loop") =>
        new("client", name, null, null, software);

    private void Arrived(object record, RecordHiddenReason? hiddenBy = null) =>
        _arrivals.Add(new ArrivedRecords(
            record.GetType(),
            [new ArrivedRecord(Guid.NewGuid(), Now.UtcDateTime.AddHours(-5), Now.UtcDateTime.AddMinutes(-1), hiddenBy, record)]));

    [Fact]
    public async Task ATokenIsReadByItsGrant_ARevokedOneToo()
    {
        var token = Grant(OAuthGrantTypes.Direct, "Phone", revokedAt: Now.UtcDateTime);

        var records = await ReadAsync($"token:{token.Id}");

        records!.Name.Should().Be("Phone");
        _origin.Should().BeOfType<RecordOrigin.Credentials>().Which.GrantIds.Should().Equal(token.Id);
        _since.Should().Be(Now.UtcDateTime.AddDays(-records.WindowDays));
        records.LimitPerType.Should().Be(20);
    }

    [Theory]
    [InlineData(OAuthClientIdentity.Claimed)]
    [InlineData(OAuthClientIdentity.Verified)]
    public async Task AKnownAppIsReadByEveryInstall(OAuthClientIdentity identity)
    {
        var one = Grant(OAuthGrantTypes.App, client: Client("com.loop"), clientEntityId: Guid.NewGuid(), identity: identity);
        var other = Grant(OAuthGrantTypes.App, client: Client("com.loop"), clientEntityId: Guid.NewGuid(), identity: identity);
        Grant(OAuthGrantTypes.App, client: Client("com.loop"), clientEntityId: Guid.NewGuid(), identity: OAuthClientIdentity.Unverified);

        (await ReadAsync("app:com.loop"))!.Name.Should().Be("Loop");

        _origin.Should().BeOfType<RecordOrigin.Credentials>().Which.GrantIds
            .Should().BeEquivalentTo([one.Id, other.Id], "an app that is not known under its software id is another connection");
    }

    [Fact]
    public async Task AnUnverifiedAppIsReadByItsClient()
    {
        var client = Guid.NewGuid();
        var grant = Grant(OAuthGrantTypes.App, client: Client("com.loop"), clientEntityId: client, identity: OAuthClientIdentity.Unverified);

        await ReadAsync($"app:{client}");

        _origin.Should().BeOfType<RecordOrigin.Credentials>().Which.GrantIds.Should().Equal(grant.Id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("token:")]
    [InlineData("nonsense")]
    [InlineData("other:thing")]
    [InlineData("connector:no-such-connector")]
    [InlineData("token:not-a-guid")]
    [InlineData("app:no.such.app")]
    public async Task AKeyOfNoConnection_IsNotFoundAndReadsNothing(string key)
    {
        (await ReadAsync(key)).Should().BeNull();
        _origin.Should().BeNull();
    }

    [Theory]
    [InlineData(OAuthGrantTypes.Guest)]
    [InlineData(OAuthGrantTypes.Follower)]
    [InlineData(OAuthGrantTypes.App)]
    public async Task AGrantThatIsNotAToken_IsNotReadAsOne(string type)
    {
        var grant = Grant(type);

        (await ReadAsync($"token:{grant.Id}")).Should().BeNull();
    }

    [Fact]
    public async Task AConnectorIsReadByItsDataSource_AndItsRejectedUploadsByThatAlone()
    {
        Arrived(new SensorGlucose { Mgdl = 100, Device = "shared-device" });

        await ReadAsync("connector:dexcom");

        _origin.Should().Be(new RecordOrigin.Handle(DataSources.DexcomConnector));
        _names.Should().Equal(DataSources.DexcomConnector);
    }

    [Fact]
    public async Task ASourceWithNoConnectionIsReadByItsHandle_WhateverCharactersItHolds()
    {
        await ReadAsync("source:loop://iPhone");

        _origin.Should().Be(new RecordOrigin.Handle("loop://iPhone"));
    }

    [Theory]
    [InlineData("Pixel 9", null, "Pixel 9")]
    [InlineData("loop://iPhone", null, "loop://iPhone")]
    [InlineData("dev-sample", "dev-sample", null)]
    public async Task ASourceWithNoConnectionHasTheNameTheConnectionsListGivesIt(string key, string? dataSource, string? device)
    {
        Arrived(new Bolus { Insulin = 1, DataSource = dataSource, Device = device });

        var records = await ReadAsync($"source:{key}");

        var listed = DataSourceService.DescribeStream(dataSource, device, new HashSet<string> { "Pixel 9" });
        (records!.Name, records.Kind, records.ReportedAs).Should().Be((listed.Name, listed.Kind, key));
    }

    [Fact]
    public async Task ARecordKeepsBothTimesItsReasonAndItsValues()
    {
        var reading = new SensorGlucose { Mgdl = 142 };
        Arrived(reading, RecordHiddenReason.CopyOfAnother);

        var records = await ReadAsync("source:loop://iPhone");

        var type = records!.Types.Should().ContainSingle().Subject;
        type.Type.Should().Be(LatestRecordType.SensorGlucose);
        var record = type.Records.Should().ContainSingle().Subject;
        record.Mills.Should().Be(Now.AddHours(-5).ToUnixTimeMilliseconds());
        record.ReceivedMills.Should().Be(Now.AddMinutes(-1).ToUnixTimeMilliseconds());
        record.HiddenBy.Should().Be(RecordHiddenReason.CopyOfAnother);
        record.Record.Should().BeSameAs(reading);
    }

    [Fact]
    public async Task RejectedUploadsAreCountedByTheNamesTheSourceUses()
    {
        var token = Grant(OAuthGrantTypes.Direct, "Phone");
        Arrived(new Bolus { Insulin = 1, App = "Loop", Device = "loop://iPhone", DataSource = "api" });
        Arrived(new SensorGlucose { Mgdl = 100, Device = "Unknown" });

        var records = await ReadAsync($"token:{token.Id}");

        records!.RejectedUploads.Should().Be(3);
        _names.Should().BeEquivalentTo(["Phone", "Loop", "loop://iPhone"], "'api' and 'Unknown' name every uploader");
    }

    [Fact]
    public async Task AStatusWithoutASnapshotNamesItsSourceToo_AndNotTheSite()
    {
        Arrived(new DeviceStatusExtras { TenantId = Guid.NewGuid(), DataSource = "dev-sample", Device = "Pixel 9" });

        var records = await ReadAsync("source:dev-sample");

        records!.Name.Should().Be(DataSourceService.DescribeStream("dev-sample", null, new HashSet<string>()).Name);
        _names.Should().Contain("Pixel 9");
        System.Text.Json.JsonSerializer.Serialize(records.Types.Single().Records.Single().Record)
            .Should().NotContainEquivalentOf("tenantId");
    }

    [Fact]
    public async Task RejectedUploadsAreNotCountedForAMemberWhoMayNotOpenThem()
    {
        var withoutSettings = await ReadAsync("source:x", [Scope.DevicesRead, Scope.GlucoseRead]);
        var clamped = await ReadAsync("source:x", clamped: true);

        withoutSettings!.RejectedUploads.Should().BeNull();
        clamped!.RejectedUploads.Should().BeNull();
        _names.Should().BeNull();
    }

    [Fact]
    public async Task TheAnswerSaysWhatTheReadersAccessLeavesOut()
    {
        var owner = await ReadAsync("source:x");
        (owner!.TypesWithheld, owner.LimitedTo24Hours).Should().Be((false, false));

        var member = await ReadAsync("source:x", [Scope.DevicesRead], clamped: true);
        (member!.TypesWithheld, member.LimitedTo24Hours).Should().Be((true, true));
        _readable!.Models.Should().Contain(typeof(ApsSnapshot)).And.NotContain(typeof(SensorGlucose));
    }
}
