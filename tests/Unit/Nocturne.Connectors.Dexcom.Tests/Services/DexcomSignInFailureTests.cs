using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Dexcom.Configurations;
using Nocturne.Connectors.Dexcom.Services;
using Nocturne.Core.Models.Connectors;
using Xunit;
using Nocturne.Tests.Shared.Connectors;

namespace Nocturne.Connectors.Dexcom.Tests.Services;

/// <summary>
///     What a Dexcom sync that could not sign in tells the tenant. The token provider is the only
///     place that saw why, so its classification has to reach the result: a source that never
///     answered has no credential to fix.
/// </summary>
public class DexcomSignInFailureTests
{
    [Fact]
    public async Task Sync_WhenDexcomCannotBeReached_DoesNotBlameTheCredentials()
    {
        var result = await SyncAgainst(_ => throw new HttpRequestException("No such host is known"));

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
    }

    /// <summary>A 5xx that carries no refusal code is Dexcom being unwell, not a refused password.</summary>
    [Fact]
    public async Task Sync_WhenDexcomAnswersAServerErrorWithNoCode_DoesNotBlameTheCredentials()
    {
        var result = await SyncAgainst(_ => Answer(HttpStatusCode.InternalServerError, """{"Message":"Something went wrong"}"""));

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
    }

    [Fact]
    public async Task Sync_WhenDexcomRefusesTheSignIn_SendsTheTenantToTheirCredentials()
    {
        // Dexcom Share answers a wrong password with 500 and the refusal in the body's Code.
        var requests = 0;
        var result = await SyncAgainst(_ =>
        {
            requests++;
            return Answer(HttpStatusCode.InternalServerError, """{"Code":"AccountPasswordInvalid","Message":"Invalid password"}""");
        });

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInCredentialsRefused);
        requests.Should().Be(1, "repeating a refused password is what earns a lockout");
    }

    [Fact]
    public async Task Sync_WhenDexcomHasLockedTheAccount_SaysTheAccountIsLocked()
    {
        var requests = 0;
        var result = await SyncAgainst(_ =>
        {
            requests++;
            return Answer(HttpStatusCode.InternalServerError, """{"Code":"SSO_AuthenticateMaxAttemptsExceeded"}""");
        });

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInAccountLocked);
        requests.Should().Be(1);
    }

    [Fact]
    public async Task Sync_WhenDexcomRefusesTheSignIn_SendsTheTenantToTheirCredentialsWithAStatus()
    {
        var result = await SyncAgainst(_ => Answer(HttpStatusCode.Unauthorized, "{}"));

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInCredentialsRefused);
    }

    /// <summary>The zero GUID is no id, in either step of the sign-in, so it is neither held nor asked for again.</summary>
    [Theory]
    [InlineData("AuthenticatePublisherAccount", 1)]
    [InlineData("LoginPublisherAccountById", 2)]
    public async Task Sync_WhenDexcomIssuesTheZeroId_FailsTheSignIn(string step, int expectedRequests)
    {
        var requests = 0;
        var result = await SyncAgainst(request =>
        {
            requests++;
            var id = request.RequestUri!.AbsolutePath.Contains(step, StringComparison.Ordinal)
                ? Guid.Empty
                : Guid.Parse("6f0c9d55-0000-0000-0000-000000000001");
            return Answer(HttpStatusCode.OK, $"\"{id}\"");
        });

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.SignInUnavailable);
        requests.Should().Be(expectedRequests);
    }

    private static async Task<SyncResult> SyncAgainst(Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        using var authClient = new HttpClient(new FakeHttpHandler(answer));
        using var serviceClient = new HttpClient(new FakeHttpHandler(answer));
        var resolver = new ConnectorServerResolver<DexcomConnectorConfiguration>(
            new Dictionary<string, string> { ["US"] = DexcomConstants.Servers.Us },
            config => ((DexcomConnectorConfiguration)config).Server,
            null);

        using var provider = new DexcomAuthTokenProvider(
            authClient,
            new ConnectorTokenCache(TimeProvider.System),
            resolver,
            ResolvedTenant.Accessor(),
            NullLogger<DexcomAuthTokenProvider>.Instance,
            Mock.Of<IRetryDelayStrategy>(), timeProvider: TimeProvider.System);
        var service = new DexcomConnectorService(
            serviceClient,
            resolver,
            NullLogger<DexcomConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            provider, timeProvider: TimeProvider.System);

        return await service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] },
            new DexcomConnectorConfiguration { Username = "someone@example.com", Password = "hunter2", Server = "US" },
            CancellationToken.None);
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body) };

}
