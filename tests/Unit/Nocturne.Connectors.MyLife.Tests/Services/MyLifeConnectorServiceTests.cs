using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.MyLife.Configurations;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Connectors.MyLife.Services;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Outbound;
using Xunit;

namespace Nocturne.Connectors.MyLife.Tests.Services;

/// <summary>
/// Regression tests for <see cref="MyLifeConnectorService"/> authentication wiring. The connector
/// must establish its SOAP session by invoking the token provider during sync. A refactor previously
/// left that call out — <c>AuthenticateAsync</c> became a no-op and <c>PerformSyncInternalAsync</c>
/// only validated the session — so the session cache was never populated and every sync failed with
/// "session not established" regardless of credentials.
/// </summary>
public class MyLifeConnectorServiceTests
{
    [Fact]
    public async Task SyncDataAsync_EstablishesSession_WithValidCredentials()
    {
        var tenantId = Guid.NewGuid();
        using var http = new HttpClient(new SoapStubHandler(loginSucceeds: true));
        var (service, _, tokenProvider) = MyLifeSyncHarness.BuildService(http, tenantId);

        var config = new MyLifeConnectorConfiguration
        {
            Username = "user@example.com",
            Password = "secret",
            PatientId = "patient-1"
        };
        var request = new SyncRequest { DataTypes = [SyncDataType.Glucose] };

        var result = await service.SyncDataAsync(request, config, CancellationToken.None);

        result.Success.Should().BeTrue("a valid login must establish the session and let the sync run");
        var session = MyLifeSession.From(await tokenProvider.GetCachedSessionAsync());
        session.Should().NotBeNull("the next sync reads the same person without a new sign-in");
        session!.AuthToken.Should().Be("tok-123");
        session.ServiceUrl.Should().Be(MyLifeSyncHarness.ServiceUrl);
        session.PatientId.Should().Be("patient-1");
    }

    [Theory]
    [InlineData("patient-2")]
    [InlineData("Second@example.com")]
    public async Task SyncDataAsync_AsksForTheDataOfThePatientThatIsSet(string setting)
    {
        var handler = new SoapStubHandler(loginSucceeds: true)
        {
            Patients = """
                [{"OnlinePatientId":"patient-1","EmailNewPatient":"first@example.com"},
                 {"OnlinePatientId":"patient-2","EmailNewPatient":"second@example.com"}]
                """,
        };
        using var http = new HttpClient(handler);
        var (service, _, _) = MyLifeSyncHarness.BuildService(http, Guid.NewGuid());
        var at = new DateTime(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc);

        await service.SyncDataAsync(
            new SyncRequest { From = at, To = at.AddHours(1), DataTypes = [SyncDataType.Glucose, SyncDataType.Profiles] },
            new MyLifeConnectorConfiguration { Username = "user@example.com", Password = "secret", PatientId = setting },
            CancellationToken.None);

        handler.Asked.Should().Equal(
            ("SyncEvents", "patient-2", "tok-123"), ("SyncPumpSettings", "patient-2", "tok-123"));
    }

