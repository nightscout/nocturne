using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using FluentAssertions;
using Nocturne.Aspire.Host.Publishing;
using Xunit;

namespace Nocturne.Aspire.Host.Tests;

public class StackDatabaseTests
{
    private static readonly string[] Publish = ["--operation", "publish", "--publisher", "manifest"];

    /// <summary>What Aspire gives a parameter of its own under the same configuration, which both names must follow.</summary>
    private sealed class Unset : ParameterDefault
    {
        public override string GetDefaultValue() => "unset";

        public override void WriteToManifest(global::Aspire.Hosting.Publishing.ManifestPublishingContext context) =>
            throw new NotSupportedException();
    }

    private static IDistributedApplicationBuilder Configured(string name, string? hyphens, string? underscores, params string[] args)
    {
        var builder = DistributedApplication.CreateBuilder(args);
        builder.Configuration[$"Parameters:{name}"] = hyphens;
        builder.Configuration[$"Parameters:{name.Replace('-', '_')}"] = underscores;
        return builder;
    }

    private static async Task<string?> UsernameAsync(IDistributedApplicationBuilder builder) =>
        await builder.AddBootstrapUsername().Resource.GetValueAsync(CancellationToken.None);

    public static TheoryData<string?, string?, string> Forms => new()
    {
        { "hyphens", null, "hyphens" },
        { null, "underscores", "underscores" },
        { "hyphens", "underscores", "hyphens" },
        { "", "underscores", "underscores" },
        { null, null, "unset" },
    };

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task Each_name_is_read_in_the_forms_that_Aspire_accepts(string? hyphens, string? underscores, string expected)
    {
        (await Configured("probe-name", hyphens, underscores).AddParameter("probe-name", new Unset()).Resource
            .GetValueAsync(CancellationToken.None)).Should().Be(expected, "that is Aspire's own rule");

        foreach (var args in new string[][] { [], Publish })
        {
            (await UsernameAsync(Configured("postgres-username", hyphens, underscores, args)))
                .Should().Be(expected == "unset" ? "nocturne" : expected);
            Configured("postgres-database", hyphens, underscores, args).DatabaseName()
                .Should().Be(expected == "unset" ? "nocturne" : expected);
        }
    }

    [Fact]
    public async Task An_exported_name_that_is_empty_counts_as_none()
    {
        (await UsernameAsync(Configured("postgres-username", null, ""))).Should().Be("nocturne");
        Configured("postgres-database", null, "").DatabaseName().Should().Be("nocturne");
    }

    [Fact]
    public void The_user_name_is_published_with_its_default_and_is_no_secret()
    {
        var username = DistributedApplication.CreateBuilder(Publish).AddBootstrapUsername().Resource;

        username.Secret.Should().BeFalse();
        var published = username.Annotations.OfType<EnvVarMetadataAnnotation>().Single();
        (published.Label, published.Default, published.Required).Should().Be(("PostgreSQL bootstrap username", "nocturne", false));
    }
}
