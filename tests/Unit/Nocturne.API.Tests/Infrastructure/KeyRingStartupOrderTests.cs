using Microsoft.CodeAnalysis.CSharp.Syntax;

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
    private const string KeyRingPass = "KeyRingProtection.RunAsync";

    private static readonly string[] FirstConsumers =
    [
        "ValidateDatabaseConfigurationAsync",
        "OidcProviderService.SyncConfigProvidersAsync",
        "CredentialAtRestStartupTask.RunAsync",
        "app.RunAsync",
    ];

    [Fact]
    public void TheKeyRingIsProtectedAfterTheMigrationsAndBeforeAnythingUsesDataProtection()
    {
        var protect = FirstCall(KeyRingPass);
        var migrate = FirstCall("DatabaseInitializationExtensions.RunMigrationsAsync");

        protect.Should().BeGreaterThan(migrate, "the key ring table exists only once the migrations ran");
        foreach (var consumer in FirstConsumers)
        {
            protect.Should().BeLessThan(
                FirstCall(consumer),
                "{0} can protect or unprotect a payload, and Data Protection makes a new key ring on a key it cannot read",
                consumer);
        }
    }

    [Fact]
    public void TheKeyRingPassIsCalledOnce() =>
        CallsTo(KeyRingPass).Should().HaveCount(1);

    private static int FirstCall(string callee)
    {
        var calls = CallsTo(callee);
        calls.Should().NotBeEmpty("{0} is called in Program.cs", callee);
        return calls.Min();
    }

    private static List<int> CallsTo(string callee) =>
        [.. RepoSources.Under("src/API/Nocturne.API")
            .Single(file => file.Path == "src/API/Nocturne.API/Program.cs")
            .Tree.GetRoot()
            .DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Where(call => call.Expression.ToString() is var name && (name == callee || name.EndsWith("." + callee, StringComparison.Ordinal)))
            .Select(call => call.SpanStart)];
}
