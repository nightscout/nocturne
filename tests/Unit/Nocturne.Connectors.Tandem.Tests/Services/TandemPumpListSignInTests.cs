using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Tandem.Configurations;
using Nocturne.Connectors.Tandem.Services;
using Nocturne.Core.Models.Connectors;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.Services;

public class TandemPumpListSignInTests
{
    private readonly Tokens _tokens = new();
    private readonly Source _source = new();

    private TandemConnectorService Service => new(
        new HttpClient(_source),
        new ConnectorServerResolver<TandemConnectorConfiguration>(null, null, null),
        NullLogger<TandemConnectorService>.Instance,
        Mock.Of<IRetryDelayStrategy>(),
        _tokens,
        TimeProvider.System);

    private static TandemConnectorConfiguration Config => new() { Email = "email@example.com", Password = "password", Region = "US" };

    private Task<SyncResult> SyncAsync() => Service.SyncDataAsync(
        new SyncRequest
        {
            From = new DateTime(2026, 5, 14, 0, 0, 0, DateTimeKind.Utc),
            To = new DateTime(2026, 5, 15, 0, 0, 0, DateTimeKind.Utc),
        },
        Config, CancellationToken.None);

    [Fact]
    public async Task A_401_on_the_list_of_pumps_signs_in_again_once_and_the_run_goes_on_with_the_new_session()
    {
        _source.Refuses = token => token == "token-1" ? HttpStatusCode.Unauthorized : null;

        (await SyncAsync()).Success.Should().BeTrue();

        _tokens.SignIns.Should().Be(2);
        _source.PumperReads.Should().Equal("token-1", "token-2");
        _source.PumpLogReads.Should().NotBeEmpty().And.OnlyContain(token => token == "token-2");
    }

    [Fact]
    public async Task A_history_read_signs_in_again_too()
    {
        _source.Refuses = token => token == "token-1" ? HttpStatusCode.Unauthorized : null;

        var history = await Service.ReadPumpHistoryAsync(
            Config, [(new DateOnly(2026, 5, 14), new DateOnly(2026, 5, 15))], null, CancellationToken.None);

        history.Should().NotBeNull();
        _tokens.SignIns.Should().Be(2);
    }

    [Fact]
    public async Task A_401_on_the_new_session_as_well_fails_the_run_as_access_refused_and_signs_in_no_more()
    {
        _source.Refuses = _ => HttpStatusCode.Unauthorized;

        var result = await SyncAsync();

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.AccessRefused);
        _tokens.SignIns.Should().Be(2);
        _source.PumperReads.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_403_on_the_list_of_pumps_fails_the_run_and_does_not_sign_in_again()
    {
        _source.Refuses = _ => HttpStatusCode.Forbidden;

        var result = await SyncAsync();

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.AccessRefused);
        _tokens.SignIns.Should().Be(1);
    }

    [Fact]
    public async Task A_second_sign_in_that_is_refused_fails_the_run_with_its_reason_and_reads_no_pump_log()
    {
        _source.Refuses = _ => HttpStatusCode.Unauthorized;
        _tokens.RefusedFrom = 2;

        var result = await SyncAsync();

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInCredentialsRefused);
        _tokens.SignIns.Should().Be(2);
        _source.PumpLogReads.Should().BeEmpty();
    }

    [Fact]
    public async Task A_list_of_pumps_that_is_down_fails_the_run_at_once_and_does_not_sign_in_again()
    {
        _source.Refuses = _ => HttpStatusCode.ServiceUnavailable;

        var result = await SyncAsync();

        result.Reason.Should().Be(ConnectorSyncReason.SourceUnavailable);
        _source.PumperReads.Should().ContainSingle();
        _tokens.SignIns.Should().Be(1);
    }

    [Fact]
    public async Task An_answer_with_no_list_of_pumps_fails_the_run_as_unreadable()
    {
        _source.PumperBody = "null";

        var result = await SyncAsync();

        (result.Success, result.Reason).Should().Be((false, ConnectorSyncReason.AnswerUnreadable));
    }

    private sealed class Source : HttpMessageHandler
    {
        public Func<string, HttpStatusCode?> Refuses { get; set; } = _ => null;
        public string PumperBody { get; set; } =
            TandemPumpLogJson.Pumper("assignment", "2026-05-15T10:00:00", "2026-05-14T00:00:00", "2026-05-15T10:00:00");
        public List<string> PumperReads { get; } = [];
        public List<string> PumpLogReads { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var token = request.Headers.Authorization!.Parameter!;
            var pumper = request.RequestUri!.AbsolutePath.Contains("/bff/pumper/", StringComparison.Ordinal);
            (pumper ? PumperReads : PumpLogReads).Add(token);
            if (pumper && Refuses(token) is { } status)
                return Task.FromResult(new HttpResponseMessage(status));

            var body = pumper
                ? PumperBody
                : TandemPumpLogJson.PumpLogs([], []);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class Tokens() : TandemAuthTokenProvider(
        new HttpClient(),
        new ConnectorTokenCache(TimeProvider.System),
        new ConnectorServerResolver<TandemConnectorConfiguration>(null, null, null),
        ResolvedTenant.Accessor(),
        NullLogger<TandemAuthTokenProvider>.Instance,
        Mock.Of<IRetryDelayStrategy>(), timeProvider: TimeProvider.System)
    {
        public int SignIns { get; private set; }

        /// <summary>The first sign-in the source refuses.</summary>
        public int RefusedFrom { get; set; } = int.MaxValue;

        protected override Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)>
            AcquireTokenAsync(TandemConnectorConfiguration config, CancellationToken cancellationToken)
        {
            SignIns++;
            if (SignIns >= RefusedFrom)
            {
                RecordSignInRefused(ConnectorSyncReason.SignInCredentialsRefused);
                return Task.FromResult<(string?, DateTime, IReadOnlyDictionary<string, string>?)>((null, DateTime.MinValue, null));
            }

            return Task.FromResult<(string?, DateTime, IReadOnlyDictionary<string, string>?)>((
                $"token-{SignIns}", DateTime.UtcNow.AddHours(1), new Dictionary<string, string> { [PumperIdKey] = "pumper-1" }));
        }
    }
}
