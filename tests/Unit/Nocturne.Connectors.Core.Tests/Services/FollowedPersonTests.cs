using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Models.Connectors;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>A connector remembers whose data the site holds, and stores nothing of another person until one is chosen.</summary>
public class FollowedPersonTests
{
    private static readonly ListedPerson Ann = new("p1", "Ann");
    private static readonly ListedPerson Bob = new("p2", "Bob");

    private readonly InMemoryConnectorStateStore _store = new();

    public class TestConfig : BaseConnectorConfiguration;

    private sealed class ProbeConnector(IConnectorPublisher publisher) : BaseConnectorService<TestConfig>(
        new HttpClient(),
        new ConnectorServerResolver<TestConfig>(null, null, null),
        NullLogger<ProbeConnector>.Instance,
        new RecordingRetryDelayStrategy(),
        TimeProvider.System,
        publisher)
    {
        protected override string ConnectorSource => "probe-connector";
        public override string ServiceName => "Probe";
        public override List<SyncDataType> SupportedDataTypes => [SyncDataType.Glucose];

        protected override Task<bool> EnsureAuthenticatedAsync(TestConfig config, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        protected override Task<SyncResult> PerformSyncInternalAsync(
            SyncRequest request, TestConfig config, CancellationToken cancellationToken) =>
            Task.FromResult(new SyncResult { Success = true });

        public Task<ConnectorSyncReason?> Keep(ListedPerson person, bool named) =>
            KeepPersonAsync(person, named, CancellationToken.None);
    }

    private Task<ConnectorSyncReason?> Keep(ListedPerson person, bool named = false) =>
        new ProbeConnector(new StoringConnectorPublisher(_store)).Keep(person, named);

    private FollowedPerson? Kept => FollowedPerson.FromStored(_store.Vendor.GetValueOrDefault(FollowedPerson.VendorStateKey));

    [Fact]
    public async Task The_first_person_is_kept_and_goes_on()
    {
        (await Keep(Ann)).Should().BeNull();
        (await Keep(Ann with { Id = " P1 " })).Should().BeNull("an id differs in case and blanks only by who writes it");

        Kept!.Person.Name.Should().Be("Ann");
        Kept.Other.Should().BeNull();
    }

    [Fact]
    public async Task Another_person_stops_each_run_and_the_first_stays_kept()
    {
        await Keep(Ann);

        (await Keep(Bob)).Should().Be(ConnectorSyncReason.OtherPersonListed);
        (await Keep(Bob)).Should().Be(ConnectorSyncReason.OtherPersonListed);

        Kept.Should().Be(new FollowedPerson(Ann, Bob));
    }

    [Fact]
    public async Task The_question_ends_when_the_account_lists_the_first_person_again()
    {
        await Keep(Ann);
        await Keep(Bob);

        (await Keep(Ann)).Should().BeNull();

        Kept.Should().Be(new FollowedPerson(Ann, null));
    }

    [Fact]
    public async Task A_person_the_settings_name_replaces_the_one_kept()
    {
        await Keep(Ann);

        (await Keep(Bob, named: true)).Should().BeNull();

        Kept.Should().Be(new FollowedPerson(Bob, null));
    }

    [Fact]
    public async Task A_run_fails_when_it_cannot_read_who_is_kept()
    {
        var store = new InMemoryConnectorStateStore
        {
            BeforeRead = _ => throw new ConnectorStoreUnavailableException("down", new TimeoutException()),
        };

        var keep = () => new ProbeConnector(new StoringConnectorPublisher(store)).Keep(Ann, named: false);

        await keep.Should().ThrowAsync<ConnectorStoreUnavailableException>();
    }
}
