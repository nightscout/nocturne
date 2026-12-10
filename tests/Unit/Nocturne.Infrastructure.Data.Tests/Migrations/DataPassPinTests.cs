using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Configuration;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// The work <c>migrate</c> does besides the migrations (the share policies and the storage parameters
/// derived from code, and the passes that rewrite rows) has no declaration of its own, and
/// <c>migration-plan</c> sees only migrations. A change to it ships with a migration, declared like any
/// other, so the plan shows it to the operator, and so a version that does not know that migration
/// leaves the new work alone (<c>DatabaseStartup</c>). These pins hold what the work is; changing it
/// fails here until a migration newer than the last pin is named with the new values.
/// </summary>
/// <remarks>
/// A pass is pinned by its source, comments and whitespace aside, and by the condition schema version,
/// which stands for the native engine's rewrite. The membership reasons reconciler is not pinned: it
/// aligns rows with their reasons by the rules every version shares, and changes no format.
/// </remarks>
[Trait("Category", "Unit")]
public class DataPassPinTests
{
    /// <summary>
    /// Each change to the pinned work, oldest first: the migration that ships with it, and the pins
    /// after it. The first entry is where pinning began, and its migration predates the rule.
    /// </summary>
    private static readonly (string Migration, string Pins)[] History =
    [
        ("20261210105018_AddUISettingsSensorDetectionStepPending", """
            condition schema: 2
            alert condition rewrite: 625a77c530ff7fe8
            credentials at rest: bcd0c429d681623f
            share policies: c411fee70c24faf5
            storage parameters: 7df19af30bcf6e19
            """),
    ];

    private static readonly IReadOnlyDictionary<string, TypeInfo> Migrations = ReadMigrations();

    [Fact]
    public void ThePinnedWorkIsWhatTheLastPinSays()
    {
        var current = Current();

        current.Should().Be(History[^1].Pins.ReplaceLineEndings("\n"),
            "the work migrate does besides the migrations changed. Add a migration (`dotnet ef migrations add`, "
            + "empty when the model did not change), declare it [NotOverlapSafe(\"…\")], or [OverlapSafe(\"why "
            + "an older version is unaffected\")], and append its id with these pins to History; see "
            + $"docs/postgres/overlap-safe-migrations.md. The pins now:\n{current}");
    }

    [Fact]
    public void EachPinNamesANewerMigrationThatSaysWhatTheChangeDoes()
    {
        History.Select(h => h.Migration).Should().BeInAscendingOrder(StringComparer.Ordinal)
            .And.OnlyHaveUniqueItems("each change ships with a migration of its own");

        foreach (var (migration, _) in History)
            Migrations.Keys.Should().Contain(migration);

        foreach (var (migration, _) in History.Skip(1))
        {
            var type = Migrations[migration];
            var reason = type.GetCustomAttribute<NotOverlapSafeAttribute>()?.Reason
                ?? type.GetCustomAttribute<OverlapSafeAttribute>()?.Reason;
            reason.Should().NotBeNullOrWhiteSpace(
                $"{migration} ships a change to the work migrate does besides the migrations, so its declaration says what that change does to an older version");
        }
    }

    private static string Current()
    {
        using var context = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseNpgsql("Host=localhost")
            .Options);
        var tables = ShareRlsPolicy.TenantScopedTableNames(context.Model);

        return string.Join("\n",
        [
            $"condition schema: {ConditionSchema.Version}",
            $"alert condition rewrite: {SourceHash("src/API/Nocturne.API/Services/Alerts/ConditionSchemaMigration.cs")}",
            $"credentials at rest: {SourceHash(
                "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/CredentialAtRestInitializationExtensions.cs",
                "src/API/Nocturne.API/Services/Auth/CredentialAtRestStartupTask.cs")}",
            $"share policies: {Hash(string.Join("\n", tables.Select(DatabaseInitializationExtensions.SharePolicySqlFor)))}",
            $"storage parameters: {Hash(string.Join("\n", TenantTableStorageParameters.All.Select(p => $"{p.Name}={p.Ceiling}")))}",
        ]);
    }

    private static readonly Regex Comment = new(@"//[^\n]*|/\*[\s\S]*?\*/", RegexOptions.Compiled);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    /// <summary>The files' code, with comments and whitespace left out so that rewording a comment needs no migration.</summary>
    private static string SourceHash(params string[] paths) =>
        Hash(string.Concat(paths.Select(path =>
            Whitespace.Replace(Comment.Replace(File.ReadAllText(Path.Combine(RepoTree.Root, path)), string.Empty), string.Empty))));

    private static string Hash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];

    private static IReadOnlyDictionary<string, TypeInfo> ReadMigrations()
    {
        using var context = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseNpgsql(npgsql => npgsql.UseNocturneMigrations())
            .Options);
        return context.GetService<IMigrationsAssembly>().Migrations;
    }
}
