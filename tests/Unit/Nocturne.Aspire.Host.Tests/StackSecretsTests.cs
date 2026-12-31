using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using FluentAssertions;
using Nocturne.Core.Constants;
using Xunit;

namespace Nocturne.Aspire.Host.Tests;

public class StackSecretsTests
{
    private const string Migrator = ServiceNames.Parameters.PostgresMigratorPassword;
    private const string App = ServiceNames.Parameters.PostgresAppPassword;
    private const string Web = ServiceNames.Parameters.PostgresWebPassword;

    private static ParameterResource Password(string name, string? configured, params string[] args)
    {
        var builder = DistributedApplication.CreateBuilder(args);
        builder.Configuration[$"Parameters:{name}"] = configured;
        return builder.AddRolePassword(name).Resource;
    }

    [Theory]
    [InlineData(Migrator, "dev-migrator-password-change-me")]
    [InlineData(App, "dev-app-password-change-me")]
    [InlineData(Web, "dev-web-password-change-me")]
    public async Task A_run_with_nothing_configured_opens_a_volume_made_with_the_example_settings(string name, string madeWith)
    {
        foreach (var unset in new[] { null, "" })
        {
            var password = Password(name, unset);

            (await password.GetValueAsync(CancellationToken.None)).Should().Be(madeWith);
            password.Secret.Should().BeTrue();
        }
    }

    [Theory]
    [InlineData(Migrator)]
    [InlineData(App)]
    [InlineData(Web)]
    public async Task A_run_keeps_a_configured_password(string name)
    {
        foreach (var form in new[] { name, name.Replace('-', '_') })
        {
            var builder = DistributedApplication.CreateBuilder();
            builder.Configuration[$"Parameters:{form}"] = "made-with-this";

            (await builder.AddRolePassword(name).Resource.GetValueAsync(CancellationToken.None))
                .Should().Be("made-with-this", "{0} is configured", form);
        }
    }

    [Theory]
    [InlineData(Migrator)]
    [InlineData(App)]
    [InlineData(Web)]
    public async Task A_publish_has_no_default(string name)
    {
        var password = Password(name, null, "--operation", "publish", "--publisher", "manifest");

        password.Secret.Should().BeTrue();
        password.Default.Should().BeNull();
        await FluentActions.Awaiting(() => password.GetValueAsync(CancellationToken.None).AsTask())
            .Should().ThrowAsync<MissingParameterValueException>();
    }

    /// <remarks>
    /// The assembly is the one with user secrets, those of whoever runs the tests. The value is not asked for and the
    /// dashboard is off, since a run writes the value, and the keys of a dashboard, to them.
    /// </remarks>
    [Fact]
    public void Only_a_run_keeps_a_generated_secret()
    {
        static ParameterDefault? DefaultOf(params string[] args) =>
            DistributedApplication
                .CreateBuilder(new DistributedApplicationOptions
                {
                    Args = args,
                    AssemblyName = typeof(StackSecrets).Assembly.GetName().Name,
                    DisableDashboard = true,
                })
                .AddGeneratedSecret("test-generated-secret", 32).Resource.Default;

        DefaultOf().Should().NotBeNull().And.NotBeOfType<GenerateParameterDefault>("Aspire then does not keep the value");
        DefaultOf("--operation", "publish", "--publisher", "manifest").Should().BeOfType<GenerateParameterDefault>();
    }
}
