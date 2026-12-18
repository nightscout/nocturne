using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A subsystem that reads its clock through an injected <see cref="TimeProvider"/> never reads a
/// static clock and never reaches for <c>TimeProvider.System</c>.
/// The API project is too large for a project-wide ban, so each migrated subsystem's folder is listed
/// in <see cref="Folders"/>.
/// A read is any identifier the model binds to <c>DateTime</c> or <c>DateTimeOffset</c>'s <c>UtcNow</c>, <c>Now</c> or
/// <c>Today</c>, or to <c>TimeProvider.System</c>, however the type is spelt; the scan fails on one it cannot bind.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ClockReadGuardTests
{
    private static readonly string[] Folders =
    [
        "src/API/Nocturne.API/Services/Seeding",
        "src/API/Nocturne.API/Services/AppBuilds",
        "src/API/Nocturne.API/Services/Demo",
        "src/API/Nocturne.API/Services/Sleep",
        "src/API/Nocturne.API/Services/Treatments",
        "src/API/Nocturne.API/Services/Glucose",
        "src/API/Nocturne.API/Services/Profiles",
        "src/API/Nocturne.API/Services/Timezones",
        "src/API/Nocturne.API/Services/Devices",
        "src/API/Nocturne.API/Services/Monitoring",
        "src/API/Nocturne.API/Services/BackgroundServices",
        "src/API/Nocturne.API/Services/Migration",
        "src/API/Nocturne.API/Services/Alerts",
        "src/API/Nocturne.API/Services/Health",
        "src/API/Nocturne.API/Services/Notifications",
        "src/API/Nocturne.API/Services/SetupHub",
        "src/API/Nocturne.API/Services/Compatibility",
        "src/API/Nocturne.API/Services/Platform",
        "src/API/Nocturne.API/Services/Connectors",
        "src/API/Nocturne.API/Services/Identity",
        "src/API/Nocturne.API/Services/Analytics",
        "src/API/Nocturne.API/Services/Legacy",
        "src/API/Nocturne.API/Services/Chat",
        "src/API/Nocturne.API/Services/V4",
        "src/API/Nocturne.API/Services/ClientDevices",
        "src/API/Nocturne.API/Services/CoachMarks",
        "src/API/Nocturne.API/Services/Docs",
        "src/API/Nocturne.API/Services/DevOnly",
        "src/API/Nocturne.API/Services/Jobs",
        "src/API/Nocturne.API/Services/Telemetry",
    ];

    /// <summary>Migrated files whose folder is not yet migrated as a whole.</summary>
    private static readonly string[] Files =
    [
        "src/API/Nocturne.API/Services/Auth/JwtService.cs",
        "src/API/Nocturne.API/Services/Auth/SubjectService.cs",
    ];

    /// <summary>
    /// Files that read <see cref="DateTime.UtcNow"/> inside an EF query on purpose: Npgsql translates it
    /// to the database's <c>now()</c>, so replicas whose clocks disagree still agree on what is recent.
    /// Each is held to that, and to its count: a read outside a query lambda, or one more inside, fails.
    /// </summary>
    private static readonly Dictionary<string, int> DatabaseClockFiles = new()
    {
        ["src/API/Nocturne.API/Services/Platform/InstanceKey/InstanceKeyCheck.cs"] = 3,
    };

    private static readonly HashSet<string> StaticClockMembers = ["UtcNow", "Now", "Today"];

    private sealed record Scan(IReadOnlyList<string> Reads, IReadOnlyList<string> Unbound);

    private sealed record Read(string Text, bool InLambda, bool IsSystemProvider);

    [Fact]
    public void A_migrated_folder_reads_no_static_clock()
    {
        var reads = new List<string>();
        var unbound = new List<string>();

        foreach (var folder in Folders)
        {
            Directory.Exists(Path.Combine(RepoTree.Root, folder)).Should().BeTrue($"{folder} is listed in {nameof(Folders)}");

            foreach (var file in RepoSources.Under(folder))
            {
                var relative = file.Path;
                var inQueryOnly = DatabaseClockFiles.TryGetValue(relative, out var permitted);
                var found = ReadsIn(RepoCompilation.Api, file.Tree);
                var violations = Violations(found, inQueryOnly);
                unbound.AddRange(found.Unbound);
                reads.AddRange(violations.Reads.Select(v => $"{relative}:{v}"));
                var allViolations = Violations(found, false).Reads.Count;
                if (inQueryOnly && allViolations - violations.Reads.Count != permitted)
                    reads.Add($"{relative}: holds {allViolations - violations.Reads.Count} query-lambda clock reads, not {permitted}");
            }
        }

        unbound.Should().BeEmpty("a clock name the scan cannot bind proves nothing about what it reads");
        reads.Should().BeEmpty("these read a static clock or the system clock; inject TimeProvider instead");
    }

    [Fact]
    public void A_migrated_file_reads_no_static_clock()
    {
        var reads = new List<string>();
        var unbound = new List<string>();

        foreach (var file in Files)
        {
            var source = RepoSources.Src.SingleOrDefault(s => s.Path == file);
            source.Should().NotBeNull($"{file} is listed in {nameof(Files)}");
            var found = ReadsIn(RepoCompilation.Api, source!.Tree);
            unbound.AddRange(found.Unbound);
            reads.AddRange(Violations(found, false).Reads.Select(v => $"{file}:{v}"));
        }

        unbound.Should().BeEmpty("a clock name the scan cannot bind proves nothing about what it reads");
        reads.Should().BeEmpty("these read a static clock or the system clock; inject TimeProvider instead");
    }

    [Theory]
    [InlineData("class C { void M() { var t = DateTime.UtcNow; } }", 1)]
    [InlineData("class C { void M() { var t = System.DateTime.Now; } }", 1)]
    [InlineData("class C { void M() { var t = global::System.DateTime.Now; } }", 1)]
    [InlineData("class C { void M() { var t = DateTimeOffset.UtcNow; } }", 1)]
    [InlineData("class C { void M() { var t = DateTimeOffset.Now; } }", 1)]
    [InlineData("class C { void M() { var t = DateTime.Today; } }", 1)]
    [InlineData("using static System.DateTime;\nclass C { void M() { var t = UtcNow; } }", 1)]
    [InlineData("using static System.DateTimeOffset;\nclass C { void M() { var t = Now; } }", 1)]
    [InlineData("using Clock = System.DateTime;\nclass C { void M() { var t = Clock.Now; } }", 1)]
    [InlineData("using Clock = System.DateTimeOffset;\nclass C { void M() { var t = Clock.UtcNow; } }", 1)]
    [InlineData("class C { void M() { var t = TimeProvider.System.GetUtcNow(); } }", 1)]
    [InlineData("class C { void M() { var t = System.TimeProvider.System; } }", 1)]
    [InlineData("using Provider = System.TimeProvider;\nclass C { void M() { var t = Provider.System; } }", 1)]
    [InlineData("class C { void M(DateTime when) { var t = when == DateTime.Now; } }", 1)]
    [InlineData("class C { void M(TimeProvider time) { var t = time.GetUtcNow(); } }", 0)]
    [InlineData("class C { void M() { var t = DateTime.MinValue; } }", 0)]
    [InlineData("class C { void M(Other other) { var t = other.UtcNow; } }\nclass Other { public int UtcNow; }", 0)]
    [InlineData("using Clock = System.TimeSpan;\nclass C { void M() { var t = Clock.Zero; } }", 0)]
    [InlineData("class C { void M() { var t = 1; // DateTime.UtcNow\n } }", 0)]
    public void The_guard_recognises_a_static_clock_read(string source, int expected)
    {
        var scan = Violations(ReadsIn(source), false);

        scan.Unbound.Should().BeEmpty();
        scan.Reads.Should().HaveCount(expected);
    }

    [Fact]
    public void The_guard_reports_a_clock_name_it_cannot_bind() =>
        ReadsIn("class C { void M() { var t = Missing.UtcNow; } }").Unbound.Should().NotBeEmpty();

    [Theory]
    [InlineData("class C { void M() { q.Where(c => c.At > DateTime.UtcNow); } }", true, 0)]
    [InlineData("class C { void M() { q.Update(s => s.Set(c => c.At, _ => DateTime.UtcNow)); } }", true, 0)]
    [InlineData("class C { void M() { var t = DateTime.UtcNow; } }", true, 1)]
    [InlineData("class C { void M() { q.Where(c => c.At > DateTime.UtcNow); } }", false, 1)]
    [InlineData("class C { void M() { q.Select(c => TimeProvider.System.GetUtcNow()); } }", true, 1)]
    public void A_database_clock_file_may_read_the_clock_only_inside_a_query_lambda(
        string source, bool databaseClockFile, int expected)
    {
        Violations(ReadsIn(source), databaseClockFile).Reads.Should().HaveCount(expected);
    }

    private static Scan Violations((IReadOnlyList<Read> Reads, IReadOnlyList<string> Unbound) found, bool allowInsideLambda) =>
        new(
            [.. found.Reads.Where(read => !(allowInsideLambda && read.InLambda && !read.IsSystemProvider)).Select(read => read.Text)],
            found.Unbound);

    private static (IReadOnlyList<Read> Reads, IReadOnlyList<string> Unbound) ReadsIn(string source)
    {
        var compilation = RepoCompilation.OfSnippet(source);
        return ReadsIn(compilation, RepoCompilation.SnippetTree(compilation));
    }

    private static (IReadOnlyList<Read> Reads, IReadOnlyList<string> Unbound) ReadsIn(CSharpCompilation compilation, SyntaxTree tree)
    {
        var model = compilation.GetSemanticModel(tree);
        var reads = new List<Read>();
        var unbound = new List<string>();

        foreach (var name in tree.GetRoot().DescendantNodes().OfType<IdentifierNameSyntax>()
            .Where(name => name.Identifier.ValueText == "System" || StaticClockMembers.Contains(name.Identifier.ValueText)))
        {
            var where = $"{tree.GetLineSpan(name.Span).StartLinePosition.Line + 1}: {name.Parent}";
            if (model.Bound(name) is not { } symbol)
            {
                unbound.Add(where);
                continue;
            }

            var isClock = symbol is IPropertySymbol && StaticClockMembers.Contains(symbol.Name)
                && (symbol.IsMember("System.DateTime", symbol.Name) || symbol.IsMember("System.DateTimeOffset", symbol.Name));
            var isSystemProvider = symbol is IPropertySymbol && symbol.IsMember("System.TimeProvider", "System");
            if (isClock || isSystemProvider)
                reads.Add(new Read(where, name.Ancestors().OfType<LambdaExpressionSyntax>().Any(), isSystemProvider));
        }

        return (reads, unbound);
    }
}