    [Fact]
    public async Task SyncDataAsync_WhenThePatientHasNoId_ReportsTheSignInAndAsksForNoData()
    {
        var handler = new SoapStubHandler(loginSucceeds: true) { Patients = """[{"EmailNewPatient":"user@example.com"}]""" };
        using var http = new HttpClient(handler);
        var (service, _, _) = MyLifeSyncHarness.BuildService(http, Guid.NewGuid());

        var result = await service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] },
            new MyLifeConnectorConfiguration { Username = "user@example.com", Password = "secret" },
            CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
        handler.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task SyncDataAsync_LoginRefused_ReportsTheProvidersSignInReason()
    {
        var tenantId = Guid.NewGuid();
        using var http = new HttpClient(new SoapStubHandler(loginSucceeds: false));
        var (service, _, tokenProvider) = MyLifeSyncHarness.BuildService(http, tenantId);

        var config = new MyLifeConnectorConfiguration
        {
            Username = "user@example.com",
            Password = "wrong",
            PatientId = "patient-1"
        };
        var request = new SyncRequest { DataTypes = [SyncDataType.Glucose] };

        var result = await service.SyncDataAsync(request, config, CancellationToken.None);

        result.Success.Should().BeFalse("a failed login must surface as an unhealthy sync");
        result.Reason.Should().Be(ConnectorSyncReason.SignInCredentialsRefused,
            "the tenant is told what to fix, not to read the connector logs");
        (await tokenProvider.GetCachedSessionAsync()).Should().BeNull("no session must be cached when login fails");
    }

    [Fact]
    public async Task SyncDataAsync_ATokenThatNamesNoPerson_ReportsTheMissingSession()
    {
        var tenantId = Guid.NewGuid();
        using var http = new HttpClient(new SoapStubHandler(loginSucceeds: true));
        var (service, tokenCache, _) = MyLifeSyncHarness.BuildService(http, tenantId);
        var config = new MyLifeConnectorConfiguration
        {
            Username = "user@example.com",
            Password = "secret",
            PatientId = "patient-1"
        };
        var request = new SyncRequest { DataTypes = [SyncDataType.Glucose] };
        await tokenCache.SetAsync("MyLife", tenantId, new ConnectorSession("tok-123", DateTime.MaxValue));

        var result = await service.SyncDataAsync(request, config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle()
            .Which.Should().Be("MyLife authentication failed; see connector logs for the failing step");
        result.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
    }

    private const string TwoPatients = """[{"OnlinePatientId":"patient-1"},{"OnlinePatientId":"patient-2"}]""";

    private static MyLifeConnectorConfiguration Reading(string patient) =>
        new() { Username = "user@example.com", Password = "secret", PatientId = patient };

    [Fact]
    public async Task APatientSavedDuringASignIn_IsTheOneTheNextSyncReads()
    {
        var signingIn = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var handler = new SoapStubHandler(loginSucceeds: true)
        {
            Patients = TwoPatients,
            BeforeAnswer = async action =>
            {
                if (!action.EndsWith("/SyncPatientList", StringComparison.Ordinal))
                    return;
                signingIn.TrySetResult();
                await release.Task;
            },
        };
        using var http = new HttpClient(handler);
        var tenantId = Guid.NewGuid();
        var (service, tokenCache, tokenProvider) = MyLifeSyncHarness.BuildService(http, tenantId);

        var signIn = tokenProvider.GetValidTokenAsync(Reading("patient-1"));
        await signingIn.Task;
        tokenCache.Invalidate("mylife", tenantId);
        release.SetResult();
        await signIn;
        await service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Profiles] }, Reading("patient-2"), CancellationToken.None);

        handler.Asked.Select(asked => asked.PatientId).Should().Equal("patient-2");
    }

    [Fact]
    public async Task ASaveWhileTheMonthsAreRead_LeavesThePumpSettingsToTheNextSync()
    {
        var tenantId = Guid.NewGuid();
        var handler = new SoapStubHandler(loginSucceeds: true) { Patients = TwoPatients };
        using var http = new HttpClient(handler);
        var (service, tokenCache, _) = MyLifeSyncHarness.BuildService(http, tenantId);
        handler.BeforeAnswer = action =>
        {
            if (action.EndsWith("/SyncEvents", StringComparison.Ordinal))
                tokenCache.Invalidate("mylife", tenantId);
            return Task.CompletedTask;
        };
        var at = new DateTime(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc);

        await service.SyncDataAsync(
            new SyncRequest { From = at, To = at.AddHours(1), DataTypes = [SyncDataType.Glucose, SyncDataType.Profiles] },
            Reading("patient-1"), CancellationToken.None);

        handler.Asked.Select(asked => asked.Operation).Should().Equal("SyncEvents");
    }

    [Fact]
    public async Task ASessionOfAnotherPersonStoredWhileTheMonthsAreRead_IsNotReadForThePumpSettings()
    {
        var tenantId = Guid.NewGuid();
        var handler = new SoapStubHandler(loginSucceeds: true) { Patients = TwoPatients };
        using var http = new HttpClient(handler);
        var (service, tokenCache, _) = MyLifeSyncHarness.BuildService(http, tenantId);
        handler.BeforeAnswer = async action =>
        {
            if (action.EndsWith("/SyncEvents", StringComparison.Ordinal))
                await tokenCache.SetAsync("mylife", tenantId, new ConnectorSession(
                    "tok-456", DateTime.MaxValue,
                    new MyLifeSession(MyLifeSyncHarness.ServiceUrl, "tok-456", "patient-2", null).ToMetadata()));
        };
        var at = new DateTime(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc);

        await service.SyncDataAsync(
            new SyncRequest { From = at, To = at.AddHours(1), DataTypes = [SyncDataType.Glucose, SyncDataType.Profiles] },
            Reading("patient-1"), CancellationToken.None);

        handler.Asked.Select(asked => asked.Operation).Should().Equal("SyncEvents");
    }

    [Fact]
    public async Task VerifyingOtherCredentials_LeavesThePersonThatTheNextSyncReads()
    {
        var handler = new SoapStubHandler(loginSucceeds: true) { Patients = TwoPatients };
        using var http = new HttpClient(handler);
        var (service, _, tokenProvider) = MyLifeSyncHarness.BuildService(http, Guid.NewGuid());
        var request = new SyncRequest { DataTypes = [SyncDataType.Profiles] };
        await service.SyncDataAsync(request, Reading("patient-1"), CancellationToken.None);

        (await tokenProvider.VerifyCredentialsAsync(Reading("patient-2"))).Success.Should().BeTrue();
        await service.SyncDataAsync(request, Reading("patient-1"), CancellationToken.None);

        handler.Asked.Select(asked => asked.PatientId).Should().Equal("patient-1", "patient-1");
    }

    /// <summary>
    /// MyLife auth tokens are cached for 24 hours. One the server has already rejected must be
    /// dropped, or every sync until that expiry fails. Only a 401 drops it: the SOAP endpoints
    /// return other statuses for reasons that say nothing about the token.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true, ConnectorSyncReason.AccessRefused)]
    [InlineData(HttpStatusCode.InternalServerError, false, ConnectorSyncReason.SourceUnavailable)]
    public async Task SyncDataAsync_DropsTheCachedToken_OnlyWhenMyLifeRejectsIt(
        HttpStatusCode syncStatus, bool expectTokenDropped, ConnectorSyncReason expectedReason)
    {
        var tenantId = Guid.NewGuid();
        using var http = new HttpClient(new SoapStubHandler(loginSucceeds: true, syncStatus: syncStatus));
        var (service, _, tokenProvider) = MyLifeSyncHarness.BuildService(http, tenantId);

        var config = new MyLifeConnectorConfiguration
        {
            Username = "user@example.com",
            Password = "secret",
            PatientId = "patient-1"
        };
        var request = new SyncRequest { DataTypes = [SyncDataType.Glucose] };

        var result = await service.SyncDataAsync(request, config, CancellationToken.None);

        tokenProvider.IsTokenExpired.Should().Be(expectTokenDropped);
        result.Reason.Should().Be(expectedReason);
    }

    [Fact]
    public async Task SyncDataAsync_WhenARequestIsFinallyRefused_NamesTheRefusalInsteadOfASyncError()
    {
        var tenantId = Guid.NewGuid();
        using var http = new HttpClient(new RefusesSyncEventsHandler(new SoapStubHandler(loginSucceeds: true)));
        var (service, _, _) = MyLifeSyncHarness.BuildService(http, tenantId);

        var config = new MyLifeConnectorConfiguration
        {
            Username = "user@example.com",
            Password = "secret",
            PatientId = "patient-1"
        };
        var request = new SyncRequest { DataTypes = [SyncDataType.Glucose] };

        var result = await service.SyncDataAsync(request, config, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Be(RefusesSyncEventsHandler.Reason);
        result.Message.Should().Be(RefusesSyncEventsHandler.Reason);
    }

    private sealed class RefusesSyncEventsHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public const string Reason = "Nocturne will not send requests to that address.";

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.Headers.TryGetValues("SOAPAction", out var values) && values.Any(v => v.Contains("SyncEvents"))
                ? throw new OutboundRefusedException(Reason, isFinal: true)
                : base.SendAsync(request, cancellationToken);
    }

    /// <summary>
    /// A rejected state-span publish must fail the sync. The profile-derived spans used to discard
    /// the publish result outright, so a sync that wrote nothing still reported success.
    /// </summary>
    [Fact]
    public async Task SyncDataAsync_WhenProfileStateSpanPublishIsRejected_ReportsFailure()
    {
        var tenantId = Guid.NewGuid();
        using var http = new HttpClient(new SoapStubHandler(loginSucceeds: true));

        // No basal programs, so only the state spans are mapped and the assertion cannot be
        // satisfied by the profile publish. No publisher is wired, so every publish is rejected.
        var readouts = new List<MyLifePumpSettingsReadout>
        {
            new()
            {
                Id = "readout-1",
                DeviceSerialNumber = "SN-1",
                ActiveBasalProgramName = "Day",
                UploadDateTime = 1767261600000L * 10_000
            }
        };
        var (service, _, _) = MyLifeSyncHarness.BuildService(http, tenantId,
            soapClient => new StubPumpSettingsSyncService(soapClient, readouts));

        var config = new MyLifeConnectorConfiguration
        {
            Username = "user@example.com",
            Password = "secret",
            PatientId = "patient-1"
        };
        var request = new SyncRequest { DataTypes = [SyncDataType.Profiles, SyncDataType.StateSpans] };

        var result = await service.SyncDataAsync(request, config, CancellationToken.None);

        result.Success.Should().BeFalse("state spans that never reached the tenant are not a successful sync");
        result.Errors.Should().Contain("StateSpans publish failed");
    }

    /// <summary>
    /// Returns fixed pump-settings readouts, bypassing the encrypted-archive fetch.
    /// </summary>
    private sealed class StubPumpSettingsSyncService(
        MyLifeSoapClient soapClient, IReadOnlyList<MyLifePumpSettingsReadout> readouts)
        : MyLifeSyncService(soapClient, NullLogger<MyLifeSyncService>.Instance)
    {
        public override Task<IReadOnlyList<MyLifePumpSettingsReadout>> FetchPumpSettingsAsync(
            string serviceUrl, string authToken, string patientId, CancellationToken cancellationToken)
            => Task.FromResult(readouts);
    }
}
