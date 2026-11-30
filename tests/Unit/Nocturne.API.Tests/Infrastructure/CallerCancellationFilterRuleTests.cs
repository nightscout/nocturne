using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// A catch outside the connectors that survives anything but the caller's cancellation names that
/// filter, <see cref="CallerCancellation.IsNot"/>, and one that takes a timeout names
/// <see cref="CallerCancellation.IsTimeout"/>. The hand-written
/// <c>ex is not OperationCanceledException || !ct.IsCancellationRequested</c> says nothing of whether
/// the catch means to take defects too, and each copy can drift from the rule. A bare
/// <c>catch (Exception) when (!ct.IsCancellationRequested)</c> is a different rule that reads like the
/// same one: a fault after cancellation escapes it. It stays only where that is meant, with its reason.
/// So is a live-token gate over a list of failures (<c>ex is HttpRequestException or OperationCanceledException
/// &amp;&amp; !ct.IsCancellationRequested</c>): C# applies the gate to every type in the list, so it is not the
/// timeout rule and the scan leaves it alone.
/// The connectors have their own guard, <c>ConnectorCatchFilterRuleTests</c>.
/// </summary>
/// <remarks>
/// A source scan: the offence is the text of a catch filter, which reflection cannot see.
/// </remarks>
[Trait("Category", "Unit")]
public partial class CallerCancellationFilterRuleTests
{
    private const string ConnectorsTree = "src/Connectors/";

    private const string RuleReason = "the rule itself, the one place the two are composed";

    private sealed record Allowed(string File, int Count, string Reason);

    private static readonly Allowed[] Unnamed =
    [
        new("src/Core/Nocturne.Core.Models/CallerCancellation.cs", 2, RuleReason),
    ];

    private static readonly Allowed[] FaultAfterCancellationEscapes =
    [
        new("src/API/Nocturne.API/Services/Jobs/JobScheduler.cs", 1,
            "the lease renewal ends with its run, and the clause after it returns quietly"),
        new("src/Infrastructure/Nocturne.Infrastructure.Data/Services/Deduplication/DeduplicationAdmin.cs", 1,
            "a fault while the job stops is not recorded as the run failing"),
        new("src/API/Nocturne.API/Services/Platform/InstanceKey/InstanceKeyChangeService.cs", 1,
            "auth site, decided in its own change"),
    ];

    private const string Cancelled = @"(?:System\s*\.\s*)?OperationCanceledException";

    private const string NotCancelledTest = @"\(?\s*\w+\s+is\s+not\s+" + Cancelled + @"\s*\)?";

    private const string NegatedCancelledTest = @"!\s*\(\s*\w+\s+is\s+" + Cancelled + @"\s*\)";

    private const string TokenCancelled = @"\w+(?:\s*\.\s*\w+)*\s*\.\s*IsCancellationRequested";

    private const string TokenLive = @"!\s*" + TokenCancelled;

    private const string CancelledType = @"(?:System\s*\.\s*)?(?:Task|Operation)CanceledException";

    private const string CancelledPattern =
        @"\w+\s+is\s+" + CancelledType + @"(?:\s+or\s+" + CancelledType + @")*(?!\s+or\b)";

    private const string TimeoutCall = @"(?:\w+\s*\.\s*)?IsTimeout\s*\([^()]*\)";

    [GeneratedRegex(
        NotCancelledTest + @"\s*\|\|\s*" + TokenLive
        + "|" + TokenLive + @"\s*\|\|\s*" + NotCancelledTest
        + "|" + NegatedCancelledTest + @"\s*\|\|\s*" + TokenLive
        + "|" + TokenLive + @"\s*\|\|\s*" + NegatedCancelledTest
        + @"|!\s*\(\s*\w+\s+is\s+" + Cancelled + @"\s*&&\s*" + TokenCancelled + @"\s*\)"
        + @"|!\s*\(\s*" + TokenCancelled + @"\s*&&\s*\w+\s+is\s+" + Cancelled + @"\s*\)"
        + "|" + NotCancelledTest + @"\s*\|\|\s*" + TimeoutCall
        + "|" + TimeoutCall + @"\s*\|\|\s*" + NotCancelledTest
        + "|" + CancelledPattern + @"\s*&&\s*" + TokenLive
        + "|" + TokenLive + @"\s*&&\s*" + CancelledPattern)]
    private static partial Regex HandWrittenFilter();

    [GeneratedRegex(@"catch\s*\(\s*(?:System\s*\.\s*)?Exception\b[^)]*\)\s*when\s*\(\s*" + TokenLive + @"\s*\)")]
    private static partial Regex LiveTokenCatchAll();

    [Fact]
    public void NoCatchOutsideTheConnectorsWritesTheNotCallerCancellationFilterByHandOutsideTheAllowlist()
    {
        Verify(
            HandWrittenFilter(), Unnamed,
            "a catch that survives anything but the caller's cancellation uses CallerCancellation.IsNot, and one that takes a timeout uses CallerCancellation.IsTimeout");
    }

    [Fact]
    public void NoCatchAllOutsideTheConnectorsLetsAFaultAfterCancellationEscapeOutsideTheAllowlist()
    {
        Verify(
            LiveTokenCatchAll(), FaultAfterCancellationEscapes,
            "a catch-all that takes any exception only while the token is live uses CallerCancellation.IsNot, or is listed with the reason a fault after cancellation must escape");
    }

