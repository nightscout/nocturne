using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Aspire.Host.Tests.Publishing;

/// <summary>
/// <c>packageManager</c> in <c>src/Web/package.json</c> declares the pnpm version. The workflows read
/// it through <c>pnpm/action-setup</c>; the files that cannot read it carry the same version, and
/// each one that differs is named here.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public partial class PnpmVersionPinTests
{
    private const string Declaration = "src/Web/package.json";

    public static TheoryData<string, string> LiteralFiles => new()
    {
        { "Dockerfile.web", @"npm\s+install\s+-g\s+pnpm@(?<version>\S+)" },
        { "e2e/package.json", @"""packageManager""\s*:\s*""pnpm@(?<version>[^""]+)""" },
    };

    [GeneratedRegex(@"""packageManager""\s*:\s*""pnpm@(?<version>[^""]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex PackageManager();

    [GeneratedRegex(@"^\s*(-\s+)?uses:\s*pnpm/action-setup@", RegexOptions.CultureInvariant)]
    private static partial Regex ActionSetupUse();

    [GeneratedRegex(@"^\s*(-\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex EndsStepBody();

    [GeneratedRegex(@"^\s*version\s*:", RegexOptions.CultureInvariant)]
    private static partial Regex VersionInput();

    private static string Read(string file) => File.ReadAllText(Path.Combine(RepoTree.Root, file));

    private static string DeclaredVersion()
    {
        var match = PackageManager().Match(Read(Declaration));
        match.Success.Should().BeTrue($"{Declaration} declares the pnpm version in packageManager");
        return match.Groups["version"].Value;
    }

    internal static IEnumerable<(int Line, string Version)> Literals(string text, string pattern)
    {
        var regex = new Regex(pattern, RegexOptions.CultureInvariant);
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        for (var index = 0; index < lines.Length; index++)
            foreach (Match match in regex.Matches(lines[index]))
                yield return (index + 1, match.Groups["version"].Value);
    }

    /// <summary>
    /// Every uncommented <c>pnpm/action-setup</c> use: its 1-based line and the lines of its step
    /// body, up to the next step or a blank line, comments left out.
    /// </summary>
    internal static List<(int Line, List<(int Line, string Text)> Inputs)> ActionSetups(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var setups = new List<(int, List<(int, string)>)>();
        for (var index = 0; index < lines.Length; index++)
        {
            if (!ActionSetupUse().IsMatch(lines[index]) || lines[index].TrimStart().StartsWith('#'))
                continue;
            var inputs = new List<(int, string)>();
            for (var next = index + 1; next < lines.Length && !EndsStepBody().IsMatch(lines[next]); next++)
                if (!lines[next].TrimStart().StartsWith('#'))
                    inputs.Add((next + 1, lines[next]));
            setups.Add((index + 1, inputs));
        }
        return setups;
    }

    private static IEnumerable<string> WorkflowFiles()
        => RepoTree.EnumerateFiles(Path.Combine(RepoTree.Root, ".github"), "*.yml")
            .Select(file => Path.GetRelativePath(RepoTree.Root, file).Replace('\\', '/'))
            .Order(StringComparer.Ordinal);

    [Theory]
    [MemberData(nameof(LiteralFiles))]
    public void TheFileInstallsTheDeclaredPnpm(string file, string pattern)
    {
        var declared = DeclaredVersion();
        var literals = Literals(Read(file), pattern).ToList();

        literals.Should().NotBeEmpty($"{file} installs pnpm; drop it from this list if it no longer does");
        literals.Where(literal => literal.Version != declared).Select(literal => $"{file}:{literal.Line} has {literal.Version}")
            .Should().BeEmpty($"packageManager in {Declaration} declares pnpm {declared}");
    }

    private const string PnpmRelease = @"pnpm@(?<version>\d+\.\d+\.\d+)";

    private static readonly string[] TextExtensions = [".yml", ".yaml", ".json", ".cs", ".sh", ".md", ".js", ".mjs", ".cjs", ".ts", ".svelte", ".props", ".targets", ".csproj"];

    private static readonly string[] SkippedDirectories = [".git", "target", "build", ".svelte-kit", "dist"];

    /// <summary>
    /// A file that names a pnpm release and is not one of <see cref="LiteralFiles"/> or the declaration,
    /// with why it may.
    /// </summary>
    private static readonly (string Path, string Reason)[] Exempt =
    [
        ("src/Web/vendor/water-ui/", "a git subtree, which keeps the version its own repository declares"),
        ("deploy/home-assistant/", "generated from Dockerfile.web by the publish step, which the compose-bundle-drift job checks"),
        ("tests/Unit/Nocturne.Aspire.Host.Tests/Publishing/HomeAssistantAppTests.cs", "fixtures for the reader of the Dockerfile.web line"),
        ("tests/Unit/Nocturne.Aspire.Host.Tests/Publishing/PnpmVersionPinTests.cs", "fixtures for the literals this guard reads"),
    ];

    private static bool IsText(string relative)
    {
        var directories = relative.Split('/')[..^1];
        var text = TextExtensions.Contains(Path.GetExtension(relative), StringComparer.OrdinalIgnoreCase)
            || Path.GetFileName(relative).StartsWith("Dockerfile", StringComparison.Ordinal);
        return text && !directories.Any(directory => SkippedDirectories.Contains(directory));
    }

    [Fact]
    public void NoOtherFileNamesAPnpmRelease()
    {
        var listed = LiteralFiles.Select(row => (string)row[0]).Append(Declaration).ToHashSet(StringComparer.Ordinal);
        var strays = RepoTree.EnumerateFiles(RepoTree.Root)
            .Select(file => Path.GetRelativePath(RepoTree.Root, file).Replace('\\', '/'))
            .Where(IsText)
            .Where(relative => !listed.Contains(relative))
            .Where(relative => !Exempt.Any(exempt => relative.StartsWith(exempt.Path, StringComparison.Ordinal)))
            .SelectMany(relative => Literals(Read(relative), PnpmRelease)
                .Select(literal => $"{relative}:{literal.Line}"))
            .ToList();

        strays.Should().BeEmpty(
            $"packageManager in {Declaration} declares the pnpm version; a file that has to name a release goes in {nameof(LiteralFiles)} so the guard pins it");
    }

    [Fact]
    public void EveryPnpmSetupReadsTheDeclaration()
    {
        var setups = WorkflowFiles()
            .SelectMany(file => ActionSetups(Read(file)).Select(setup => (file, setup.Line, setup.Inputs)))
            .ToList();

        setups.Should().NotBeEmpty();
        var offenders = setups.SelectMany(setup =>
        {
            var found = setup.Inputs.Where(input => VersionInput().IsMatch(input.Text))
                .Select(input => $"{setup.file}:{input.Line} sets a version")
                .ToList();
            if (!setup.Inputs.Any(input => input.Text.Trim() == $"package_json_file: {Declaration}"))
                found.Add($"{setup.file}:{setup.Line} does not pass package_json_file: {Declaration}");
            return found;
        });
        offenders.Should().BeEmpty($"pnpm/action-setup reads the version from packageManager in {Declaration}");
    }

    private const string Composite = ".github/actions/setup-pnpm/action.yml";

    [Fact]
    public void OnlyTheCompositeActionUsesPnpmActionSetup()
    {
        var uses = WorkflowFiles()
            .SelectMany(file => ActionSetups(Read(file)).Select(setup => $"{file}:{setup.Line}"))
            .Where(use => !use.StartsWith(Composite + ":", StringComparison.Ordinal))
            .ToList();

        uses.Should().BeEmpty($"the pnpm action and its pin live in {Composite}; a job calls that");
    }

    [Theory]
    [InlineData("RUN npm install -g pnpm@11.5.0", 1, "11.5.0")]
    [InlineData("FROM x\nRUN npm  install -g pnpm@11.6.0 && true", 2, "11.6.0")]
    public void ALiteralIsReadWithItsLine(string text, int line, string version)
        => Literals(text, LiteralFiles.Select(row => (string)row[1]).First())
            .Should().ContainSingle().Which.Should().Be((line, version));

    [Fact]
    public void AStepBodyEndsAtTheNextStep()
    {
        const string workflow = """
            steps:
              - uses: pnpm/action-setup@v5
                with:
                  # a comment
                  version: 11.5.0
              - uses: actions/setup-node@v5
                with:
                  version: 24
              # - uses: pnpm/action-setup@v5
              #   with:
              #     version: 1
              - name: Setup
                uses: pnpm/action-setup@v5
                with:
                  package_json_file: src/Web/package.json
            """;

        var setups = ActionSetups(workflow);

        setups.Select(setup => setup.Line).Should().Equal(2, 13);
        setups[0].Inputs.Select(input => input.Line).Should().Equal(3, 5);
        setups[1].Inputs.Select(input => input.Line).Should().Equal(14, 15);
    }
}
