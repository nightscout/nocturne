using System.Net;
using FluentAssertions;
using Nocturne.Connectors.NocturneRemote.Configurations;
using Nocturne.Connectors.NocturneRemote.Services;
using Xunit;

namespace Nocturne.Connectors.NocturneRemote.Tests.Services;

public class NocturneRemoteFailureTextTests
{
    private const string Emoji = "\U0001F600";

    private static Task<string> Quoted(string body, string accessToken = "") =>
        NocturneRemoteConnectorService.ReadFailureBodyAsync(
            new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent(body) },
            new NocturneRemoteConnectorConfiguration { AccessToken = accessToken },
            CancellationToken.None);

    private static string Described(string message) =>
        NocturneRemoteConnectorService.DescribeFailure(new InvalidOperationException(message));

    [Fact]
    public async Task A_failure_body_over_200_characters_is_cut_before_half_a_pair_and_ends_in_dots()
    {
        (await Quoted(new string('a', 199) + Emoji + "tail")).Should().Be(new string('a', 199) + "...");
        (await Quoted(new string('a', 198) + Emoji + "tail")).Should().Be(new string('a', 198) + Emoji + "...");
    }

    [Fact]
    public async Task A_failure_body_up_to_200_characters_is_quoted_whole()
    {
        var body = new string('a', 198) + Emoji;

        (await Quoted(body)).Should().Be(body);
    }

    [Fact]
    public async Task The_token_is_removed_before_the_body_is_cut()
    {
        (await Quoted("x" + "secret" + new string('a', 250), "secret")).Should().Be("x[redacted]" + new string('a', 189) + "...");
    }

    [Fact]
    public void An_exception_message_over_200_characters_is_cut_before_half_a_pair_and_ends_in_dots()
    {
        Described(new string('a', 199) + Emoji + "tail").Should().Be(new string('a', 199) + "...");
        Described(new string('a', 198) + Emoji + "tail").Should().Be(new string('a', 198) + Emoji + "...");
    }

    [Fact]
    public void An_exception_message_up_to_200_characters_is_kept_whole_and_trimmed()
    {
        var message = new string('a', 198) + Emoji;

        Described("  " + message + "  ").Should().Be(message);
    }
}
