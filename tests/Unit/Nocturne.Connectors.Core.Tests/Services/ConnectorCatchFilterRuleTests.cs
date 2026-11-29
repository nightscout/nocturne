using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>
/// A connector catch that survives anything but the caller's cancellation names that filter,
/// <c>ConnectorFaults.IsNotCallerCancellation</c>. The hand-written
/// <c>ex is not OperationCanceledException || ConnectorFaults.IsTimeout(...)</c> says nothing of
/// whether the catch means to take defects too, or only a source that did not answer
/// (<c>ConnectorFaults.IsSourceFailure</c>).
/// </summary>
/// <remarks>
/// A source scan: the offence is the text of a catch filter, which reflection cannot see.
/// </remarks>
public partial class ConnectorCatchFilterRuleTests
{
    [GeneratedRegex(
        @"\bis\s+not\s+OperationCanceledException\s*\|\|\s*(?:ConnectorFaults\s*\.\s*)?IsTimeout\s*\("
        + @"|\bIsTimeout\s*\([^()]*\)\s*\|\|\s*\w+\s+is\s+not\s+OperationCanceledException")]
    private static partial Regex HandWrittenFilter();

    [Fact]
    public void NoCatchWritesTheNotCallerCancellationFilterByHand()
    {
        var found = CountsByFile().Select(f => $"{f.File}: {f.Count}").ToList();

        found.Should().BeEmpty(
            "a catch that survives anything but the caller's cancellation uses " +
            "ConnectorFaults.IsNotCallerCancellation, and one that skips only a source that did not " +
            "answer uses ConnectorFaults.IsSourceFailure");
    }

    [Fact]
    public void TheScanSeesTheHandWrittenFormOnOneLineAcrossLinesAndReversed()
    {
        const string source = """
            class C
            {
                async Task OneLine(CancellationToken ct)
                {
                    try { }
                    catch (Exception ex) when (ex is not OperationCanceledException || ConnectorFaults.IsTimeout(ex, ct))
                    {
                    }
                }

                async Task AcrossLines(CancellationToken ct)
                {
                    try { }
                    catch (Exception ex) when (ex is not GlookoSessionRejectedException
                                               && (ex is not OperationCanceledException
                                                   || ConnectorFaults.IsTimeout(ex, ct)))
                    {
                    }
                }

                async Task Reversed(CancellationToken ct)
                {
                    try { }
                    catch (Exception ex) when (ConnectorFaults.IsTimeout(ex, ct) || ex is not OperationCanceledException)
                    {
                    }
                }

                async Task Named(CancellationToken ct)
                {
                    try { }
                    catch (Exception ex) when (ConnectorFaults.IsNotCallerCancellation(ex, ct))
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

    private static IEnumerable<(string File, int Count)> CountsByFile() =>
        RepositoryTree.ConnectorSources()
            .Where(file => Path.GetFileName(file) != "ConnectorFaults.cs")
            .GroupBy(file => Path.GetFileName(file))
            .Select(group => (File: group.Key!,
                Count: group.Sum(file => HandWrittenFilter().Matches(File.ReadAllText(file)).Count)))
            .Where(c => c.Count > 0);
}
