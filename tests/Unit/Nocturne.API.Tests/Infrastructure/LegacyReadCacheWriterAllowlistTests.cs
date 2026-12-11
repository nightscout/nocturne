namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// The legacy read cache is cleared by <c>LegacyReadCacheSubscriber</c> off the record-changed event,
/// so a writer that announces its write reaches every subscriber and not that one alone. A writer that
/// calls <c>ILegacyReadCacheInvalidation.WrittenAsync</c> itself is a second channel: a new caller is a
/// writer to move onto the publisher.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class LegacyReadCacheWriterAllowlistTests
{
    private const string Method = "WrittenAsync";

    private static readonly string[] Allowed =
    [
        "src/API/Nocturne.API/Services/Caching/LegacyReadCacheSubscriber.cs: LegacyReadCacheSubscriber.OnChangedAsync",
    ];

    private static readonly IReadOnlyList<string> Callers = Scan();

    [Fact]
    public void OnlyTheAllowlistClearsTheLegacyReadCacheDirectly()
    {
        Callers.Except(Allowed).Should().BeEmpty(
            $"{Method} clears the legacy read cache outside the record-changed event; publish the write instead");
    }

    [Fact]
    public void EveryAllowlistEntryStillCallsIt()
    {
        Allowed.Except(Callers).Should().BeEmpty("a stale entry would silently cover a future call in that member");
    }

    private static List<string> Scan() =>
        RepoSources.Src.SelectMany(source => SourceMentions.Calling(source, [Method])).ToList();
}
