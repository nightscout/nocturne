using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Gluroo.Configurations;
using Nocturne.Connectors.Gluroo.Services;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Outbound;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services;

/// <summary>
///     Nobody knows whether Gluroo serves profiles, so a failed read of them is an error only after one has
///     worked. Nightscout serves them, so its failed read always is.
/// </summary>
public class GlurooProfileReadTests
{
    private const string ProfileStamp = "ProfileHistory";
    private const string Secret = "a-secret-value";
    private const string AnswerText = "text of the source";
    private const string OneProfile =
        """
        [{"_id":"5f8d0c1e8a7b4c3d9e5f0001","defaultProfile":"Default","startDate":"2026-01-01T00:00:00.000Z",
          "mills":1767225600000,"units":"mg/dl",
          "store":{"Default":{"dia":4,"basal":[{"time":"00:00","value":1.0,"timeAsSeconds":0}]}}}]
        """;

    private readonly InMemoryConnectorStateStore _state = new();
    private readonly StoringConnectorPublisher _publisher;

    public GlurooProfileReadTests() => _publisher = new StoringConnectorPublisher(_state);

    private static Func<HttpResponseMessage> Answers(HttpStatusCode status, string body = AnswerText) =>
        () => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static readonly Func<HttpResponseMessage> TimesOut =
        () => throw new TaskCanceledException("timeout", new TimeoutException());

    private bool? ProfileCame =>
        _state.Vendor.TryGetValue(ConnectorVendorStateKeys.ProfileCame, out var came) ? came.GetValue<bool>() : null;

    private static RecordingHttpMessageHandler Site(
        Func<HttpResponseMessage> profiles, Func<HttpResponseMessage>? treatments = null)
    {
        var at = DateTime.UtcNow.AddMinutes(-5);
        var entries = $$"""[{"_id":"64a1b2c3d4e5f60718293a4b","type":"sgv","sgv":120,"date":{{new DateTimeOffset(at).ToUnixTimeMilliseconds()}},"dateString":"{{at:O}}"}]""";
        var boluses = $$"""[{"_id":"64a1b2c3d4e5f60718293a4c","eventType":"Correction Bolus","insulin":1.5,"created_at":"{{at:O}}"}]""";
        return new RecordingHttpMessageHandler
        {
            Respond = uri => uri.AbsolutePath switch
            {
                var path when path.Contains("/api/v1/profile", StringComparison.Ordinal) => profiles(),
                var path when path.Contains("/api/v1/entries", StringComparison.Ordinal) => Answers(HttpStatusCode.OK, entries)(),
                var path when path.Contains("/api/v1/treatments", StringComparison.Ordinal) =>
                    (treatments ?? Answers(HttpStatusCode.OK, boluses))(),
                _ => Answers(HttpStatusCode.OK, "[]")(),
            },
        };
    }

    private Task<SyncResult> SyncAsync(
        Func<HttpResponseMessage> profiles, SyncRequest? request = null, Func<HttpResponseMessage>? treatments = null,
        IConnectorPublisher? publisher = null, bool syncProfiles = true)
    {
        var registration = new Mock<IConnectorRegistration<GlurooConnectorConfiguration>>();
        registration.Setup(r => r.Defaults).Returns(new GlurooConnectorConfiguration());
        return new GlurooConnectorService(
                new HttpClient(Site(profiles, treatments)),
                Mock.Of<IConnectorServerResolver<GlurooConnectorConfiguration>>(),
                NullLogger<GlurooConnectorService>.Instance,
                Mock.Of<IRetryDelayStrategy>(),
                registration.Object,
                new RecordLookups(),
                SettableTenantAccessor.Resolved(),
                TimeProvider.System,
                publisher ?? _publisher)
            .SyncDataAsync(
                request ?? new SyncRequest(),
                new GlurooConnectorConfiguration
                {
                    Url = "https://gluroo.example.com/",
                    ApiSecret = Secret,
                    MaxRetryAttempts = 1,
                    SyncProfiles = syncProfiles,
                },
                CancellationToken.None);
    }

    public static TheoryData<string> FailedReads() => ["400", "401", "500", "timeout", "unreadable"];

    private static Func<HttpResponseMessage> Fails(string how) => how switch
    {
        "timeout" => TimesOut,
        "unreadable" => Answers(HttpStatusCode.OK, "<html>"),
        _ => Answers((HttpStatusCode)int.Parse(how, System.Globalization.CultureInfo.InvariantCulture)),
    };

