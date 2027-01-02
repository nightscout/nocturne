using FluentAssertions;
using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Speech;
using Xunit;

namespace Nocturne.Tv.Core.Tests;

[Trait("Category", "Unit")]
public class VoiceGuideTests
{
    private readonly Service _tv = new();
    private readonly VoiceGuide _voice;
    private readonly List<string> _log = [];

    public VoiceGuideTests() => _voice = new VoiceGuide(_tv, () => _tv.Now, _log.Add);

    /// <summary>The service of a TV, whose calls take as long as a test says.</summary>
    private sealed class Service : ISpeaker
    {
        private int _last;

        public event Action<int>? Ended;

        public event Action? Failed;

        public DateTimeOffset Now { get; set; } = new(2026, 12, 29, 21, 0, 0, TimeSpan.Zero);

        /// <summary>The calls by name.</summary>
        public List<string> Calls { get; } = [];

        /// <summary>How long a call takes, and what it throws after that.</summary>
        public Dictionary<string, (double Seconds, Exception? Error)> Answers { get; } = [];

        public SpeakerState State { get; set; } = SpeakerState.New;

        public bool IsOn { get; set; } = true;

        public bool IsGuideOn => Call("guide") && IsOn;

        public void Connect() => Call("connect");

        public void Prepare()
        {
            Call("prepare");
            State = SpeakerState.Ready;
        }

        public int Add(string text)
        {
            Call("add");
            return ++_last;
        }

        public void Play() => Call("play");

        public void Stop() => Call("stop");

        public void End(int? number = null) => Ended?.Invoke(number ?? _last);

        public void Fail() => Failed?.Invoke();

        public int Count(string call) => Calls.Count(c => c == call);

        private bool Call(string name)
        {
            Calls.Add(name);
            if (!Answers.TryGetValue(name, out var answer))
                return true;
            Now = Now.AddSeconds(answer.Seconds);
            return answer.Error is null ? true : throw answer.Error;
        }
    }

    private void Pass(double seconds)
    {
        for (var end = _tv.Now.AddSeconds(seconds); _tv.Now < end; _tv.Now = _tv.Now.AddSeconds(0.5))
            _voice.IsOn();
        _voice.IsOn();
    }

    [Fact]
    public void It_gets_ready_when_the_voice_guide_goes_on_and_says_one_text_at_a_time()
    {
        _tv.IsOn = false;
        Pass(5);
        _tv.Count("prepare").Should().Be(0);
        _voice.IsReady.Should().BeFalse();
        _tv.IsOn = true;
        Pass(1);
        _voice.IsReady.Should().BeTrue();

        _voice.Say("One").Should().BeTrue();
        _voice.Text.Should().Be(TextState.Speaking);
        _voice.Say("Two");
        _tv.Calls.Should().ContainInOrder("stop", "add", "play", "stop", "add", "play");
        _tv.End(1);
        _voice.Text.Should().Be(TextState.Speaking, "that was the end of the first");
        _tv.End();
        _voice.Text.Should().Be(TextState.Said);
    }

    [Fact]
    public void A_text_without_an_end_counts_as_cut_off_on_a_tv_that_tells_the_end()
    {
        Pass(1);
        _voice.Say("Warning. High.");
        _tv.Now = _tv.Now.AddSeconds(10);
        _voice.Text.Should().Be(TextState.Said, "this TV can be one that never tells");

        _voice.Say("Warning. High.");
        _tv.End();
        _voice.Say("Warning. High.");
        _tv.Now = _tv.Now.AddSeconds(6);
        _voice.Text.Should().Be(TextState.Speaking);
        _tv.Now = _tv.Now.AddSeconds(4);
        _voice.Text.Should().Be(TextState.CutOff);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("add")]
    [InlineData("play")]
    public void A_service_that_hangs_gets_a_rest_also_when_it_fails_at_the_end_of_it(string call)
    {
        Pass(1);
        _tv.Answers[call] = (5, new InvalidOperationException("timed out"));
        _voice.Say("Warning. High.").Should().Be(call == "play", "it can have begun");
        _voice.IsReady.Should().BeFalse();
        var calls = _tv.Calls.Count(c => c is not "guide");
        _voice.Stop();
        Pass(118);
        _tv.Calls.Count(c => c is not "guide").Should().Be(calls);
        Pass(3);
        _voice.IsReady.Should().BeTrue();
    }