    private static void Verify(Regex offence, Allowed[] allowlist, string rule)
    {
        var found = CountsByFile(offence);

        var unlisted = found
            .Where(f => allowlist.All(a => a.File != f.Key))
            .Select(f => $"{f.Key}: {f.Value}")
            .ToList();

        unlisted.Should().BeEmpty(rule);

        foreach (var allowed in allowlist)
        {
            found.GetValueOrDefault(allowed.File).Should().Be(allowed.Count,
                $"the allowlist entry for {allowed.File} ({allowed.Reason}) names its count, " +
                "and the change that names its filter must remove the entry along with the catches");
        }
    }

    [Theory]
    [InlineData("catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)")]
    [InlineData("catch (Exception failure) when (failure is not OperationCanceledException || !stoppingToken.IsCancellationRequested)")]
    [InlineData("catch (Exception e) when (e is not OperationCanceledException || !_cts.Token.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (\n    ex is not OperationCanceledException\n    || !cancellationToken.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (ex is not InvalidOperationException\n    && (ex is not OperationCanceledException ||\n        !ct.IsCancellationRequested))")]
    [InlineData("catch (Exception ex) when (!ct.IsCancellationRequested || ex is not OperationCanceledException)")]
    [InlineData("catch (Exception ex) when ((ex is not OperationCanceledException) || !ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (ex is not System.OperationCanceledException || !ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (!(ex is OperationCanceledException) || !ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (!ct.IsCancellationRequested || !(ex is OperationCanceledException))")]
    [InlineData("catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))")]
    [InlineData("catch (Exception ex) when (!(ct.IsCancellationRequested && ex is OperationCanceledException))")]
    [InlineData("catch (Exception ex) when (ex is not OperationCanceledException || CallerCancellation.IsTimeout(ex, ct))")]
    [InlineData("catch (Exception ex) when (ex is not OperationCanceledException || ConnectorFaults.IsTimeout(ex, ct))")]
    [InlineData("catch (Exception ex) when (ex is not OperationCanceledException || IsTimeout(ex, ct))")]
    [InlineData("catch (Exception ex) when (CallerCancellation.IsTimeout(ex, ct) || ex is not OperationCanceledException)")]
    [InlineData("catch (Exception ex) when (IsTimeout(ex, ct) || ex is not OperationCanceledException)")]
    [InlineData("catch (Exception ex) when (ex is OperationCanceledException && !ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (ex is System.OperationCanceledException && !_cts.Token.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (!ct.IsCancellationRequested && ex is OperationCanceledException)")]
    [InlineData("catch (Exception ex) when (!ct.IsCancellationRequested && ex is TaskCanceledException)")]
    [InlineData("catch (Exception ex) when (ex is HttpRequestException or JsonException\n    || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))")]
    public void TheScanSeesEachHandWrittenSpelling(string filter) =>
        HandWrittenFilter().Matches(filter).Should().HaveCount(1);

    [Theory]
    [InlineData("catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))")]
    [InlineData("catch (Exception ex) when (ConnectorFaults.IsNotCallerCancellation(ex, ct))")]
    [InlineData("catch (Exception ex) when (ex is not OperationCanceledException)")]
    [InlineData("catch (OperationCanceledException) when (!ct.IsCancellationRequested)")]
    [InlineData("catch (OperationCanceledException) when (ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (ex is OperationCanceledException && ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (ex is TaskCanceledException && ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (ex is HttpRequestException or JsonException || CallerCancellation.IsTimeout(ex, ct))")]
    [InlineData("catch (TaskCanceledException) when (!ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !jobToken.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (ex is OperationCanceledException or TimeoutException && !ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (!ct.IsCancellationRequested && ex is OperationCanceledException or TimeoutException)")]
    [InlineData("catch (Exception ex) when (CallerCancellation.IsTimeout(ex, ct))")]
    [InlineData("catch (Exception ex) when (!ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (ex is not InvalidOperationException)")]
    public void TheScanLeavesTheLegitimateSpellingsAlone(string filter) =>
        HandWrittenFilter().IsMatch(filter).Should().BeFalse();

    [Theory]
    [InlineData("catch (Exception ex) when (!ct.IsCancellationRequested)")]
    [InlineData("catch (Exception) when (!stoppingToken.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (!_cts.Token.IsCancellationRequested)")]
    [InlineData("catch (System.Exception ex) when (\n    !ct.IsCancellationRequested)")]
    public void TheScanSeesEachCatchAllOfALiveToken(string filter) =>
        LiveTokenCatchAll().Matches(filter).Should().HaveCount(1);

    [Theory]
    [InlineData("catch (OperationCanceledException) when (!ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))")]
    [InlineData("catch (Exception ex) when (ct.IsCancellationRequested)")]
    [InlineData("catch (Exception ex) when (!ct.IsCancellationRequested && ex is InvalidOperationException)")]
    [InlineData("catch (InvalidOperationException ex) when (!ct.IsCancellationRequested)")]
    public void TheScanLeavesOtherCatchesOfALiveTokenAlone(string filter) =>
        LiveTokenCatchAll().IsMatch(filter).Should().BeFalse();

    private static Dictionary<string, int> CountsByFile(Regex offence) =>
        RepoSources.Src
            .Where(file => !file.Path.StartsWith(ConnectorsTree, StringComparison.Ordinal))
            .Select(file => (file.Path, Count: offence.Matches(file.Text).Count))
            .Where(c => c.Count > 0)
            .ToDictionary(c => c.Path, c => c.Count);
}
