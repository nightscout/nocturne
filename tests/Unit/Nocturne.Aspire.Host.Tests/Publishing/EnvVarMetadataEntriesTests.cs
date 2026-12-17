using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using FluentAssertions;
using Nocturne.Aspire.Host.Publishing;
using Xunit;

namespace Nocturne.Aspire.Host.Tests.Publishing;

public class EnvVarMetadataEntriesTests
{
    private static DistributedApplication Build()
    {
        var builder = DistributedApplication.CreateBuilder();
        builder.AddParameter("instance-key", secret: true).WithPublishMetadata("Instance key", required: true);
        builder.AddParameter("watchtower-api-token", secret: true).WithPublishMetadata("Watchtower token");
        builder.AddParameter("base-domain", "").WithPublishMetadata("Base domain", required: true);
        builder.AddParameter("trusted-proxies", "127.0.0.1/32")
            .WithPublishMetadata("Trusted proxies", defaultValue: "127.0.0.1/32");
        builder.AddParameter("discord-bot-token", "", secret: true);
        builder.AddContainer("watchtower", "watchtower").WithPublishImageMetadata("Watchtower image", "wt:latest", "Watchtower port");
        return builder.Build();
    }

    private static DistributedApplicationModel ModelOf(DistributedApplication app)
        => app.Services.GetService(typeof(DistributedApplicationModel)) as DistributedApplicationModel
            ?? throw new InvalidOperationException("no model");

    private static async Task<(IReadOnlyList<EnvVarMetadataEntry> Entries, IReadOnlyList<string> Secrets)> ReadAsync()
    {
        using var app = Build();
        var model = ModelOf(app);

        return (
            await PortainerComposePublisherExtensions.EnvVarMetadataEntriesAsync(model.Resources, CancellationToken.None),
            InstallScripts.GeneratedSecrets(model));
    }

    [Fact]
    public async Task TheHomeAssistantAppTakesItsDefaultsFromTheEntriesWithADefault()
    {
        using var app = Build();

        (await HomeAssistantApp.DefaultsAsync(ModelOf(app).Resources, CancellationToken.None)).Should().BeEquivalentTo(
            new Dictionary<string, string> { ["TRUSTED_PROXIES"] = "127.0.0.1/32", ["WATCHTOWER_IMAGE"] = "wt:latest" });
    }

    [Fact]
    public async Task TheRequiredGroupIsExactlyTheParametersMarkedRequired()
    {
        var (entries, _) = await ReadAsync();

        entries.Where(e => e.Group == EnvVarGroup.Required).Select(e => e.Name)
            .Should().BeEquivalentTo("INSTANCE_KEY", "BASE_DOMAIN");
    }

    [Fact]
    public async Task ASecretWithoutRequiredIsConfigurationAndStillFlaggedSecret()
    {
        var (entries, _) = await ReadAsync();

        var token = entries.Single(e => e.Name == "WATCHTOWER_API_TOKEN");
        token.Group.Should().Be(EnvVarGroup.Configuration);
        token.Secret.Should().BeTrue();
    }

    [Fact]
    public async Task AParameterWithNoMetadataAndABlankValueIsOptional()
    {
        var (entries, _) = await ReadAsync();

        entries.Single(e => e.Name == "DISCORD_BOT_TOKEN").Group.Should().Be(EnvVarGroup.Optional);
        entries.Single(e => e.Name == "TRUSTED_PROXIES").Group.Should().Be(EnvVarGroup.Configuration);
    }

    [Fact]
    public async Task OnlyTheGeneratedSecretsAreFlaggedSecret()
    {
        var (entries, secrets) = await ReadAsync();

        entries.Where(e => e.Secret == true).Select(e => e.Name)
            .Should().BeEquivalentTo(secrets);
        secrets.Should().Equal("INSTANCE_KEY", "WATCHTOWER_API_TOKEN");
    }

    [Fact]
    public async Task AContainerGivesConfigurationImageAndPortVariables()
    {
        var (entries, _) = await ReadAsync();

        entries.Where(e => e.Name.StartsWith("WATCHTOWER_") && e.Name != "WATCHTOWER_API_TOKEN")
            .Select(e => (e.Name, e.Group, e.Default))
            .Should().BeEquivalentTo(
            [
                ("WATCHTOWER_IMAGE", EnvVarGroup.Configuration, (string?)"wt:latest"),
                ("WATCHTOWER_PORT", EnvVarGroup.Configuration, (string?)null),
            ]);
    }
}