    [Fact]
    public void A_text_that_the_service_did_not_answer_to_counts_as_cut_off()
    {
        Pass(1);
        _tv.Answers["play"] = (5, new InvalidOperationException("timed out"));
        _voice.Say("Warning. High.");
        _tv.Now = _tv.Now.AddSeconds(10);
        _voice.Text.Should().Be(TextState.CutOff);
    }

    [Fact]
    public void A_slow_start_is_not_a_failure_and_nothing_is_said_twice()
    {
        var speech = new ScreenSpeech(_voice);
        _tv.Answers["play"] = (1.2, null);
        var page = new Setup.SetupPage("Connected", null, null, null, false, [], 0);
        for (var i = 0; i < 1200; i++, _tv.Now = _tv.Now.AddSeconds(0.5))
        {
            _voice.IsOn();
            speech.Show(page, new ScreenView([], []), _tv.Now, _tv.Now);
            if (i % 10 == 9)
                _tv.End();
        }

        _tv.Count("play").Should().Be(1);
    }

    [Fact]
    public void An_alert_does_not_keep_a_hanging_service_busy()
    {
        var speech = new ScreenSpeech(_voice);
        _tv.Answers["add"] = (5, new InvalidOperationException("timed out"));
        var alert = new TvAlert(new AlertKey(Guid.NewGuid(), Guid.NewGuid()), "Urgent low", AlertSeverity.Critical, _tv.Now, false, false);
        for (var end = _tv.Now.AddMinutes(10); _tv.Now < end; _tv.Now = _tv.Now.AddSeconds(0.5))
        {
            _voice.IsOn();
            speech.Show(null, new ScreenView([], [new AlertPill(alert, null, false)]), _tv.Now, _tv.Now);
        }

        _tv.Count("add").Should().BeInRange(2, 5);
    }

    [Fact]
    public void A_service_that_refuses_at_once_gets_no_rest()
    {
        Pass(1);
        _tv.Answers["add"] = (0, new ArgumentException("no such sign"));
        _voice.Say("\u2620").Should().BeFalse();
        _voice.Text.Should().Be(TextState.Failed);
        _voice.IsReady.Should().BeTrue();

        _tv.Answers.Clear();
        _tv.Answers["play"] = (0, new InvalidOperationException("not now"));
        _voice.Say("High").Should().BeFalse();
        _tv.Answers.Clear();
        _voice.Say("High");
        _tv.Fail();
        _voice.Text.Should().Be(TextState.Failed);
        _tv.End();
        _voice.Text.Should().Be(TextState.Failed);
    }

    [Fact]
    public void A_tv_without_speech_is_asked_once_and_one_that_fails_now_and_then()
    {
        _tv.Answers["connect"] = (0, new InvalidOperationException("not now"));
        Pass(600);
        _tv.Count("connect").Should().BeInRange(15, 21);
        _tv.Answers["connect"] = (0, new NotSupportedException());
        Pass(60);
        _tv.Calls.Clear();
        Pass(600);
        _tv.Calls.Should().BeEmpty();
        _voice.IsOn().Should().BeFalse();
    }

    [Fact]
    public void Turning_the_voice_guide_on_again_ends_the_rest_and_makes_a_broken_connection_anew()
    {
        Pass(1);
        _tv.Answers["add"] = (5, null);
        _voice.Say("High");
        _tv.Answers.Clear();
        _tv.IsOn = false;
        Pass(2);
        (_tv.IsOn, _tv.State) = (true, SpeakerState.Unavailable);
        _tv.Calls.Clear();
        Pass(1);
        _tv.Count("connect").Should().Be(1);
        _tv.State = SpeakerState.Ready;
        _voice.IsReady.Should().BeTrue();
    }

    [Fact]
    public void It_gets_ready_again_only_after_a_time()
    {
        _tv.Answers["prepare"] = (0, new InvalidOperationException("not now"));
        Pass(60);
        _tv.Count("prepare").Should().BeInRange(4, 5);
    }

    [Fact]
    public void It_says_nothing_to_a_service_it_is_not_connected_to()
    {
        _voice.Stop();
        _tv.Calls.Should().BeEmpty();
    }
}
