using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>
/// A connector catch that survives anything but the caller's cancellation names that filter,
/// <c>CallerCancellation.IsNot</c>. The hand-written
/// <c>ex is not OperationCanceledException || CallerCancellation.IsTimeout(...)</c> says nothing of
/// whether the catch means to take defects too, or only a source that did not answer
/// (<c>ConnectorFaults.IsSourceFailure</c>).
/// </summary>
/// <remarks>
/// A source scan: the offence is the text of a catch filter, which reflection cannot see. A catch that
/// goes on without a store the connector holds names <c>ConnectorFaults.IsStoreFailure</c> in the same way;
/// only <c>ConnectorFaults</c> writes that rule out. A filter that answers the cleanup's own deadline
/// (<c>ex is OperationCanceledException &amp;&amp; cleanup.IsCancellationRequested</c>) is a different rule
/// and is not flagged.
/// </remarks>
[Trait("Category", "Guard")]
public partial class ConnectorCatchFilterRuleTests
{
    [GeneratedRegex(
        @"\bis\s+not\s+OperationCanceledException\s*\|\|\s*(?:\w+\s*\.\s*)?IsTimeout\s*\("
        + @"|\bIsTimeout\s*\([^()]*\)\s*\|\|\s*\w+\s+is\s+not\s+OperationCanceledException")]
    private static partial Regex HandWrittenFilter();

    [GeneratedRegex(
        @"\bis\s+ConnectorStoreUnavailableException\s*\|\|\s*\(?\s*(?:\w+\s*\.\s*)?IsTimeout\s*\("
        + @"|\bIsTimeout\s*\([^()]*\)\s*\)?\s*\|\|\s*\(?\s*\w+\s+is\s+ConnectorStoreUnavailableException")]
    private static partial Regex HandWrittenStoreFailureFilter();

    [Fact]
    public void NoCatchWritesTheNotCallerCancellationFilterByHand()
    {
        var found = CountsByFile().Select(f => $"{f.File}: {f.Count}").ToList();

        found.Should().BeEmpty(
            "a catch that survives anything but the caller's cancellation uses " +
            "CallerCancellation.IsNot, and one that skips only a source that did not " +
            "answer uses ConnectorFaults.IsSourceFailure");
    }

    [Fact]
    public void NoCatchOutsideConnectorFaultsWritesTheStoreFailureFilterByHand()
    {
        var found = CountsByFile(HandWrittenStoreFailureFilter(), exceptFile: "ConnectorFaults.cs")
            .Select(f => $"{f.File}: {f.Count}").ToList();

        found.Should().BeEmpty(
            "a catch that goes on without a store the connector holds uses ConnectorFaults.IsStoreFailure");
    }

    [Fact]
    public void ConnectorFaultsIsTheOneFileThatWritesTheStoreFailureFilter() =>
        CountsByFile(HandWrittenStoreFailureFilter(), exceptFile: null)
            .Select(f => f.File).Should().BeEquivalentTo(["ConnectorFaults.cs"]);

    [Theory]
    [InlineData("catch (Exception ex) when (ex is ConnectorStoreUnavailableException || CallerCancellation.IsTimeout(ex, ct))")]
    [InlineData("catch (Exception ex) when (ex is ConnectorStoreUnavailableException || IsTimeout(ex, ct))")]
    [InlineData("catch (Exception ex) when (CallerCancellation.IsTimeout(ex, ct) || ex is ConnectorStoreUnavailableException)")]
    [InlineData("catch (Exception ex) when (IsTimeout(ex, ct) || ex is ConnectorStoreUnavailableException)")]
    [InlineData("catch (Exception ex) when (ex is ConnectorStoreUnavailableException\r\n    || (CallerCancellation.IsTimeout(ex, ct)))")]
    public void TheScanSeesTheHandWrittenStoreFailureFilterInEachSpelling(string filter) =>
        HandWrittenStoreFailureFilter().Matches(filter).Should().HaveCount(1);

    [Theory]
    [InlineData("catch (Exception ex) when (ConnectorFaults.IsStoreFailure(ex, ct))")]
    [InlineData("catch (Exception ex) when (ex is ConnectorStoreUnavailableException)")]
    [InlineData("catch (Exception ex) when (CallerCancellation.IsTimeout(ex, ct))")]
    [InlineData("catch (Exception ex) when (ex is GoogleHealthException || CallerCancellation.IsTimeout(ex, ct))")]
    [InlineData("catch (Exception ex) when (ex is ConnectorStoreUnavailableException || (ex is OperationCanceledException && cleanup.IsCancellationRequested))")]
    public void TheScanLeavesTheNamedStoreFailureFilterAndTheCleanupDeadlineFilterAlone(string filter) =>
        HandWrittenStoreFailureFilter().IsMatch(filter).Should().BeFalse();

    [Fact]
    public void TheScanSeesTheHandWrittenFormOnOneLineAcrossLinesAndReversed()
    {
        const string source = """
            class C
            {
                async Task OneLine(CancellationToken ct)
                {
                    try { }
                    catch (Exception ex) when (ex is not OperationCanceledException || CallerCancellation.IsTimeout(ex, ct))
                    {
                    }
                }

                async Task AcrossLines(CancellationToken ct)
                {
                    try { }
                    catch (Exception ex) when (ex is not GlookoSessionRejectedException
                                               && (ex is not OperationCanceledException
                                                   || CallerCancellation.IsTimeout(ex, ct)))
                    {
                    }
                }

                async Task Reversed(CancellationToken ct)
                {
                    try { }
                    catch (Exception ex) when (CallerCancellation.IsTimeout(ex, ct) || ex is not OperationCanceledException)
                    {
                    }
                }

                async Task Named(CancellationToken ct)
                {
                    try { }
                    catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
                    {
                    }
                    catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, ct))
                    {
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                    }
                }
            }
            """;

        HandWrittenFilter().Matches(source).Should().HaveCount(3);
    }

    [Theory]
    [InlineData("catch (Exception ex) when (ex is not OperationCanceledException || CallerCancellation.IsTimeout(ex, ct))")]
    [InlineData("catch (Exception ex) when (ex is not OperationCanceledException || IsTimeout(ex, ct))")]
    [InlineData("catch (Exception ex) when (CallerCancellation.IsTimeout(ex, ct) || ex is not OperationCanceledException)")]
    public void TheScanSeesEachPrefixOfTheTimeoutCallInBothOrders(string filter) =>
        HandWrittenFilter().Matches(filter).Should().HaveCount(1);

    [Theory]
    [InlineData("catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))")]
    [InlineData("catch (Exception ex) when (CallerCancellation.IsTimeout(ex, ct))")]
    public void TheScanLeavesTheNamedFiltersAlone(string filter) =>
        HandWrittenFilter().IsMatch(filter).Should().BeFalse();

    private static IEnumerable<(string File, int Count)> CountsByFile() =>
        CountsByFile(HandWrittenFilter(), exceptFile: null);

    private static IEnumerable<(string File, int Count)> CountsByFile(Regex filter, string? exceptFile) =>
        RepositoryTree.ConnectorSources()
            .GroupBy(file => Path.GetFileName(file))
            .Where(group => group.Key != exceptFile)
            .Select(group => (File: group.Key!,
                Count: group.Sum(file => filter.Matches(File.ReadAllText(file)).Count)))
            .Where(c => c.Count > 0);
}
