using FluentAssertions;
using Nocturne.Core.Models.Connectors;
using Xunit;

namespace Nocturne.Core.Models.Tests.Connectors;

[Trait("Category", "Unit")]
public class ConnectorErrorCategoryTests
{
    [Fact]
    public void AHealthyConnectorWithNoMessageHasNone() =>
        ConnectorErrorCategory.Classify(isHealthy: true, null, null).Should().Be(ConnectorErrorCategory.None);

    [Fact]
    public void AHealthyConnectorWithOnlyWhitespaceForAMessageHasNone() =>
        ConnectorErrorCategory.Classify(isHealthy: true, null, "  ").Should().Be(ConnectorErrorCategory.None);

    [Fact]
    public void AnUnhealthyConnectorWithNoMessageIsUnknown() =>
        ConnectorErrorCategory.Classify(isHealthy: false, null, "  ").Should().Be(ConnectorErrorCategory.Unknown);

    [Theory]
    [InlineData("HttpRequestException: Response status code does not indicate success: 429 (Too Many Requests).", "rate_limited")]
    [InlineData("Glooko is throttling requests", "rate_limited")]
    [InlineData("Rate limit reached, retry later", "rate_limited")]
    [InlineData("Data fetch failed: Response status code does not indicate success: 401 (Unauthorized).", "auth")]
    [InlineData("HTTP 403 from the vendor", "auth")]
    [InlineData("Dexcom did not accept this sign-in. Check the username and password in the connector settings and save them again.", "auth")]
    [InlineData("MyLife authentication failed; see connector logs for the failing step", "auth")]
    [InlineData("Re-authentication failed after Glooko rejected the session", "auth")]
    [InlineData("invalid_grant: refresh token expired", "auth")]
    [InlineData("Sign-in failed: SignInCredentialsRefused", "auth")]
    [InlineData("Sign-in failed: SignInSecretRefused", "auth")]
    [InlineData("Sign-in failed: SignInAccountLocked", "auth")]
    [InlineData("Sign-in failed: SignInReconnectRequired", "auth")]
    [InlineData("Sign-in failed: SignInAccountActionRequired", "auth")]
    [InlineData("Sign-in failed: SignInWrongServer", "auth")]
    [InlineData("HttpRequestException: Response status code does not indicate success: 503 (Service Unavailable).", "upstream")]
    [InlineData("Response status code does not indicate success: 504 (Gateway Timeout).", "upstream")]
    [InlineData("Could not sign in to Dexcom. This is usually temporary; the next sync will try again.", "upstream")]
    [InlineData("Sign-in failed: SignInUnavailable", "upstream")]
    [InlineData("No data returned from any CareLink endpoint", "upstream")]
    [InlineData("CareLink sent its newer data format (patientData), which this version cannot read", "upstream")]
    [InlineData("JsonException: '<' is an invalid start of a value.", "upstream")]
    [InlineData("The Nightscout URL must be an http or https address.", "config")]
    [InlineData("UriFormatException: Invalid URI: The hostname could not be parsed.", "config")]
    [InlineData("Connector is not configured", "config")]
    [InlineData("Sign-in failed: RequestRefused", "config")]
    [InlineData("the saved account ID cannot be sent in a header", "config")]
    [InlineData("MyFitnessPal gave an account ID that cannot be sent in a header", "unknown")]
    [InlineData("HttpRequestException: No such host is known. (share2.dexcom.com:443)", "network")]
    [InlineData("SocketException: Connection refused", "network")]
    [InlineData("The dexcom sync exceeded 00:05:00.", "network")]
    [InlineData("Failed to sync Glucose: The SSL connection could not be established, see inner exception.", "network")]
    [InlineData("Sync failed", "unknown")]
    [InlineData("Chunk 3/500 failed (2026-11-01 to 2026-11-02)", "unknown")]
    public void MapsAMessageToItsCategory(string message, string expected) =>
        ConnectorErrorCategory.Classify(isHealthy: false, null, message).Should().Be(expected);

