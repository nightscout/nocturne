using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using FluentAssertions;
using Nocturne.Aspire.Host.Publishing;
using Xunit;

namespace Nocturne.Aspire.Host.Tests;

public class StackParametersTests
{
    private const string Name = "discord-bot-token";

    private static IDistributedApplicationBuilder Configured(string? hyphens, string? underscores, params string[] args)
    {
        var builder = DistributedApplication.CreateBuilder(args);
        builder.Configuration[$"Parameters:{Name}"] = hyphens;
        builder.Configuration[$"Parameters:{Name.Replace('-', '_')}"] = underscores;
        return builder;
    }

    [Theory]
    [InlineData("hyphens", null, "hyphens")]
    [InlineData(null, "underscores", "underscores")]
    [InlineData("hyphens", "underscores", "hyphens")]
    [InlineData("", "underscores", "underscores")]
    [InlineData("", "", "own")]
    [InlineData(null, null, "own")]
    public async Task A_configured_value_reaches_the_resource_in_a_local_start(
        string? hyphens, string? underscores, string expected)
    {
        var token = Configured(hyphens, underscores).AddStackParameter(Name, "own", secret: true).Resource;

        (await token.GetValueAsync(CancellationToken.None)).Should().Be(expected);
    }

    [Theory]
    [InlineData("from this machine", null)]
    [InlineData(null, "from this machine")]
    public async Task A_publish_does_not_take_a_value_from_the_machine_it_runs_on(string? hyphens, string? underscores)
    {
        var builder = Configured(hyphens, underscores, "--operation", "publish", "--publisher", "manifest");

        var token = builder.AddStackParameter(Name, secret: true).Resource;

        (await token.GetValueAsync(CancellationToken.None)).Should().BeEmpty();
        (await PortainerComposePublisherExtensions.OptionalVariablesAsync(builder.Resources, CancellationToken.None))
            .Should().Equal("DISCORD_BOT_TOKEN");
    }

    [Fact]
    public void A_parameter_is_a_secret_only_when_it_says_so()
    {
        var builder = DistributedApplication.CreateBuilder();

        builder.AddStackParameter("a-secret", secret: true).Resource.Secret.Should().BeTrue();
        builder.AddStackParameter("no-secret").Resource.Secret.Should().BeFalse();
    }
}