    [Theory]
    [MemberData(nameof(FailedReads))]
    public async Task Before_a_read_worked_a_failed_one_leaves_the_sync_successful(string how)
    {
        for (var sync = 0; sync < 2; sync++)
        {
            var result = await SyncAsync(Fails(how));

            result.Success.Should().BeTrue(string.Join("; ", result.Errors));
            result.Reason.Should().BeNull();
            result.ItemsSynced[SyncDataType.Glucose].Should().BeGreaterThan(0);
            result.ItemsSynced[SyncDataType.Boluses].Should().BeGreaterThan(0);
            result.ItemsSynced.Should().NotContainKey(SyncDataType.Profiles, "nothing was read");
        }

        _publisher.Offered.Should().ContainKeys("Entry", "Treatment");
        _state.Resume.Should().NotContainKey(ProfileStamp);
        ProfileCame.Should().BeFalse();
    }

    [Fact]
    public async Task Before_a_read_worked_a_failed_one_leaves_another_failure_an_error()
    {
        var result = await SyncAsync(Answers(HttpStatusCode.BadRequest), treatments: Answers(HttpStatusCode.Forbidden));

        result.Success.Should().BeFalse();
        result.FailedRead.Should().Be(new ConnectorFailedRead(ConnectorRead.Treatments, 403));
    }

    [Theory]
    [MemberData(nameof(FailedReads))]
    public async Task After_a_read_worked_a_failed_one_is_an_error(string how)
    {
        (await SyncAsync(Answers(HttpStatusCode.OK, OneProfile))).Success.Should().BeTrue();
        _state.Resume.Should().ContainKey(ProfileStamp);

        var result = await SyncAsync(Fails(how));

        result.Success.Should().BeFalse();
        result.FailedRead.Should().Be(new ConnectorFailedRead(
            ConnectorRead.Profiles, int.TryParse(how, out var status) ? status : null));
        ProfileCame.Should().BeTrue();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task After_a_cursor_reset_a_failed_read_is_an_error_when_a_profile_is_stored(bool stored, bool succeeds)
    {
        await SyncAsync(Answers(HttpStatusCode.OK, OneProfile));
        _publisher.HoldsProfile = stored;

        var result = await SyncAsync(Answers(HttpStatusCode.BadRequest), SyncRequest.Reset(null, DateTime.UtcNow, null));

        _state.Resume.Should().NotContainKey(ProfileStamp, "the reset cleared the stamp");
        result.Success.Should().Be(succeeds, string.Join("; ", result.Errors));
    }

    [Fact]
    public async Task After_an_empty_answer_a_failed_read_is_an_error_and_no_profile_has_come()
    {
        (await SyncAsync(Answers(HttpStatusCode.OK, "[]"))).Success.Should().BeTrue();
        ProfileCame.Should().BeFalse();

        (await SyncAsync(Answers(HttpStatusCode.BadRequest))).Success.Should().BeFalse();
        ProfileCame.Should().BeFalse();
    }

    [Fact]
    public async Task When_the_stamp_cannot_be_read_a_failed_read_is_an_error()
    {
        var asked = false;
        var state = new InMemoryConnectorStateStore
        {
            BeforeRead = _ =>
            {
                if (asked)
                    throw new ConnectorStoreUnavailableException("down", new TimeoutException());
            },
        };

        var result = await SyncAsync(
            () =>
            {
                asked = true;
                return Answers(HttpStatusCode.BadRequest)();
            },
            new SyncRequest { From = DateTime.UtcNow.AddDays(-1), To = DateTime.UtcNow, DataTypes = [SyncDataType.Profiles] },
            publisher: new StoringConnectorPublisher(state));

        result.Success.Should().BeFalse();
        result.FailedRead.Should().Be(new ConnectorFailedRead(ConnectorRead.Profiles, 400));
    }

    [Fact]
    public async Task A_request_that_Nocturne_refuses_to_send_is_an_error()
    {
        var result = await SyncAsync(() => throw new OutboundRefusedException("link-local", isFinal: true));

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.RequestRefused);
        result.FailedRead.Should().BeNull();
        ProfileCame.Should().BeNull("the source was not asked");
    }

