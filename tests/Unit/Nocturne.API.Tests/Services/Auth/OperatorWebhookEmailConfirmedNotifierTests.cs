using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.Auth;

[Trait("Category", "Unit")]
public class OperatorWebhookEmailConfirmedNotifierTests
{
    private const string WebhookUrl = "https://operator.example/email-confirmed?key=secret-key";
    private const string StoredAddress = "A.Member@Example.test";

    // Postgres keeps microseconds; the message carries the stored value, not a rounded one.
    private static readonly DateTime StoredConfirmedAt =
        new DateTime(2026, 11, 21, 10, 30, 0, DateTimeKind.Utc).AddTicks(1_234_560);

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method, request.RequestUri!, await request.Content!.ReadAsStringAsync(ct)));
            return await answer(request);
        }
    }

    private readonly ListLogger<OperatorWebhookEmailConfirmedNotifier> _logger = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly Mock<ISubjectRepository> _subjects = new();
    private readonly Mock<ITenantMembershipRepository> _members = new();
    private readonly Guid _subjectId = Guid.CreateVersion7();

    private OperatorWebhookEmailConfirmedNotifier Notifier(Handler handler, string? url = WebhookUrl)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(OperatorWebhook.EmailConfirmedClient))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        return new OperatorWebhookEmailConfirmedNotifier(
            factory.Object, Options.Create(new OperatorConfiguration { EmailConfirmedWebhookUrl = url }),
            _subjects.Object, _members.Object, _time, _logger);
    }

    private static Handler Answering(HttpStatusCode status) =>
        new(_ => Task.FromResult(new HttpResponseMessage(status)));

    private void Stored(string? email = StoredAddress, DateTime? confirmedAt = null, bool owner = true)
    {
        confirmedAt ??= StoredConfirmedAt;
        _subjects.Setup(s => s.GetAsync(_subjectId, It.IsAny<CancellationToken>())).ReturnsAsync(new SubjectRecord(
            _subjectId, "Member", null, email, email is null ? null : confirmedAt, null, IsActive: true,
            IsSystemSubject: false, IsDemoSubject: false, SubjectKind.Local, IsPlatformAdmin: false, "Approved",
            null, null, null, null, DateTime.UtcNow, DateTime.UtcNow, null, []));
        _members.Setup(m => m.ListMembershipsOfSubjectAsync(_subjectId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new SubjectMembership(Tenant(), Membership(owner))]);
    }

    private TenantMemberRecord Membership(bool owner) => new(
        Id: Guid.CreateVersion7(), TenantId: Guid.CreateVersion7(), SubjectId: _subjectId, SubjectName: "Member",
        SubjectUsername: null, SubjectIsActive: true, IsSystemSubject: false, IsDemoSubject: false,
        SubjectKind: SubjectKind.Local, HomeServer: null, IsPlatformAdmin: false, HasConfirmedEmail: true,
        Roles: [new TenantMemberRoleRecord(Guid.CreateVersion7(), "Role", owner ? RoleSeeds.Owner : "follower", [])],
        DirectPermissions: null, Label: null, Username: null, LimitTo24Hours: false, AccessEndsAt: null,
        LastUsedAt: null, CreatedFromInviteId: null, SysCreatedAt: DateTime.UtcNow, Reasons: []);

    private static TenantRecord Tenant() => new(
        Guid.CreateVersion7(), "home", "Home", true, false, false, false, null, null, null, null, null, null, null,
        null, null, null, null, DateTime.UtcNow, DateTime.UtcNow, null);

    /// <summary>Runs delivery to its end, moving the clock past each wait between attempts.</summary>
    private async Task DeliverAsync(OperatorWebhookEmailConfirmedNotifier notifier)
    {
        var delivery = notifier.NotifyAsync(_subjectId);
        while (!delivery.IsCompleted)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            await Task.WhenAny(delivery, Task.Delay(10));
        }
        await delivery;
    }

    [Fact]
    public async Task TheBody_IsTheStoredAddressAndTimeExactly_PostedToTheConfiguredUrl()
    {
        Stored();
        var handler = Answering(HttpStatusCode.NoContent);

        await DeliverAsync(Notifier(handler));

        var (method, uri, body) = handler.Requests.Should().ContainSingle().Subject;
        method.Should().Be(HttpMethod.Post);
        uri.Should().Be(new Uri(WebhookUrl));
        using var json = JsonDocument.Parse(body);
        json.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal("subjectId", "email", "confirmedAt");
        json.RootElement.GetProperty("subjectId").GetGuid().Should().Be(_subjectId);
        json.RootElement.GetProperty("email").GetString().Should().Be(StoredAddress);
        json.RootElement.GetProperty("confirmedAt").GetString().Should().Be("2026-11-21T10:30:00.123456Z");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Unset_SendsNothing(string? url)
    {
        Stored();
        var handler = Answering(HttpStatusCode.OK);

        await DeliverAsync(Notifier(handler, url));

        handler.Requests.Should().BeEmpty();
        _subjects.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ASubjectWhoOwnsNoSite_IsNotSent()
    {
        Stored(owner: false);
        var handler = Answering(HttpStatusCode.OK);

        await DeliverAsync(Notifier(handler));

        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task AnAddressNoLongerConfirmed_IsNotSent()
    {
        Stored(email: null);
        var handler = Answering(HttpStatusCode.OK);

        await DeliverAsync(Notifier(handler));

        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task AServerError_IsTriedAgain_ThenLoggedOnceWithoutTheAddressOrTheUrl()
    {
        Stored();
        var handler = Answering(HttpStatusCode.InternalServerError);

        await DeliverAsync(Notifier(handler));

        handler.Requests.Should().HaveCount(OperatorWebhookEmailConfirmedNotifier.Retries.Length + 1);
        _logger.Entries.Should().ContainSingle();
        _logger.Entries.Should().NotContain(e => e.Message.Contains(StoredAddress) || e.Message.Contains("secret-key"));
    }

    [Fact]
    public async Task AServerErrorThenAnAnswer_IsDeliveredWithoutALog()
    {
        Stored();
        var calls = 0;
        var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage(
            ++calls == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.NoContent)));

        await DeliverAsync(Notifier(handler));

        handler.Requests.Should().HaveCount(2);
        _logger.Entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task ARefusal_IsNotTriedAgain(HttpStatusCode status)
    {
        Stored();
        var handler = Answering(status);

        await DeliverAsync(Notifier(handler));

        handler.Requests.Should().ContainSingle();
        _logger.Entries.Should().ContainSingle();
    }

    [Fact]
    public async Task AnUnreachableReceiver_IsTriedAgainAndNeverThrown()
    {
        Stored();
        var handler = new Handler(_ => throw new HttpRequestException("down"));

        var deliver = () => DeliverAsync(Notifier(handler));

        await deliver.Should().NotThrowAsync();
        handler.Requests.Should().HaveCount(OperatorWebhookEmailConfirmedNotifier.Retries.Length + 1);
        _logger.Entries.Should().ContainSingle();
    }
}
