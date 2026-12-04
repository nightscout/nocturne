using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class CallerCancellationTests
{
    [Fact]
    public void IsNot_TheCallerCancelled_IsFalseForEveryCancellationType()
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();

        CallerCancellation.IsNot(new OperationCanceledException(caller.Token), caller.Token).Should().BeFalse();
        CallerCancellation.IsNot(new TaskCanceledException(), caller.Token).Should().BeFalse();
    }

    [Fact]
    public void IsNot_ACancellationWithTheCallerTokenLive_IsATimeoutAndCounts()
    {
        using var caller = new CancellationTokenSource();

        CallerCancellation.IsNot(new TaskCanceledException("timed out"), caller.Token).Should().BeTrue();
        CallerCancellation.IsNot(new OperationCanceledException(), CancellationToken.None).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IsNot_AnyOtherException_IsTrueWhateverTheTokenSays(bool callerCancelled)
    {
        using var caller = new CancellationTokenSource();
        if (callerCancelled)
            caller.Cancel();

        CallerCancellation.IsNot(new InvalidOperationException(), caller.Token).Should().BeTrue();
        CallerCancellation.IsNot(new NullReferenceException(), caller.Token).Should().BeTrue();
    }

    [Fact]
    public void IsTimeout_IsACancellationWithTheCallerTokenLiveAndNothingElse()
    {
        using var caller = new CancellationTokenSource();

        CallerCancellation.IsTimeout(new TaskCanceledException(), caller.Token).Should().BeTrue();
        CallerCancellation.IsTimeout(new InvalidOperationException(), caller.Token).Should().BeFalse();

        caller.Cancel();

        CallerCancellation.IsTimeout(new TaskCanceledException(), caller.Token).Should().BeFalse();
    }
}
