using Xunit;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// Pins where the API protects the Data Protection key ring at startup.
/// </summary>
/// <remarks>
/// Given a key it cannot decrypt, Data Protection makes a new key and carries on, which leaves every
/// stored payload unreadable while the server looks healthy. The pass that refuses to start in that
/// case has to come before anything protects or unprotects a payload, and after the migrations that
/// create the table it reads.
/// </remarks>
public class KeyRingStartupOrderTests
{
    private static readonly string[] FirstConsumers =
    [
        "ValidateDatabaseConfigurationAsync(",
        "OidcProviderService.SyncConfigProvidersAsync(",
        "CredentialAtRestStartupTask.RunAsync(",
        "app.RunAsync(",
    ];

    [Fact]
    public void TheKeyRingIsProtectedAfterTheMigrationsAndBeforeAnythingUsesDataProtection()
    {
        var program = ProgramSource();

        var protect = IndexOf(program, "KeyRingProtection.RunAsync(");
        var migrate = IndexOf(program, "DatabaseInitializationExtensions.RunMigrationsAsync(");

        protect.Should().BeGreaterThan(migrate, "the key ring table exists only once the migrations ran");
        foreach (var consumer in FirstConsumers)
        {
            protect.Should().BeLessThan(
                IndexOf(program, consumer),
                "{0} can protect or unprotect a payload, and Data Protection makes a new key ring on a key it cannot read",
                consumer);
        }
    }

    [Fact]
    public void TheKeyRingPassIsCalledOnce() =>
        System.Text.RegularExpressions.Regex.Matches(ProgramSource(), @"KeyRingProtection\.RunAsync\(")
            .Should().HaveCount(1);

    private static int IndexOf(string text, string call)
    {
        var index = text.IndexOf(call, StringComparison.Ordinal);
        index.Should().BeGreaterThanOrEqualTo(0, "{0} is in Program.cs", call);
        return index;
    }

    private static string ProgramSource() =>
        RepoSources.Under("src/API/Nocturne.API").Single(file => file.Path == "src/API/Nocturne.API/Program.cs").Text;
}