    [Fact]
    public void AMessageLeftOnAHealthyConnectorIsStillClassified() =>
        ConnectorErrorCategory.Classify(isHealthy: true, null, "SocketException: Connection reset by peer")
            .Should().Be(ConnectorErrorCategory.Network);

    [Fact]
    public void EveryReasonMapsToACategoryOnPurpose()
    {
        foreach (var reason in Enum.GetValues<ConnectorSyncReason>())
        {
            var act = () => ConnectorErrorCategory.OfReason(reason);
            act.Should().NotThrow($"{reason} needs a category in ConnectorErrorCategory.OfReason");
        }
    }

    [Theory]
    [InlineData(ConnectorSyncReason.Failed, "unknown")]
    [InlineData(ConnectorSyncReason.SignInFailed, "auth")]
    [InlineData(ConnectorSyncReason.GoogleHealthReconnectRequired, "auth")]
    [InlineData(ConnectorSyncReason.GoogleHealthRateLimited, "rate_limited")]
    [InlineData(ConnectorSyncReason.TimedOut, "network")]
    [InlineData(ConnectorSyncReason.NotSetUp, "config")]
    [InlineData(ConnectorSyncReason.FetchFailed, "upstream")]
    [InlineData(ConnectorSyncReason.ReimportCutShort, "upstream")]
    [InlineData(ConnectorSyncReason.Stalled, "config")]
    public void AStoredReasonDecidesTheCategory(ConnectorSyncReason reason, string expected) =>
        ConnectorErrorCategory.Classify(isHealthy: false, reason, null).Should().Be(expected);

    [Theory]
    [InlineData(ConnectorSyncReason.FetchFailed, "HttpRequestException: Response status code does not indicate success: 401 (Unauthorized).", "auth")]
    [InlineData(ConnectorSyncReason.Failed, "HTTP 429 Too Many Requests", "rate_limited")]
    [InlineData(ConnectorSyncReason.Failed, "SocketException: Connection refused", "network")]
    [InlineData(ConnectorSyncReason.Failed, "Chunk 3/500 failed", "unknown")]
    public void AReasonThatNamesNoCauseReadsTheMessage(ConnectorSyncReason reason, string message, string expected) =>
        ConnectorErrorCategory.Classify(isHealthy: false, reason, message).Should().Be(expected);

    [Theory]
    [InlineData(ConnectorSyncReason.TimedOut, "HTTP 401 (Unauthorized)", "network")]
    [InlineData(ConnectorSyncReason.SignInFailed, "SocketException: Connection refused", "auth")]
    [InlineData(ConnectorSyncReason.NotSetUp, "HTTP 429 Too Many Requests", "config")]
    public void ASpecificReasonIgnoresContradictingText(ConnectorSyncReason reason, string message, string expected) =>
        ConnectorErrorCategory.Classify(isHealthy: false, reason, message).Should().Be(expected);

    [Theory]
    [InlineData(ConnectorSyncReason.Failed, null, "unknown")]
    [InlineData(ConnectorSyncReason.Failed, "  ", "unknown")]
    [InlineData(ConnectorSyncReason.FetchFailed, null, "upstream")]
    [InlineData(ConnectorSyncReason.FetchFailed, "  ", "upstream")]
    [InlineData(ConnectorSyncReason.FetchFailed, "The vendor sent a page this build cannot read.", "upstream")]
    [InlineData(ConnectorSyncReason.Failed, "The vendor sent a page this build cannot read.", "unknown")]
    public void AReasonThatNamesNoCauseWithNoTextOrUnmatchedTextGivesItsOwnCategory(
        ConnectorSyncReason reason, string? message, string expected) =>
        ConnectorErrorCategory.Classify(isHealthy: false, reason, message).Should().Be(expected);

    [Fact]
    public void AStoredReasonIsClassifiedOnAHealthyConnector() =>
        ConnectorErrorCategory.Classify(isHealthy: true, ConnectorSyncReason.SignInFailed, null)
            .Should().Be(ConnectorErrorCategory.Auth);

    [Fact]
    public void AnUndefinedReasonIsRefused()
    {
        var act = () => ConnectorErrorCategory.OfReason((ConnectorSyncReason)9999);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }
}
