using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Core.Models.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>
/// The pump whose profile documents keep the bare id is the first one with a profile that a tenant's sync
/// maps, and stays the same pump on every later run, whatever order Glooko lists them in. A run that
/// cannot read the owner publishes no profile.
/// </summary>
public class GlookoProfilePumpOwnerSyncTests
{
    private const string Mills = "1768003200000";

    private static string V3Pump(string pump) =>
        $"\"{pump}\":{{\"2026-01-10T00:00:00Z\":{{\"basalSettings\":{{\"activeBasalProgram\":\"Default\"}},"
        + "\"pumpProfilesBasal\":[{\"segments\":{\"profileName\":\"Default\",\"current\":true,"
        + "\"data\":[{\"segmentStart\":0.0,\"duration\":24.0,\"value\":0.8}]}}]}}";

    private static string V3Programless(string pump) => $"\"{pump}\":{{\"2026-01-10T00:00:00Z\":{{}}}}";

    private static string V3Pumps(params string[] pumpEntries) =>
        "{\"deviceSettings\":{\"pumps\":{" + string.Join(",", pumpEntries) + "}}}";

    private static string Settings(params string[] pumps) => V3Pumps(pumps.Select(V3Pump).ToArray());

    private static string Ssv2Snapshot(string pump) =>
        $"{{\"pump_guid\":\"{pump}\",\"guid\":\"g-{pump}\",\"pump_timestamp\":\"2026-01-10T00:00:00.000Z\","
        + "\"soft_deleted\":false,\"active_insulin_time\":10800,"
        + "\"basal_settings\":[{\"is_current\":true,\"profile_id\":\"1\",\"profile_name\":\"1\","
        + "\"segments\":[{\"start\":0,\"end\":86399,\"segment_id\":\"0\",\"rate\":1}]}],\"bolus_settings\":[]}";

    private static string Ssv2Programless(string pump) =>
        $"{{\"pump_guid\":\"{pump}\",\"guid\":\"g-{pump}\",\"pump_timestamp\":\"2026-01-10T00:00:00.000Z\","
        + "\"soft_deleted\":false,\"active_insulin_time\":10800}";

    private static string Ssv2Page(params string[] records) =>
        "{\"lastPage\":true,\"lastUpdatedAt\":\"2026-01-10T00:00:00.000Z\",\"lastGuid\":\"g-last\",\"settings\":["
        + string.Join(",", records) + "]}";

    private sealed class Run(IConnectorStateStore state)
    {
        public List<Profile> Profiles { get; } = [];

        public bool ProfilesLand { get; init; } = true;

        public int Activations { get; private set; }

        public SyncResult Result { get; private set; } = null!;

