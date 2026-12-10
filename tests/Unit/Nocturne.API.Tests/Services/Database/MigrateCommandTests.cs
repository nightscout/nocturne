using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Database;

namespace Nocturne.API.Tests.Services.Database;

/// <summary>
/// The <c>migrate</c> verb's own checks, which run before it touches a database. The step it runs is
/// covered by the migration integration tests and, as a command on the image, by the e2e upgrade.
/// </summary>
[Trait("Category", "Unit")]
public class MigrateCommandTests
{
    private const string App = "Host=localhost;Database=nocturne;Username=nocturne_app;Password=a";
    private const string Migrator = "Host=localhost;Database=nocturne;Username=nocturne_migrator;Password=m";

    private static readonly IServiceProvider Services =
        new ServiceCollection().AddLogging().BuildServiceProvider();

    [Fact]
    public void Only_the_verb_as_the_first_argument_invokes_the_command()
    {
        MigrateCommand.IsInvoked(["migrate"]).Should().BeTrue();
        MigrateCommand.IsInvoked([]).Should().BeFalse();
        MigrateCommand.IsInvoked(["--urls", "migrate"]).Should().BeFalse();
        MigrateCommand.IsInvoked(["Migrate"]).Should().BeFalse();
    }

    [Fact]
    public async Task Refuses_an_argument_it_does_not_take()
    {
        var code = await MigrateCommand.RunAsync(Services, App, Migrator, ["migrate", "--force"], CancellationToken.None);

        code.Should().Be(MigrateCommand.Failed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Fails_without_the_migrator_connection_string(string? migrator)
    {
        var code = await MigrateCommand.RunAsync(Services, App, migrator, ["migrate"], CancellationToken.None);

        code.Should().Be(MigrateCommand.Failed);
    }

    [Fact]
    public async Task Fails_when_the_migrator_and_the_app_are_one_role()
    {
        var code = await MigrateCommand.RunAsync(Services, App, App, ["migrate"], CancellationToken.None);

        code.Should().Be(MigrateCommand.Failed);
    }
}
