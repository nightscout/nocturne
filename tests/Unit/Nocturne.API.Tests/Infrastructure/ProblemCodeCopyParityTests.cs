using System.Reflection;
using Nocturne.API.Controllers.V4.Platform;
using Nocturne.API.Controllers.V4.TenantAdmin;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// The sentence the web app shows for a problem code is keyed by that code, so a code the server
/// sends that its copy module does not key falls to the page's fallback.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ProblemCodeCopyParityTests
{
    private const string Lib = "src/Web/packages/app/src/lib";

    public static TheoryData<Type, string> Codes => new()
    {
        { typeof(MigrationProblemCodes), $"{Lib}/migration/migration-failure-copy.svelte.ts" },
        { typeof(CompatibilityProblemCodes), $"{Lib}/utils/compatibility-failure.svelte.ts" },
    };

    [Theory]
    [MemberData(nameof(Codes))]
    public void Every_code_the_server_sends_has_a_sentence_in_its_copy_module(Type codes, string module)
    {
        var source = File.ReadAllText(Path.Combine(RepoTree.Root, module));
        var values = codes
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral)
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToList();

        values.Should().NotBeEmpty();
        values.Should().OnlyContain(code => source.Contains($"{code}:"));
    }
}
