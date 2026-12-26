using System.Text.Json;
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
    private bool _recorded;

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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_window_with_nothing_known_says_whether_anything_ever_was(bool recorded)
    {
        _recorded = recorded;

        (await GetAsync(0, 100)).Recorded.Should().Be(recorded);
        (await GetAsync(600, 900)).Recorded.Should().Be(recorded);
        (await GetAsync(0, 500, Period(Status, 10, 40, null))).Recorded.Should().BeTrue();
    }

    [Fact]
    public async Task Each_entry_says_what_changed_from_the_one_before()
    {
        var answer = await GetAsync(0, 500,
            Ran(Document, 0, 100, new() { Version = "4.0.0", Pump = "Dash" }, """{"use_smb":"true","smbinterval":"3","autosens_max":"1.2"}"""),
            Ran(Document, 100, null, new() { Version = "4.0.1", Pump = "Dana-i" }, """{"use_smb":"true","smbinterval":"5","autosens_min":"0.7"}"""));

        answer.Configurations[0].Changes.Should().BeNull("nothing before it is in the answer");
        Changes(answer.Configurations[1].Changes!).Should().Equal(
            "Version: 4.0.0 > 4.0.1", "Pump: Dash > Dana-i", "smbinterval: 3 > 5", "autosens_max: 1.2 > -", "autosens_min: - > 0.7");
    }

    [Fact]
    public async Task An_update_from_AAPS_3_4_to_4_0_changes_only_what_a_person_changed()
    {
        var answer = await GetAsync(0, 500,
            Ran(Status, 0, 10, new() { Version = "3.4.2", ApsPlugin = "SMB", SensitivityPlugin = "2", SmoothingPlugin = "NoSmoothingPlugin", Pump = "Dash" },
                """{"treatmentssafety_maxbolus":10,"use_dynamic_sensitivity":true,"DynISFAdjust":90}"""),
            Ran(Document, 10, null, new() { Version = "4.0.1", ApsPlugin = "OpenAPSSMBPlugin", SensitivityPlugin = "SensitivityOref1Plugin", SmoothingPlugin = "NoSmoothingPlugin", Pump = "Dash" },
                """{"treatmentssafety_maxbolus":"10.0","use_dynamic_sensitivity":"true","DynISFAdjust":"80"}"""));

        Changes(answer.Configurations[1].Changes!).Should().Equal("Version: 3.4.2 > 4.0.1", "DynISFAdjust: 90 > 80");
    }

    [Fact]
    public async Task A_pump_that_is_not_ready_is_no_change()
    {
        var answer = await GetAsync(0, 500,
            Ran(Document, 0, 100, new() { Version = "4.0.1" }),
            Ran(Document, 100, 200, new() { Version = "4.0.1", Pump = "Dash" }),
            Ran(Document, 200, 201, new() { Version = "4.0.1" }),
            Ran(Document, 201, 300, new() { Version = "4.0.1", Pump = "Dash" }),
            Ran(Document, 300, 301, new() { Version = "4.0.1" }),
            Ran(Document, 301, null, new() { Version = "4.0.1", Pump = "Dana-i" }));

        answer.Configurations.Select(c => (Hour(c.Mills), c.Pump)).Should().Equal((0, "Dash"), (301, "Dana-i"));
        Changes(answer.Configurations[1].Changes!).Should().Equal("Pump: Dash > Dana-i");
    }

    [Fact]
    public async Task A_comparison_sets_the_last_configuration_known_in_each_window_side_by_side()
    {
        AidConfigurationPeriod[] first =
        [
            Ran(Document, 0, 50, new() { Version = "4.0.0" }, """{"smbinterval":"1"}"""),
            Ran(Document, 50, 150, new() { Version = "4.0.0" }, """{"smbinterval":"3"}"""),
        ];
        var second = Ran(Document, 150, null, new() { Version = "4.0.1" }, """{"smbinterval":"5"}""");

        var answer = await CompareAsync((0, 100), first, (200, 300), [second]);

        Changes(answer.Differences!).Should().Equal("Version: 4.0.0 > 4.0.1", "smbinterval: 3 > 5");
        (answer.A.Configurations.Count, answer.B.Configurations.Count).Should().Be((2, 1));
        (await CompareAsync((160, 180), [second], (200, 300), [second])).Differences.Should().BeEmpty();
    }

    [Fact]
    public async Task A_window_with_nothing_known_has_no_differences()
    {
        var known = Ran(Document, 150, null, new() { Version = "4.0.1" });
        var stopped = Period(Status, 0, 10, null);

        (await CompareAsync((0, 100), [], (200, 300), [known])).Differences.Should().BeNull();
        (await CompareAsync((200, 300), [known], (400, 450), [stopped])).Differences.Should().BeNull("it ran only before the window");
    }

    private Task<AidConfigurationComparison> CompareAsync(
        (int From, int To) a, AidConfigurationPeriod[] inA, (int From, int To) b, AidConfigurationPeriod[] inB)
    {
        var history = new Mock<IAidConfigurationRepository>();
        history.Setup(h => h.GetOverlappingAsync(At(a.From), At(a.To), 1001, It.IsAny<CancellationToken>())).ReturnsAsync(inA);
        history.Setup(h => h.GetOverlappingAsync(At(b.From), At(b.To), 1001, It.IsAny<CancellationToken>())).ReturnsAsync(inB);
        return Reader(history).CompareAsync((At(a.From), At(a.To)), (At(b.From), At(b.To)), 1000, _clamped, CancellationToken.None);
    }

    private static AidConfigurationPeriod Ran(
        AidConfigurationSource source, int start, int? end, AidConfiguration configuration, string settings = "{}") =>
        new(At(start), At(start), end is { } e ? At(e) : null, source, "AAPS",
            configuration with { Settings = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(settings)! });

    private static IEnumerable<string> Changes(IEnumerable<AidConfigurationChange> changes) =>
        changes.Select(c => $"{c.Setting ?? c.Part.ToString()}: {c.Before?.ToString() ?? "-"} > {c.After?.ToString() ?? "-"}");

    private Task<AidConfigurationHistory> GetAsync(int from, int to, params AidConfigurationPeriod[] periods) =>
        GetAsync(from, to, 1000, periods);

    private Task<AidConfigurationHistory> GetAsync(int from, int to, int limit, params AidConfigurationPeriod[] periods)
    {
        var history = new Mock<IAidConfigurationRepository>();
        history.Setup(h => h.GetOverlappingAsync(It.IsAny<DateTime>(), At(Math.Min(to, Now)), limit + 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(periods);
        history.Setup(h => h.AnyAsync(It.IsAny<CancellationToken>())).ReturnsAsync(_recorded);
        return Reader(history).GetAsync(At(from), At(to), limit, _clamped, CancellationToken.None);
    }

    private static AidConfigurationHistoryReader Reader(Mock<IAidConfigurationRepository> history) =>
        new(history.Object, new FakeTimeProvider(new DateTimeOffset(At(Now))));

    private static AidConfigurationPeriod Period(AidConfigurationSource source, int start, int lastSeen, int? end) =>
        new(At(start), At(lastSeen), end is { } e ? At(e) : null, source, "AAPS", new AidConfiguration { Version = $"{start}" });

    private static IEnumerable<(int, int)> Unknown(AidConfigurationHistory answer) =>
        answer.Unknown.Select(u => (Hour(u.From), Hour(u.To)));

    private static DateTime At(int hour) => Origin.AddHours(hour);

    private static long Mills(int hour) => At(hour).ToMills();

    private static int Hour(long mills) => (int)((mills - Origin.ToMills()) / 3_600_000);
}
