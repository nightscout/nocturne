using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Models.Responses;
using Nocturne.API.Services.AidConfigurations;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.AidConfigurations;

/// <summary>The answer says in which parts of the window nothing tells what ran. Times are hours from an origin.</summary>
[Trait("Category", "Unit")]
public class AidConfigurationHistoryReaderTests
{
    private static readonly DateTime Origin = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private const int Now = 500;

    private const AidConfigurationSource Status = AidConfigurationSource.DeviceStatus;
    private const AidConfigurationSource Document = AidConfigurationSource.SettingsDocument;

    private bool _clamped;

    [Fact]
    public async Task With_no_history_the_whole_window_is_unknown()
    {
        var answer = await GetAsync(0, 100);

        answer.Configurations.Should().BeEmpty();
        Unknown(answer).Should().Equal((0, 100));
    }

    [Fact]
    public async Task Statuses_that_stopped_leave_the_time_after_them_unknown()
    {
        var answer = await GetAsync(0, 500, Period(Status, 10, 40, null));

        Unknown(answer).Should().Equal((0, 10), (40, 500));
        answer.Configurations.Single().KnownUntilMills.Should().Be(Mills(40));
    }

    [Theory]
    [InlineData(476, false)]
    [InlineData(475, true)]
    public async Task A_status_counts_for_a_day(int lastSeen, bool unknown) =>
        Unknown(await GetAsync(100, 500, Period(Status, 0, lastSeen, null))).Any().Should().Be(unknown);

    [Fact]
    public async Task A_gap_before_the_next_configuration_is_unknown()
    {
        var answer = await GetAsync(0, 500, Period(Status, 0, 10, 200), Period(Status, 200, 210, 220), Period(Document, 220, 220, null));

        Unknown(answer).Should().Equal((10, 200));
        answer.Configurations.Select(c => c.KnownUntilMills).Should().Equal(Mills(10), Mills(220), Mills(500));
        answer.Configurations.Select(c => c.EndMills).Should().Equal(Mills(200), Mills(220), null);
    }

    [Fact]
    public async Task A_configuration_that_ran_on_both_sides_of_a_silence_is_one_entry()
    {
        var before = Period(Status, 0, 10, 200);

        var answer = await GetAsync(0, 500, before, Period(Status, 200, 490, null) with { Configuration = before.Configuration });

        var entry = answer.Configurations.Should().ContainSingle().Subject;
        (Hour(entry.Mills), Hour(entry.LastSeenMills), entry.EndMills, Hour(entry.KnownUntilMills)).Should().Be((0, 490, null, 500));
        Unknown(answer).Should().Equal((10, 200));
    }

    [Fact]
    public async Task A_document_holds_until_the_next_one() =>
        Unknown(await GetAsync(100, 500, Period(Document, 0, 0, null))).Should().BeEmpty();

    [Fact]
    public async Task A_window_inside_a_silence_is_unknown_and_shows_what_ran_last()
    {
        var answer = await GetAsync(300, 400, Period(Status, 0, 10, null));

        answer.Configurations.Should().ContainSingle();
        Unknown(answer).Should().Equal((300, 400));
    }

    [Fact]
    public async Task The_window_ends_now()
    {
        var answer = await GetAsync(400, 900, Period(Document, 0, 0, null));

        (Hour(answer.From), Hour(answer.To)).Should().Be((400, Now));
        Unknown(answer).Should().BeEmpty();
        Unknown(await GetAsync(600, 900)).Should().BeEmpty("the future is not a gap");
    }

    [Fact]
    public async Task A_limited_reader_is_not_told_that_hidden_history_is_unknown()
    {
        _clamped = true;

        var answer = await GetAsync(0, 500, Period(Document, 490, 490, null));

        Hour(answer.From).Should().Be(Now - 24);
        Unknown(answer).Should().Equal((Now - 24, 490));
        (await GetAsync(0, 100)).Should().BeEquivalentTo(new { Configurations = Array.Empty<object>(), Unknown = Array.Empty<object>() });
    }

    [Fact]
    public async Task With_more_changes_than_the_limit_the_answer_starts_at_the_oldest_it_holds()
    {
        var answer = await GetAsync(0, 500, limit: 2, Period(Document, 0, 0, 100), Period(Document, 100, 100, 200), Period(Document, 200, 200, null));

        answer.Configurations.Select(c => Hour(c.Mills)).Should().Equal(100, 200);
        Hour(answer.From).Should().Be(100);
        Unknown(answer).Should().BeEmpty();
    }

    private Task<AidConfigurationHistory> GetAsync(int from, int to, params AidConfigurationPeriod[] periods) =>
        GetAsync(from, to, 1000, periods);

    private Task<AidConfigurationHistory> GetAsync(int from, int to, int limit, params AidConfigurationPeriod[] periods)
    {
        var history = new Mock<IAidConfigurationRepository>();
        history.Setup(h => h.GetOverlappingAsync(It.IsAny<DateTime>(), At(Math.Min(to, Now)), limit + 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(periods);
        return new AidConfigurationHistoryReader(history.Object, new FakeTimeProvider(new DateTimeOffset(At(Now))))
            .GetAsync(At(from), At(to), limit, _clamped, CancellationToken.None);
    }

    private static AidConfigurationPeriod Period(AidConfigurationSource source, int start, int lastSeen, int? end) =>
        new(At(start), At(lastSeen), end is { } e ? At(e) : null, source, "AAPS", new AidConfiguration { Version = $"{start}" });

    private static IEnumerable<(int, int)> Unknown(AidConfigurationHistory answer) =>
        answer.Unknown.Select(u => (Hour(u.From), Hour(u.To)));

    private static DateTime At(int hour) => Origin.AddHours(hour);

    private static long Mills(int hour) => At(hour).ToMills();

    private static int Hour(long mills) => (int)((mills - Origin.ToMills()) / 3_600_000);
}
