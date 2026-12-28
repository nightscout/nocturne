using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Core.Constants;
using Xunit;

namespace Nocturne.Widget.Contracts.Tests;

[Trait("Category", "Unit")]
public class PinnedWidgetsTests
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly List<HostWidgetInfo> _host = [];
    private Func<IReadOnlyList<HostWidgetInfo>?>? _readHost;
    private int _reads;

    private static HostWidget Widget(string id, bool isActive = true, string size = "small") =>
        new(id, "NocturneGlucose", size, isActive);

    private void Pin(string id, bool isActive = true, int drawnMinutesAgo = 0, string? customState = null) =>
        _host.Add(new HostWidgetInfo(Widget(id, isActive), _clock.GetUtcNow().AddMinutes(-drawnMinutesAgo), customState));

    /// <summary>The list of a provider process that has just started.</summary>
    private PinnedWidgets Started() =>
        new(() =>
            {
                Interlocked.Increment(ref _reads);
                return _readHost is { } read ? read() : [.. _host];
            },
            _clock);

    private static async Task<IEnumerable<string>> ShowingDataAsync(PinnedWidgets widgets) =>
        (await widgets.ShowingDataAsync()).Select(w => w.Id);

    [Fact]
    public async Task After_a_restart_the_widgets_on_screen_are_those_the_host_says()
    {
        Pin("shown", customState: "kept");
        Pin("hidden", isActive: false);
        var widgets = Started();

        _reads.Should().Be(0, "the activation must not wait for the host");
        (await ShowingDataAsync(widgets)).Should().Equal("shown");
        (await widgets.FindAsync("hidden"))!.IsActive.Should().BeFalse();
        (await widgets.FindAsync("shown"))!.CustomState.Should().Be("kept");
        _reads.Should().Be(1);
    }

    [Fact]
    public async Task Activate_adds_a_widget_that_this_process_did_not_create()
    {
        Pin("a", isActive: false, drawnMinutesAgo: 1, customState: "kept");
        var widgets = Started();

        widgets.Activated(Widget("a", isActive: false, size: "large"));

        var widget = (await widgets.FindAsync("a"))!;
        (widget.IsActive, widget.Size, widget.CustomState).Should().Be((true, "large", "kept"));
        widgets.ShowsOldCard(widget).Should().BeFalse("the host says when its card was sent");
    }

    [Fact]
    public async Task A_call_about_a_widget_adds_it_also_when_the_host_cannot_list_it()
    {
        _readHost = () => null;
        var widgets = Started();

        widgets.Seen(Widget("shown"));
        widgets.Seen(Widget("hidden", isActive: false));

        (await ShowingDataAsync(widgets)).Should().Equal("shown");
        (await widgets.FindAsync("hidden")).Should().NotBeNull();
    }

    [Fact]
    public async Task A_resize_changes_the_size_and_nothing_else()
    {
        var widgets = Started();
        widgets.Created(Widget("a"));
        await widgets.ChangeAsync("a", w => w.Setup = WidgetSetup.Settings);

        widgets.Seen(Widget("a", isActive: false, size: "medium"));

        var widget = (await widgets.FindAsync("a"))!;
        (widget.Size, widget.IsActive, widget.Setup).Should().Be(("medium", true, WidgetSetup.Settings));
    }

    [Fact]
    public async Task Removing_a_widget_after_a_restart_does_not_leave_the_list_empty_while_others_are_pinned()
    {
        Pin("a");
        Pin("b", isActive: false);
        var widgets = Started();

        (await widgets.RemoveAsync("a")).Should().BeFalse();
        (await widgets.FindAsync("a")).Should().BeNull("the host still listed it when it was removed");
        (await widgets.RemoveAsync("b")).Should().BeTrue();
    }

    [Fact]
    public async Task Removing_a_widget_ends_nothing_while_the_host_cannot_say_what_is_pinned()
    {
        Pin("a");
        Pin("b");
        _readHost = () => null;
        var widgets = Started();
        (await widgets.RemoveAsync("a")).Should().BeFalse();

        _readHost = null;

        (await ShowingDataAsync(widgets)).Should().Equal("b");
        (await widgets.RemoveAsync("b")).Should().BeTrue();
    }

    [Fact]
    public async Task What_the_host_says_while_its_list_is_read_is_newer_than_the_list()
    {
        Pin("removed");
        Pin("deactivated");
        Pin("activated", isActive: false);
        Pin("removed-and-pinned-again");
        var listed = new TaskCompletionSource();
        using var asked = new ManualResetEventSlim();
        _readHost = () =>
        {
            IReadOnlyList<HostWidgetInfo> list = [.. _host];
            asked.Set();
            listed.Task.Wait();
            return list;
        };
        var widgets = Started();
        var showing = ShowingDataAsync(widgets);
        asked.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();

        var removed = widgets.RemoveAsync("removed");
        var removedFirst = widgets.RemoveAsync("removed-and-pinned-again");
        widgets.Created(Widget("removed-and-pinned-again"));
        widgets.Deactivated("deactivated");
        widgets.Activated(Widget("activated"));
        listed.SetResult();

        (await showing).Should().BeEquivalentTo("activated", "removed-and-pinned-again");
        (await removed).Should().BeFalse();
        (await removedFirst).Should().BeFalse();
        (await widgets.FindAsync("removed")).Should().BeNull();
        (await widgets.FindAsync("deactivated"))!.IsActive.Should().BeFalse();
        _reads.Should().Be(1, "every question waits for the same answer");
    }

    [Fact]
    public async Task A_widget_that_leaves_the_screen_or_shows_a_setup_card_does_not_show_data()
    {
        var widgets = Started();
        widgets.Created(Widget("a", isActive: false));
        widgets.Created(Widget("b"));
        widgets.Created(Widget("c"));

        widgets.Deactivated("b");
        await widgets.ChangeAsync("c", w => w.Setup = WidgetSetup.EnterServerUrl);

        (await ShowingDataAsync(widgets)).Should().Equal("a");
        widgets.Activated(Widget("b"));
        (await ShowingDataAsync(widgets)).Should().BeEquivalentTo("a", "b");
    }

    [Theory]
    [InlineData(GlucoseConstants.StaleAfterMinutes, false)]
    [InlineData(GlucoseConstants.StaleAfterMinutes + 1, true)]
    public async Task A_card_from_before_the_restart_is_old_once_it_is_stale(int drawnMinutesAgo, bool old)
    {
        Pin("a", drawnMinutesAgo: drawnMinutesAgo);
        var widgets = Started();
        widgets.Activated(Widget("a"));
        var widget = (await widgets.FindAsync("a"))!;

        widgets.ShowsOldCard(widget).Should().Be(old);

        widgets.Drawn(widget);
        widgets.ShowsOldCard(widget).Should().BeFalse();
        _clock.Advance(TimeSpan.FromMinutes(GlucoseConstants.StaleAfterMinutes + 1));
        widgets.ShowsOldCard(widget).Should().BeTrue();
    }

    [Fact]
    public async Task A_card_of_unknown_age_is_old_and_a_widget_just_pinned_has_none()
    {
        _readHost = () => null;
        var widgets = Started();
        widgets.Activated(Widget("before"));
        widgets.Created(Widget("new"));

        widgets.ShowsOldCard((await widgets.FindAsync("before"))!).Should().BeTrue();
        widgets.ShowsOldCard((await widgets.FindAsync("new"))!).Should().BeFalse();
    }

    [Fact]
    public async Task A_card_sent_before_the_host_answers_keeps_its_own_time()
    {
        Pin("a", drawnMinutesAgo: 60);
        _readHost = () => null;
        var widgets = Started();
        widgets.Activated(Widget("a"));
        widgets.Drawn((await widgets.FindAsync("a"))!);

        _readHost = null;

        widgets.ShowsOldCard((await widgets.FindAsync("a"))!).Should().BeFalse();
    }
}