        public async Task<Run> V3Async(string settings)
        {
            var publisher = Publisher();
            publisher.Setup(p => p.Metadata.PublishProfileActivationsAsync(
                    It.IsAny<IEnumerable<ProfileActivation>>(), It.IsAny<string>(),
                    It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Callback(() => Activations++)
                .ReturnsAsync(true);

            Result = await Service(new SettingsHandler(settings), publisher).SyncDataAsync(
                new SyncRequest { DataTypes = [SyncDataType.Profiles, SyncDataType.StateSpans], From = DateTime.UtcNow.AddDays(-3) },
                GlookoSyncHarness.Config(useV3Api: true), CancellationToken.None);
            return this;
        }

        public async Task<Run> Ssv2Async(string settings)
        {
            var config = GlookoSyncHarness.Config(useV3Api: false);
            config.UseSsv2Sync = true;

            Result = await Service(new Ssv2SettingsHandler(settings), Publisher()).SyncDataAsync(
                new SyncRequest { DataTypes = [SyncDataType.Profiles] }, config, CancellationToken.None);
            return this;
        }

        private static GlookoConnectorService Service(HttpMessageHandler handler, Mock<IConnectorPublisher> publisher) =>
            new(new HttpClient(handler), new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null),
                NullLogger<GlookoConnectorService>.Instance, Mock.Of<IRetryDelayStrategy>(), new StaticGlookoTokenProvider(),
                TimeProvider.System, publisher.Object, mealMatchLinker: null, timezoneTimelineService: null,
                endpointPause: TimeSpan.Zero);

        private Mock<IConnectorPublisher> Publisher()
        {
            var publisher = new Mock<IConnectorPublisher> { DefaultValue = DefaultValue.Mock };
            publisher.Setup(p => p.IsAvailable).Returns(true);
            publisher.SetupGet(p => p.State).Returns(state);
            publisher.Setup(p => p.Metadata.PublishProfilesAsync(
                    It.IsAny<IEnumerable<Profile>>(), It.IsAny<string>(),
                    It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<Profile>, string, WriteOrigin, CancellationToken>((p, _, _, _) => Profiles.AddRange(p))
                .ReturnsAsync(ProfilesLand);
            return publisher;
        }
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task An_ssv2_profile_is_counted_only_when_its_save_succeeded(bool lands, int counted)
    {
        var run = await new Run(new InMemoryConnectorStateStore()) { ProfilesLand = lands }.Ssv2Async(Ssv2Page(Ssv2Snapshot("pump-a")));

        run.Profiles.Should().ContainSingle();
        run.Result.Success.Should().Be(lands, string.Join("; ", run.Result.Errors));
        run.Result.ItemsSynced[SyncDataType.Profiles].Should().Be(counted);
    }

    [Fact]
    public async Task The_first_pump_a_sync_sees_is_recorded_as_the_owner_of_the_bare_ids()
    {
        var state = new InMemoryConnectorStateStore();

        await new Run(state).V3Async(Settings("pump-b", "pump-a"));

        state.Vendor[BareKeyOwner.StateKey].GetValue<string>().Should().Be("pump-b");
    }

    [Fact]
    public async Task A_later_sync_listing_the_pumps_in_another_order_leaves_the_owner_as_it_was()
    {
        var state = new InMemoryConnectorStateStore();
        await new Run(state).V3Async(Settings("pump-b", "pump-a"));

        await new Run(state).V3Async(Settings("pump-a", "pump-b"));

        state.Vendor[BareKeyOwner.StateKey].GetValue<string>().Should().Be("pump-b");
    }

    [Fact]
    public async Task A_sync_that_sees_no_pump_records_no_owner()
    {
        var state = new InMemoryConnectorStateStore();

        await new Run(state).V3Async(Settings());

        state.Vendor.Should().NotContainKey(BareKeyOwner.StateKey);
    }

    [Fact]
    public async Task A_v3_sync_of_two_pumps_publishes_the_owners_profile_under_the_bare_id_and_the_others_under_its_own()
    {
        var run = await new Run(new InMemoryConnectorStateStore()).V3Async(Settings("pump-a", "pump-b"));

        run.Profiles.Select(p => p.Id).Should().BeEquivalentTo([$"glooko_{Mills}", $"glooko_pump-b_{Mills}"]);
    }

    [Fact]
    public async Task An_ssv2_sync_publishes_the_owners_snapshot_under_the_bare_id_and_another_pumps_under_its_own()
    {
        var state = new InMemoryConnectorStateStore();
        state.Vendor[BareKeyOwner.StateKey] = JsonValue.Create("pump-a")!;

        var owner = await new Run(state).Ssv2Async(Ssv2Page(Ssv2Snapshot("pump-a")));
        var other = await new Run(state).Ssv2Async(Ssv2Page(Ssv2Snapshot("pump-b")));

        owner.Profiles.Should().ContainSingle().Which.Id.Should().Be($"glooko_{Mills}");
        other.Profiles.Should().ContainSingle().Which.Id.Should().Be($"glooko_pump-b_{Mills}");
    }

    [Fact]
    public async Task A_v3_pump_with_no_snapshot_or_program_listed_first_does_not_take_the_bare_ids()
    {
        var state = new InMemoryConnectorStateStore();

        var run = await new Run(state).V3Async(V3Pumps("\"empty\":{}", V3Programless("programless"), V3Pump("pump-b")));

        state.Vendor[BareKeyOwner.StateKey].GetValue<string>().Should().Be("pump-b");
        run.Profiles.Should().ContainSingle().Which.Id.Should().Be($"glooko_{Mills}");
    }

    [Fact]
    public async Task A_v3_sync_where_no_pump_maps_records_no_owner()
    {
        var state = new InMemoryConnectorStateStore();

        await new Run(state).V3Async(V3Pumps("\"empty\":{}", V3Programless("programless")));

        state.Vendor.Should().NotContainKey(BareKeyOwner.StateKey);
    }

    [Fact]
    public async Task An_ssv2_snapshot_with_no_program_does_not_take_the_bare_ids()
    {
        var state = new InMemoryConnectorStateStore();

        var run = await new Run(state).Ssv2Async(Ssv2Page(Ssv2Programless("pump-a")));

        run.Profiles.Should().BeEmpty();
        state.Vendor.Should().NotContainKey(BareKeyOwner.StateKey);
    }

    [Fact]
    public async Task An_ssv2_sync_takes_the_bare_ids_for_the_pump_it_maps()
    {
        var state = new InMemoryConnectorStateStore();

        var run = await new Run(state).Ssv2Async(Ssv2Page(Ssv2Snapshot("pump-b")));

        state.Vendor[BareKeyOwner.StateKey].GetValue<string>().Should().Be("pump-b");
        run.Profiles.Should().ContainSingle().Which.Id.Should().Be($"glooko_{Mills}");
    }

    [Fact]
    public async Task A_v3_sync_that_cannot_read_the_owner_publishes_no_profile_and_reports_the_failure_but_syncs_the_rest()
    {
        var run = await new Run(new OwnerUnreadableStore()).V3Async(Settings("pump-a", "pump-b"));

        run.Profiles.Should().BeEmpty();
        run.Activations.Should().BePositive();
        run.Result.Errors.Should().ContainMatch("*Profiles*");
        run.Result.Success.Should().BeFalse();
        run.Result.Reason.Should().Be(ConnectorSyncReason.PublishFailed);
    }

    [Fact]
    public async Task An_ssv2_sync_that_cannot_read_the_owner_publishes_no_profile_and_reports_the_failure()
    {
        var state = new OwnerUnreadableStore();

        var run = await new Run(state).Ssv2Async(Ssv2Page(Ssv2Snapshot("pump-a"), Ssv2Snapshot("pump-b")));

        run.Profiles.Should().BeEmpty();
        run.Result.Errors.Should().ContainMatch("*Profiles*");
        state.Inner.Vendor.Should().NotContainKey(BareKeyOwner.StateKey);
        state.Inner.Vendor.Should().NotContainKey(GlookoConstants.Ssv2PumpSettingsPath);
    }

    private sealed class OwnerUnreadableStore : IConnectorStateStore
    {
        public InMemoryConnectorStateStore Inner { get; } = new();

        public Task<IReadOnlyDictionary<string, DateTime>> ResumeAsync(string source, CancellationToken cancellationToken = default) =>
            Inner.ResumeAsync(source, cancellationToken);

        public Task SetResumeAsync(
            string source, IReadOnlyDictionary<string, DateTime?> changes, CancellationToken cancellationToken = default) =>
            Inner.SetResumeAsync(source, changes, cancellationToken);

        public Task<JsonNode?> VendorAsync(string source, string key, CancellationToken cancellationToken = default) =>
            key == BareKeyOwner.StateKey
                ? throw new ConnectorStoreUnavailableException("The state store is down.", new IOException())
                : Inner.VendorAsync(source, key, cancellationToken);

        public Task SetVendorAsync(string source, string key, JsonNode? value, CancellationToken cancellationToken = default) =>
            Inner.SetVendorAsync(source, key, value, cancellationToken);

        public Task ClearAsync(string source, ConnectorStateSlots slots, CancellationToken cancellationToken = default) =>
            Inner.ClearAsync(source, slots, cancellationToken);
    }

    private sealed class Ssv2SettingsHandler(string settings) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    request.RequestUri?.AbsolutePath.Contains(GlookoConstants.Ssv2PumpSettingsPath, StringComparison.OrdinalIgnoreCase) == true
                        ? settings
                        : "{\"lastPage\":true}",
                    Encoding.UTF8, "application/json"),
            });
    }

    private sealed class SettingsHandler(string settings) : DelegatingHandler(new GlookoEndpointHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.RequestUri?.AbsolutePath.Contains(GlookoConstants.V3DeviceSettingsPath, StringComparison.OrdinalIgnoreCase) == true
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(settings, Encoding.UTF8, "application/json"),
                })
                : base.SendAsync(request, cancellationToken);
    }
}
