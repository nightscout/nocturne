using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using FluentAssertions;
using Nocturne.Aspire.Host.Publishing;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Aspire.Host.Tests;

public class StackParametersTests
{
    private const string Name = "discord-bot-token";
    private const string Source = "src/Aspire/Nocturne.Aspire.Host/Program.cs";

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
        var builder = Configured(hyphens, underscores);
        var token = builder.AddStackParameter(Name, "own", secret: true);
        var container = builder.AddContainer("bot", "image").WithEnvironment("TOKEN", token);

        var environment = await ExecutionConfigurationBuilder.Create(container.Resource)
            .WithEnvironmentVariablesConfig()
            .BuildAsync(builder.ExecutionContext);

        environment.EnvironmentVariables.Should().Contain("TOKEN", expected);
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

    [Fact]
    [Trait("Category", "Guard")]
    public void Every_parameter_of_the_stack_takes_a_configured_value() =>
        File.ReadAllText(Path.Combine(RepoTree.Root, Source)).Should()
            .NotMatchRegex(@"\.AddParameter\b", "Aspire ignores the configuration for a parameter that is given a value")
            .And.Contain(".AddStackParameter(");
}