    [Fact]
    public async Task A_profile_that_could_not_be_stored_is_an_error()
    {
        var metadata = new Mock<IMetadataPublisher>();
        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Metadata).Returns(metadata.Object);
        publisher.Setup(p => p.State).Returns(_state);

        var result = await SyncAsync(
            Answers(HttpStatusCode.OK, OneProfile), new SyncRequest { DataTypes = [SyncDataType.Profiles] }, publisher: publisher.Object);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.PublishFailed);
        _state.Resume.Should().NotContainKey(ProfileStamp);
        ProfileCame.Should().BeTrue("a profile came, though it was not stored");
    }

    [Fact]
    public async Task A_site_with_no_profile_route_has_sent_no_profile()
    {
        (await SyncAsync(Answers(HttpStatusCode.NotFound))).Success.Should().BeTrue();

        ProfileCame.Should().BeFalse();
    }

    [Theory]
    [InlineData("""[{"_id":"5f8d0c1e8a7b4c3d9e5f0001","defaultProfile":"Default","startDate":"2026-01-01T00:00:00.000Z"}]""")]
    [InlineData("""[{"_id":"5f8d0c1e8a7b4c3d9e5f0001","defaultProfile":"Default","startDate":"2026-01-01T00:00:00.000Z","store":{}}]""")]
    public async Task A_document_without_a_store_is_no_profile(string document)
    {
        (await SyncAsync(Answers(HttpStatusCode.OK, document))).Success.Should().BeTrue();

        ProfileCame.Should().BeFalse();
    }

    [Fact]
    public async Task A_failed_read_after_an_older_version_read_the_history_still_says_that_no_profile_came()
    {
        _state.Resume[ProfileStamp] = DateTime.UtcNow.AddDays(-1);

        (await SyncAsync(Answers(HttpStatusCode.BadRequest))).Success.Should().BeFalse();

        ProfileCame.Should().BeFalse();
    }

    [Fact]
    public async Task Once_a_profile_came_an_empty_answer_does_not_take_that_back()
    {
        await SyncAsync(Answers(HttpStatusCode.OK, OneProfile));
        await SyncAsync(Answers(HttpStatusCode.OK, "[]"));

        ProfileCame.Should().BeTrue();
    }

    [Fact]
    public async Task A_profile_stored_before_the_connector_kept_whether_one_came_counts_as_one()
    {
        _publisher.HoldsProfile = true;

        await SyncAsync(Answers(HttpStatusCode.NotFound));

        ProfileCame.Should().BeTrue();
    }

    [Fact]
    public async Task A_sync_that_does_not_ask_for_profiles_keeps_nothing_about_them()
    {
        await SyncAsync(Answers(HttpStatusCode.BadRequest), new SyncRequest { DataTypes = [SyncDataType.Glucose] });
        await SyncAsync(Answers(HttpStatusCode.BadRequest), syncProfiles: false);

        ProfileCame.Should().BeNull();
    }

    [Fact]
    public async Task Nothing_kept_about_the_failed_read_holds_text_of_the_source()
    {
        await SyncAsync(Answers(HttpStatusCode.OK, OneProfile));

        var result = await SyncAsync(Answers(HttpStatusCode.BadRequest));

        System.Text.Json.JsonSerializer.Serialize(result.FailedRead).Should().Be("""{"Read":"Profiles","Status":400}""");
    }

    [Theory]
    [InlineData("400", 400)]
    [InlineData("500", 500)]
    [InlineData("timeout", null)]
    public async Task A_failed_profile_read_of_Nightscout_is_an_error_from_the_first_sync_on(string how, int? status)
    {
        var registration = new Mock<IConnectorRegistration<NightscoutConnectorConfiguration>>();
        registration.Setup(r => r.Defaults).Returns(new NightscoutConnectorConfiguration());
        var service = new NightscoutConnectorService(
            new HttpClient(Site(Fails(how))),
            Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(),
            NullLogger<NightscoutConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            registration.Object,
            new RecordLookups(),
            SettableTenantAccessor.Resolved(),
            TimeProvider.System,
            _publisher);

        var result = await service.SyncDataAsync(
            new SyncRequest(),
            new NightscoutConnectorConfiguration { Url = "https://nscout.example.com/", ApiSecret = Secret, MaxRetryAttempts = 1 },
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.FailedRead.Should().Be(new ConnectorFailedRead(ConnectorRead.Profiles, status));
        ProfileCame.Should().BeNull();
    }
}
