using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.Connectors.GoogleHealth.Services;
using Nocturne.Core.Models.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Connectors.GoogleHealth.Tests.Services;

[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public partial class GoogleHealthErrorCodeReasonTests
{
    private static readonly string[] Sources =
    [
        "GoogleHealthClient.cs",
        "GoogleHealthOAuthClient.cs",
        "GoogleHealthAuthTokenProvider.cs",
    ];

    // Snake-case literals the sources hold that are not error codes: wire field names, the
    // provider's own error terms and the stage names a sync reports with a code.
    private static readonly HashSet<string> NotCodes =
    [
        "access_token", "access_token_rejected", "access_denied", "account_identity",
        "authorization_code", "client_id", "client_secret", "code_verifier", "data_parse",
        "data_read", "expires_in", "grant_type", "invalid_client", "invalid_grant",
        "invalid_request", "invalid_scope", "redirect_uri", "redirect_uri_mismatch",
        "refresh_token", "server_error", "temporarily_unavailable", "token_cache",
        "token_refresh", "token_type",
    ];

    [Fact]
    public void Every_code_the_clients_can_emit_has_a_reason()
    {
        var emitted = Sources
            .SelectMany(file => SnakeCase().Matches(File.ReadAllText(SourcePath(file))).Select(m => m.Groups[1].Value))
            .Where(literal => !NotCodes.Contains(literal))
            .Distinct()
            .ToList();

        emitted.Should().HaveCountGreaterThan(20, "finding few codes means the scan lost the sources");
        emitted.Where(code => GoogleHealthErrorCode.ReasonOf(code) is null)
            .Should().BeEmpty("a new code needs a ConnectorSyncReason member and a web sentence");
    }

    // Raised by a request check, never stored by a health write, so they stand for no reason.
    private static readonly HashSet<string> PageOnlyCodes =
    [
        "configure_first", "platform_not_configured", "invalid_configuration", "preview_required",
        "no_types_selected", "disconnect_first", "already_running", "stored_google_configuration_unreadable",
    ];

    [Fact]
    public void Every_code_a_google_health_exception_is_built_with_has_a_reason_or_is_page_only()
    {
        var built = SourceFiles()
            .SelectMany(file => ExceptionCode().Matches(File.ReadAllText(file)).Select(m => m.Groups[1].Value))
            .Distinct()
            .ToList();

        built.Should().HaveCountGreaterThan(15, "finding few codes means the scan lost the sources");
        built.Where(code => !PageOnlyCodes.Contains(code) && GoogleHealthErrorCode.ReasonOf(code) is null)
            .Should().BeEmpty("a code a health write can store needs a ConnectorSyncReason member and a web sentence");
        PageOnlyCodes.Where(code => GoogleHealthErrorCode.ReasonOf(code) is not null)
            .Should().BeEmpty("a page-only code with a member would be two meanings for one sentence");
    }

    [Fact]
    public void Empty_segments_in_a_code_are_skipped_and_never_throw()
    {
        GoogleHealthErrorCode.ReasonOf("rate__limited").Should().Be(ConnectorSyncReason.GoogleHealthRateLimited);
        GoogleHealthErrorCode.ReasonOf("_rate_limited_").Should().Be(ConnectorSyncReason.GoogleHealthRateLimited);
        GoogleHealthErrorCode.ReasonOf("_").Should().BeNull();
    }

    [Fact]
    public void A_reason_round_trips_through_its_code()
    {
        foreach (var reason in Enum.GetValues<ConnectorSyncReason>()
                     .Where(r => r.ToString().StartsWith("GoogleHealth", StringComparison.Ordinal)))
        {
            GoogleHealthErrorCode.ReasonOf(GoogleHealthErrorCode.CodeOf(reason)).Should().Be(reason);
        }
    }

    [Fact]
    public void A_code_with_no_member_has_no_reason()
    {
        GoogleHealthErrorCode.ReasonOf("not_a_real_code").Should().BeNull();
        GoogleHealthErrorCode.ReasonOf(null).Should().BeNull();
    }

    [Fact]
    public void A_list_of_members_is_not_a_reason()
    {
        GoogleHealthErrorCode.ReasonOf("rate_limited, failed").Should().BeNull();
    }

    [Fact]
    public void The_detail_names_only_supported_data_types_after_the_code()
    {
        var supported = GoogleHealthClient.SupportedTypes[0];

        GoogleHealthErrorCode.Detail("rate_limited", [supported, supported, "not-a-type"]).Should().Be($"rate_limited:{supported}");
        GoogleHealthErrorCode.Detail("rate_limited", null).Should().Be("rate_limited");
    }

    [Fact]
    public void The_failed_types_are_kept_for_the_reason_they_were_stored_under()
    {
        var supported = GoogleHealthClient.SupportedTypes[0];
        var kept = GoogleHealthFailedTypes.Of(
            ConnectorSyncReason.GoogleHealthRateLimited, [supported, supported, "not-a-type"]);

        GoogleHealthFailedTypes.Read(kept, ConnectorSyncReason.GoogleHealthRateLimited).Should().Equal(supported);
        GoogleHealthFailedTypes.Read(kept, ConnectorSyncReason.GoogleHealthGoogleUnavailable).Should().BeEmpty();
        GoogleHealthFailedTypes.Read(kept, null).Should().BeEmpty();
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"Reason\":\"ReasonANewerBuildWrote\",\"DataTypes\":[\"steps\"]}")]
    [InlineData("{\"Reason\":\"GoogleHealthRateLimited\"}")]
    public void Stored_types_that_do_not_read_name_none(string stored) =>
        GoogleHealthFailedTypes.Read(
            System.Text.Json.Nodes.JsonNode.Parse(stored), ConnectorSyncReason.GoogleHealthRateLimited).Should().BeEmpty();

    [Fact]
    public void A_failure_that_names_no_supported_type_keeps_nothing()
    {
        GoogleHealthFailedTypes.Of(ConnectorSyncReason.GoogleHealthRateLimited, null).Should().BeNull();
        GoogleHealthFailedTypes.Of(ConnectorSyncReason.GoogleHealthRateLimited, ["not-a-type"]).Should().BeNull();
        GoogleHealthFailedTypes.Read(null, ConnectorSyncReason.GoogleHealthRateLimited).Should().BeEmpty();
    }

    private static string SourcePath(string file) =>
        Path.Combine(SourceRoot(), "Connectors", "Nocturne.Connectors.GoogleHealth", "Services", file);

    private static IEnumerable<string> SourceFiles() => RepoTree.EnumerateFiles(SourceRoot(), "*.cs");

    private static string SourceRoot() => Path.Combine(RepoTree.Root, "src");

    [GeneratedRegex("\"([a-z]+(?:_[a-z0-9]+)+)\"")]
    private static partial Regex SnakeCase();

    [GeneratedRegex("new GoogleHealthException\\(\\s*\"([a-z]+(?:_[a-z0-9]+)*)\"")]
    private static partial Regex ExceptionCode();
}
