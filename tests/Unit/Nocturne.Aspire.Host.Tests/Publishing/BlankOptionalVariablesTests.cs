using Aspire.Hosting.ApplicationModel;
using FluentAssertions;
using Nocturne.Aspire.Host.Publishing;
using Xunit;
using static Nocturne.Aspire.Host.Tests.Publishing.ComposeYaml;

namespace Nocturne.Aspire.Host.Tests.Publishing;

public class BlankOptionalVariablesTests
{
    private const string Compose = """
        services:
          nocturne-web:
            image: web
            environment:
              DISCORD_BOT_TOKEN: "${DISCORD_BOT_TOKEN}"
              DISCORD_PUBLIC_KEY: "${DISCORD_PUBLIC_KEY:?set it}"
              BASE_DOMAIN: "${BASE_DOMAIN}"
              PAGE_COUNTS_ENABLED: "${PAGE_COUNTS_ENABLED}"
              ESCAPED: "$${DISCORD_BOT_TOKEN}"
              TWICE: "${DISCORD_BOT_TOKEN}-${DISCORD_BOT_TOKEN}"
        """;

    private static readonly HashSet<string> Optional = ["DISCORD_BOT_TOKEN", "DISCORD_PUBLIC_KEY"];

    private static string? Env(string compose, string key) => EnvValue(compose, "nocturne-web", key);

    [Fact]
    public void AnOptionalVariableIsReadAsBlankWhenUnset()
    {
        var result = PortainerComposePublisherExtensions.BlankOptionalVariables(Compose, Optional);

        Env(result, "DISCORD_BOT_TOKEN").Should().Be("${DISCORD_BOT_TOKEN:-}");
        Env(result, "TWICE").Should().Be("${DISCORD_BOT_TOKEN:-}-${DISCORD_BOT_TOKEN:-}");
    }

    [Fact]
    public void ARequiredVariableAndAVariableWithItsOwnFormAreUnchanged()
    {
        var result = PortainerComposePublisherExtensions.BlankOptionalVariables(Compose, Optional);

        Env(result, "BASE_DOMAIN").Should().Be("${BASE_DOMAIN}");
        Env(result, "PAGE_COUNTS_ENABLED").Should().Be("${PAGE_COUNTS_ENABLED}");
        Env(result, "DISCORD_PUBLIC_KEY").Should().Be("${DISCORD_PUBLIC_KEY:?set it}");
        Env(result, "ESCAPED").Should().Be("$${DISCORD_BOT_TOKEN}");
    }

    [Fact]
    public void ApplyingItTwiceChangesNothingMore()
    {
        var once = PortainerComposePublisherExtensions.BlankOptionalVariables(Compose, Optional);

        PortainerComposePublisherExtensions.BlankOptionalVariables(once, Optional).Should().Be(once);
    }

    [Fact]
    public void WithNoOptionalVariablesNothingChanges()
    {
        PortainerComposePublisherExtensions.BlankOptionalVariables(Compose, new HashSet<string>())
            .Should().Be(Compose);
    }

    [Fact]
    public async Task OnlyABlankParameterWithNoPublishMetadataIsOptional()
    {
        var blank = new ParameterResource("discord-bot-token", _ => "", secret: true);
        var withDefault = new ParameterResource("page-size", _ => "50");
        var withMetadata = new ParameterResource("base-domain", _ => "");
        withMetadata.Annotations.Add(new EnvVarMetadataAnnotation { Label = "Base domain" });
        var needsAValue = new ParameterResource(
            "instance-key", _ => throw new InvalidOperationException("no value"), secret: true);
        needsAValue.Annotations.Add(new EnvVarMetadataAnnotation { Label = "Instance key" });

        var optional = await PortainerComposePublisherExtensions.OptionalVariablesAsync(
            [blank, withDefault, withMetadata, needsAValue], CancellationToken.None);

        optional.Should().BeEquivalentTo(["DISCORD_BOT_TOKEN"]);
    }
}
