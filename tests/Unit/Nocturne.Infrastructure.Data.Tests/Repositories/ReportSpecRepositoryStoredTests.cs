namespace Nocturne.Infrastructure.Data.Tests.Repositories;

[Trait("Category", "Unit")]
public class ReportSpecRepositoryStoredTests
{
    private static readonly DateTime Utc = new DateTime(2026, 7, 3, 4, 5, 6, DateTimeKind.Utc).AddTicks(1_234_567);

    public static TheoryData<DateTime> TheSameInstant =>
    [
        Utc,
        Utc.ToLocalTime(),
        DateTime.SpecifyKind(Utc, DateTimeKind.Unspecified),
    ];

    [Theory]
    [MemberData(nameof(TheSameInstant))]
    public void An_instant_of_any_kind_is_kept_as_utc_to_the_microsecond(DateTime at)
    {
        var stored = ReportSpecRepository.Stored(at);

        (stored.Kind, stored.Ticks).Should().Be((DateTimeKind.Utc, Utc.Ticks - 7));
    }
}
