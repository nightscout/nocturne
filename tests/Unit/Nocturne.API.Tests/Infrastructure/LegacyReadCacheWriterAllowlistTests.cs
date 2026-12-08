namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// The legacy read cache is cleared by <c>LegacyReadCacheSubscriber</c> off the record-changed event,
/// so a writer that announces its write reaches every subscriber and not that one alone. A writer that
/// calls <c>ILegacyReadCacheInvalidation.WrittenAsync</c> itself is a second channel, and is listed
/// here with the reason it still is. A new caller is a writer to move onto the publisher.
/// </summary>
[Trait("Category", "Unit")]
public class LegacyReadCacheWriterAllowlistTests
{
    private const string Method = "WrittenAsync";

    private static readonly string[] Allowed =
    [
        "src/API/Nocturne.API/Services/Caching/LegacyReadCacheSubscriber.cs: LegacyReadCacheSubscriber.OnChangedAsync",
        // The deleted profile types move the insulin, carb, time zone and target facts, so announcing the
        // delete would evaluate the alert rules that read them, which it does not do today.
        "src/API/Nocturne.API/Services/Profiles/ProfileDeletionService.cs: ProfileDeletionService.DeleteByProfileNameAsync",
        // A temp basal moves the insulin, pump and prediction facts, so announcing the re-origin would
        // evaluate the alert rules that read them, which it does not do today.
        "src/API/Nocturne.API/Services/BackgroundServices/TempBasalOriginCorroborationJob.cs: TempBasalOriginCorroborationJob.RunAsync",
        // A bolus and a profile activation move the insulin, pump, prediction, time zone and target facts,
        // so announcing the repair would evaluate the alert rules that read them, which it does not do today.
        "src/API/Nocturne.API/Services/BackgroundServices/AapsIcfgInsulinRepairJob.cs: AapsIcfgInsulinRepairJob.ReportAsync",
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
