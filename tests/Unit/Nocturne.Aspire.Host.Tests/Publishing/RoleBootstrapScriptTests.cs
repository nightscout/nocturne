using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Aspire.Host.Tests.Publishing;

/// <summary>The scripts that create the database roles let psql read the passwords from its environment.</summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public partial class RoleBootstrapScriptTests
{
    [GeneratedRegex(@"^(?!\s*(?::|\w+_PASSWORD=|PGPASSWORD=""\$\(printf %s ""\$PGPASSWORD""\)""\s*$)).*\$\{?\w*PASSWORD", RegexOptions.Multiline)]
    private static partial Regex PasswordExpansion();

    [Theory]
    [InlineData("docs/postgres/container-init/00-init.sh")]
    [InlineData("deploy/helm/nocturne/templates/bootstrap-configmap.yaml")]
    public void NoCommandLineHoldsAPassword(string file)
    {
        var script = File.ReadAllText(Path.Combine(RepoTree.Root, file));

        PasswordExpansion().Matches(script).Select(match => match.Value.Trim()).Should().BeEmpty();
        Regex.Count(script, @"\\getenv (?:migrator|app|web)_password \w+_PASSWORD").Should().Be(3);
    }
}
