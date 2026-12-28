using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// <see cref="ScopeConnection.HoldConnectionAsync"/> runs a scope's contexts on one session written once, so it is
/// limited to the members listed here, each with the reason it meets the preconditions in the
/// <see cref="ScopeConnection"/> remarks. An entry names the file and the member the call sits in, so a new call in a
/// listed file is not covered by its neighbour. A new caller is added here deliberately or not at all.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class ScopeConnectionHoldAllowlistTests
{
    private static readonly AllowlistFence Holders = new(
        $"{nameof(ScopeConnection.HoldConnectionAsync)} shares one session across a scope's contexts",
        new Dictionary<string, string>
        {
            ["src/API/Nocturne.API/Services/Identity/TenantOverviewService.cs: TenantOverviewService.ReadPersonAsync"] =
                "one person's reads, for the overview build and for GetPersonAsync, each in a scope from "
                + "TenantJobScope.OpenFor; they run one at a time, write nothing and release the hold before the person "
                + "is judged",
            ["src/API/Nocturne.API/Services/Analytics/ReviewFiguresReader.cs: ReviewFiguresReader.ReadAsync"] =
                "one person's review figures, in the scope TenantOverviewService opens with TenantJobScope.OpenFor; "
                + "the reads run one at a time and write nothing",
        },
        AllowlistFence.Using(typeof(ScopeConnection), nameof(ScopeConnection.HoldConnectionAsync)));

    [Fact]
    public void OnlyTheAllowlistHoldsAScopeConnection() => Holders.ShouldAdmitOnlyTheListed();

    [Fact]
    public void EveryAllowlistEntryStillHoldsIt() => Holders.ShouldHaveNoStaleEntry();

    [Theory]
    [InlineData("class Elsewhere { async Task M(ScopeConnection c) { await using var held = await c.HoldConnectionAsync(default); } }")]
    [InlineData("using S = Nocturne.Infrastructure.Data.Services.ScopeConnection;\nclass Elsewhere { async Task M(S? c) { await using var held = await c!.HoldConnectionAsync(default); } }")]
    [InlineData("class Elsewhere { Func<CancellationToken, ValueTask<IAsyncDisposable>> M(ScopeConnection c) => c.HoldConnectionAsync; }")]
    public void AnUnlistedHolderIsReported(string source)
    {
        var elsewhere = new SourceFile("src/API/Nocturne.API/Services/Elsewhere.cs", source);

        Holders.Unlisted(elsewhere, Support).Should().Equal("src/API/Nocturne.API/Services/Elsewhere.cs: Elsewhere.M");
    }

    [Fact]
    public void AMethodOfTheSameNameOnAnotherTypeIsNotAHold()
    {
        var found = Holders.FoundIn(new SourceFile(
            "src/X.cs", "class Other { public Task HoldConnectionAsync() => Task.CompletedTask; } class C { Task M(Other o) => o.HoldConnectionAsync(); }"));

        found.Unbound.Should().BeEmpty();
        found.Members.Should().BeEmpty();
    }

    [Fact]
    public void ACallTheScanCannotBindIsReported() =>
        Holders.FoundIn(new SourceFile("src/X.cs", "class C { object M(Missing m) => m.HoldConnectionAsync(); }")).Unbound.Should().ContainSingle();

    private const string Support = "global using Nocturne.Infrastructure.Data.Services;";
}
